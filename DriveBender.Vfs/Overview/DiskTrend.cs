using DivisonM.Vfs.History;

namespace DivisonM.Vfs.Overview;

/// <summary>One value that got worse.</summary>
public sealed record TrendReason(HistoryMetric Metric, double From, double To);

/// <summary>Whether a disk gets worse, not how it is (FR-UI-TREND).</summary>
/// <param name="Known">False when none of its values could be read in the last 30 days.</param>
/// <param name="WornOut">When its wear reaches 100% at the pace of the last 90 days; null when that cannot be told.</param>
public sealed record TrendAnswer(bool Known, IReadOnlyList<TrendReason> Reasons, DateTime? WornOut) {
  public bool GetsWorse => this.Reasons.Count > 0;
}

/// <summary>Judges the kept health values of one disk.</summary>
public static class DiskTrend {

  public const int WearDays = 90;
  private const int _MONTH = 30, _WEEK = 7, _FIVE_WEEKS = 35;
  private const int _MIN_WEAR_DAYS = 14;
  private const double _WARMER = 5;
  private const int _SLOWER_CLASSES = 2, _MIN_OPERATIONS = 1000;
  private const long _DAY = 86_400;

  private static readonly HistoryMetric[] _GROWING = [HistoryMetric.ReallocatedSectors, HistoryMetric.PendingSectors, HistoryMetric.MediaErrors];

  /// <param name="series">The member's series of the last 90 days, a point per hour or coarser.</param>
  public static TrendAnswer Of(IEnumerable<HistorySeries> series, DateTimeOffset now) {
    var points = series.GroupBy(s => s.Metric).ToDictionary(s => s.Key, s => s.SelectMany(x => x.Points).OrderBy(p => p.Time).ToArray());
    var today = now.ToUnixTimeSeconds();
    var reasons = new List<TrendReason>();
    foreach (var metric in _GROWING)
      if (Since(metric, _MONTH) is [var first, .., var last] && last.Highest > first.Lowest)
        reasons.Add(new(metric, first.Lowest, last.Highest));

    if (Since(HistoryMetric.SparePercent, _MONTH) is [var spareThen, .., var spareNow] && spareNow.Lowest < spareThen.Highest)
      reasons.Add(new(HistoryMetric.SparePercent, spareThen.Highest, spareNow.Lowest));

    // a day of readings at least, against a week of them: a disk just added is not compared with an hour
    var week = Since(HistoryMetric.Temperature, _WEEK);
    var before = Since(HistoryMetric.Temperature, _FIVE_WEEKS)[..^week.Length];
    if (Hours(week) >= 24 && Hours(before) >= 7 * 24 && week.Average(p => (double)p.Mean) is var warm && before.Average(p => (double)p.Mean) is var cool && warm - cool >= _WARMER)
      reasons.Add(new(HistoryMetric.Temperature, cool, warm));

    if (MedianOf(0, _WEEK) is { } median && MedianOf(_WEEK, _FIVE_WEEKS) is { } earlier && median >= earlier + _SLOWER_CLASSES)
      reasons.Add(new(HistoryMetric.LatencyMs, LatencyClasses.BoundOf(earlier), LatencyClasses.BoundOf(median)));

    HistoryMetric[] health = [.. _GROWING, HistoryMetric.SparePercent, HistoryMetric.WearUsedPercent, HistoryMetric.Temperature];
    return new(health.Any(m => Since(m, _MONTH).Length > 0), reasons, WornOut());

    HistoryPoint[] Since(HistoryMetric metric, int days) => points.TryGetValue(metric, out var all) ? [.. all.Where(p => p.Time > today - days * _DAY)] : [];

    int? MedianOf(int fromDays, int toDays) {
      var operations = new double[LatencyClasses.Count];
      for (var i = 0; i < operations.Length; ++i)
        if (points.TryGetValue(LatencyClasses.MetricOf(i), out var all))
          operations[i] = all.Where(p => p.Time > today - toDays * _DAY && p.Time <= today - fromDays * _DAY).Sum(p => (double)p.Mean * p.Seconds);

      return operations.Sum() >= _MIN_OPERATIONS ? LatencyClasses.Percentile(operations, 0.5) : null;
    }

    static int Hours(HistoryPoint[] measured) => measured.Select(p => p.Time / 3600).Distinct().Count();

    DateTime? WornOut() {
      if (Since(HistoryMetric.WearUsedPercent, WearDays) is not [var first, .., var last] || last.Time - first.Time < _MIN_WEAR_DAYS * _DAY || last.Mean <= first.Mean)
        return null;

      var perSecond = (last.Mean - first.Mean) / (double)(last.Time - first.Time);
      var seconds = Math.Max(0, 100 - last.Mean) / perSecond;
      return seconds > 100 * 365.25 * _DAY ? null : DateTimeOffset.FromUnixTimeSeconds(last.Time + (long)seconds).UtcDateTime;
    }
  }
}
