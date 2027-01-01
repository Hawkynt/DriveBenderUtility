using DivisonM.Vfs.History;

namespace DivisonM.Vfs.Analysis;

/// <summary>A line of a chart. The names are in the answers of the management API.</summary>
public enum AnalysisLine {
  ReadRate,
  WriteRate,
  Operations,
  Median,
  Percentile95,
  CacheHits,
  Temperature,
  Fill,
  UnderWay,
  HeldBack,
}

/// <summary>The values of a line at <see cref="PoolAnalysis.Times"/>, null where nothing is known.</summary>
/// <param name="Lowest">Null where no extremes are kept: for what is computed from several values.</param>
public sealed record LineValues(float?[] Mean, float?[]? Lowest = null, float?[]? Highest = null);

public enum BottleneckKind {
  /// <summary>It was not measured in this period.</summary>
  Unknown,
  None,
  Disk,
  Limit,
}

/// <summary>What held the pool back in a period (FR-UI-BOTTLENECK).</summary>
/// <param name="Members">The members of the disk that is named, or the one whose limit it is.</param>
/// <param name="UnderWay">Operations they worked on, on average.</param>
/// <param name="HeldBack">Operations their limits made wait, on average.</param>
/// <param name="Share">The part of the disk in both for the whole pool, 0 to 1.</param>
public sealed record Bottleneck(BottleneckKind Kind, IReadOnlyList<Guid> Members, double UnderWay = 0, double HeldBack = 0, double Share = 0);

/// <summary>The history of a period as the charts show it (FR-UI-CHARTS, FR-UI-COMPARE): one row of times for all lines.</summary>
/// <param name="Times">Unix seconds. Where nothing was measured for more than two steps there is one time without values.</param>
/// <param name="Subjects">The lines of the pool (<see cref="HistoryFrame.Pool"/>) and of each member.</param>
public sealed record PoolAnalysis(long Step, IReadOnlyList<long> Times, IReadOnlyDictionary<Guid, IReadOnlyDictionary<AnalysisLine, LineValues>> Subjects, Bottleneck Bottleneck) {

  /// <summary>Measured: one program copying to a disk held to 1 MiB/s keeps 0.5 to 0.8 operations waiting, as it also has to read.</summary>
  private const double _BUSY = 0.5;

  /// <summary>What <see cref="Of"/> needs of the history.</summary>
  public static readonly IReadOnlyList<HistoryMetric> Metrics = [
    HistoryMetric.ReadRate, HistoryMetric.WriteRate, HistoryMetric.Operations, HistoryMetric.CacheHits, HistoryMetric.CacheMisses, HistoryMetric.Temperature,
    HistoryMetric.BytesFree, HistoryMetric.BytesTotal, HistoryMetric.UnderWay, HistoryMetric.HeldBack, .. Enumerable.Range(0, LatencyClasses.Count).Select(LatencyClasses.MetricOf),
  ];

  /// <param name="diskOf">The physical disk of a member: what its members do adds up.</param>
  public static PoolAnalysis Of(HistoryAnswer history, Func<Guid, string> diskOf) {
    var times = _Times(history);
    var index = times.Select((t, i) => (t, i)).ToDictionary(x => x.t, x => x.i);
    var subjects = new Dictionary<Guid, IReadOnlyDictionary<AnalysisLine, LineValues>>();
    var classesOfAll = new double[]?[times.Count];
    var hottest = new float?[times.Count];
    Dictionary<AnalysisLine, LineValues> pool = [];
    foreach (var subject in history.Series.GroupBy(s => s.Subject)) {
      var series = subject.ToDictionary(s => s.Metric, s => s.Points);
      var lines = subject.Key == HistoryFrame.Pool ? pool : [];
      Measured(AnalysisLine.ReadRate, HistoryMetric.ReadRate);
      Measured(AnalysisLine.WriteRate, HistoryMetric.WriteRate);
      Measured(AnalysisLine.Operations, HistoryMetric.Operations);
      Measured(AnalysisLine.Temperature, HistoryMetric.Temperature);
      Measured(AnalysisLine.UnderWay, HistoryMetric.UnderWay);
      Measured(AnalysisLine.HeldBack, HistoryMetric.HeldBack);
      Share(AnalysisLine.CacheHits, HistoryMetric.CacheHits, HistoryMetric.CacheMisses, (hits, misses) => hits + misses > 0 ? hits / (hits + misses) : null);
      Share(AnalysisLine.Fill, HistoryMetric.BytesFree, HistoryMetric.BytesTotal, (free, total) => total > 0 ? (total - free) / total : null);
      subjects[subject.Key] = lines;
      if (subject.Key == HistoryFrame.Pool)
        continue;

      var classes = new double[]?[times.Count];
      for (var c = 0; c < LatencyClasses.Count; ++c)
        foreach (var point in series.GetValueOrDefault(LatencyClasses.MetricOf(c)) ?? []) {
          var at = index[point.Time];
          (classes[at] ??= new double[LatencyClasses.Count])[c] += (double)point.Mean * point.Seconds;
          (classesOfAll[at] ??= new double[LatencyClasses.Count])[c] += (double)point.Mean * point.Seconds;
        }

      _ResponseTimes(lines, classes);
      foreach (var point in series.GetValueOrDefault(HistoryMetric.Temperature) ?? [])
        hottest[index[point.Time]] = Math.Max(hottest[index[point.Time]] ?? float.MinValue, point.Mean);

      void Measured(AnalysisLine line, HistoryMetric metric) {
        if (!series.TryGetValue(metric, out var points))
          return;

        var (mean, lowest, highest) = (new float?[times.Count], new float?[times.Count], new float?[times.Count]);
        foreach (var point in points)
          (mean[index[point.Time]], lowest[index[point.Time]], highest[index[point.Time]]) = (point.Mean, point.Lowest, point.Highest);

        lines[line] = new(mean, lowest, highest);
      }

      // of the two means, as the mean of shares would count a quiet second like a busy one
      void Share(AnalysisLine line, HistoryMetric first, HistoryMetric second, Func<double, double, double?> share) {
        if (!series.TryGetValue(first, out var ones) || !series.TryGetValue(second, out var others))
          return;

        var values = new float?[times.Count];
        var byTime = others.ToDictionary(p => p.Time, p => p.Mean);
        foreach (var point in ones)
          if (byTime.TryGetValue(point.Time, out var other))
            values[index[point.Time]] = (float?)(share(point.Mean, other) * 100);

        lines[line] = new(values);
      }
    }

    _ResponseTimes(pool, classesOfAll);
    if (hottest.Any(t => t != null))
      pool[AnalysisLine.Temperature] = new(hottest);

    subjects[HistoryFrame.Pool] = pool;
    return new(history.Step, times, subjects, _BottleneckOf(history, diskOf));
  }

  private static List<long> _Times(HistoryAnswer history) {
    var times = new List<long>();
    foreach (var time in history.Series.SelectMany(s => s.Points).Select(p => p.Time).Distinct().Order()) {
      if (times.Count > 0 && time - times[^1] > 2 * history.Step)
        times.Add(times[^1] + history.Step);

      times.Add(time);
    }

    return times;
  }

  private static void _ResponseTimes(Dictionary<AnalysisLine, LineValues> lines, double[]?[] classes) {
    if (classes.All(c => c == null))
      return;

    lines[AnalysisLine.Median] = new(At(0.5));
    lines[AnalysisLine.Percentile95] = new(At(0.95));

    float?[] At(double share) => [.. classes.Select(c => c != null && LatencyClasses.Percentile(c, share) is { } found ? (float?)LatencyClasses.BoundOf(found) : null)];
  }

  private static Bottleneck _BottleneckOf(HistoryAnswer history, Func<Guid, string> diskOf) {
    var loads = history.Series.Where(s => s.Metric is HistoryMetric.UnderWay or HistoryMetric.HeldBack).ToLookup(s => s.Subject);

    // a disk that was away did nothing meanwhile; when none was measured, nobody knows
    var known = history.Series.Where(s => s.Metric == HistoryMetric.UnderWay).SelectMany(s => s.Points).Select(p => p.Time).ToHashSet();
    var measured = history.Series.SelectMany(s => s.Points).Where(p => known.Contains(p.Time)).GroupBy(p => p.Time).Sum(t => t.Max(p => p.Seconds));
    if (measured == 0)
      return new(BottleneckKind.Unknown, []);

    var disks = loads.GroupBy(l => diskOf(l.Key), StringComparer.OrdinalIgnoreCase).Select(d => (
      Members: d.Select(m => (Id: m.Key, UnderWay: Mean(m, HistoryMetric.UnderWay), HeldBack: Mean(m, HistoryMetric.HeldBack))).ToArray(),
      Load: d.Sum(m => Mean(m, HistoryMetric.UnderWay) + Mean(m, HistoryMetric.HeldBack)))).ToArray();
    var all = disks.Sum(d => d.Load);
    var (members, load) = disks.MaxBy(d => d.Load);
    if (load < _BUSY || load <= all / 2)
      return new(BottleneckKind.None, []);

    // a limit belongs to a member, so it is held against the work of that one
    return members.Where(m => m.HeldBack > m.UnderWay).OrderByDescending(m => m.HeldBack).ToArray() is [var held, ..]
      ? new(BottleneckKind.Limit, [held.Id], held.UnderWay, held.HeldBack, load / all)
      : new(BottleneckKind.Disk, [.. members.Select(m => m.Id)], members.Sum(m => m.UnderWay), members.Sum(m => m.HeldBack), load / all);

    double Mean(IEnumerable<HistorySeries> member, HistoryMetric metric)
      => member.Where(s => s.Metric == metric).SelectMany(s => s.Points).Sum(p => (double)p.Mean * p.Seconds) / measured;
  }
}
