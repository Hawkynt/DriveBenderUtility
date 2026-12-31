using DivisonM.Vfs.History;

namespace DivisonM.Vfs.Overview;

/// <summary>Why a forecast names no date; <see cref="None"/> when it does.</summary>
public enum NoForecast { None, SpaceUnknown, TooFewDays, NotGrowing, BeyondFiveYears }

/// <summary>When a new file no longer gets its copies (FR-UI-FORECAST).</summary>
/// <param name="Room">Bytes of files that still fit with all their copies.</param>
/// <param name="Capacity">Bytes of files that would fit if the disks were empty.</param>
/// <param name="Copies">Copies per file it was worked out with.</param>
/// <param name="MeasuredDays">Days that count, of the last 28.</param>
/// <param name="GrowthPerDay">Mean growth of the files in bytes per day.</param>
/// <param name="Latest">Null beside a <paramref name="Full"/> date: it may never be full at the slowest pace seen.</param>
public sealed record FillAnswer(long Room, long Capacity, int Copies, int MeasuredDays, double GrowthPerDay, NoForecast Why, DateTime? Full, DateTime? Earliest, DateTime? Latest);

/// <summary>A disk that takes new files.</summary>
/// <param name="Free">Less the reserves on it.</param>
/// <param name="Members">How many copies of one file it may hold: its members when copies may share a disk, else 1.</param>
public readonly record struct DiskRoom(long Free, long Total, int Members);

/// <summary>Tells from the growth of the last weeks when the pool is full.</summary>
public static class FillForecast {

  public const int Days = 28;
  public const int MinDays = 14;
  private const int _WINDOW = 7;
  private const long _DAY = 86_400;
  private const double _FIVE_YEARS = 5 * 365.25;

  /// <summary>The largest amount of files that fits <paramref name="copies"/> times, each time on another disk.</summary>
  public static long RoomFor(IReadOnlyList<(long Bytes, int Members)> disks, int copies) {
    copies = Math.Min(copies, disks.Sum(d => d.Members));
    if (copies <= 0)
      return 0;

    // what fits grows slower the more there is, so the amounts that fit are one interval from 0
    var (low, high) = (0L, (long)(disks.Sum(d => (decimal)d.Bytes) / copies));
    while (low < high) {
      var middle = low + (high - low + 1) / 2;
      if (disks.Sum(d => Math.Min(d.Bytes, (decimal)middle * d.Members)) >= (decimal)middle * copies)
        low = middle;
      else
        high = middle - 1;
    }

    return low;
  }

  /// <param name="history">At least the last 29 days: free and total space of the pool, and whether each member was reachable.</param>
  /// <param name="copies">The pool's own level.</param>
  public static FillAnswer Of(HistoryAnswer history, IReadOnlyList<DiskRoom> disks, int copies, DateTimeOffset now) {
    var effective = Math.Max(1, Math.Min(copies, disks.Sum(d => d.Members)));
    var room = RoomFor([.. disks.Select(d => (d.Free, d.Members))], effective);
    var capacity = RoomFor([.. disks.Select(d => (d.Total, d.Members))], effective);
    var growths = _DailyGrowth(_Readings(history), now.ToUnixTimeSeconds(), out var measured);
    if (capacity <= 0)
      return No(NoForecast.SpaceUnknown, 0);
    if (room == 0)
      return new(room, capacity, effective, measured, 0, NoForecast.None, now.UtcDateTime, now.UtcDateTime, now.UtcDateTime);
    if (measured < MinDays)
      return No(NoForecast.TooFewDays, 0);

    var perDay = growths.Average() / effective;
    if (perDay <= 0)
      return No(NoForecast.NotGrowing, perDay);

    var days = room / perDay;
    if (days > _FIVE_YEARS)
      return No(NoForecast.BeyondFiveYears, perDay);

    double[] weeks = [.. Enumerable.Range(0, growths.Count - _WINDOW + 1).Select(i => growths.Skip(i).Take(_WINDOW).Average() / effective).Order()];
    var (slow, fast) = (_Percentile(weeks, 0.1), _Percentile(weeks, 0.9));

    // one leap at the edge of the four weeks weighs less in the weeks than in the mean; the range still holds the date
    var earliest = fast > 0 ? Math.Min(days, room / fast) : days;
    double? latest = slow > 0 && room / slow <= _FIVE_YEARS ? Math.Max(days, room / slow) : null;
    return new(room, capacity, effective, measured, perDay, NoForecast.None, At(days), At(earliest), latest is { } l ? At(l) : null);

    FillAnswer No(NoForecast why, double growth) => new(room, capacity, effective, measured, growth, why, null, null, null);
    DateTime At(double inDays) => now.UtcDateTime.AddDays(inDays);
  }

  private static double _Percentile(double[] sorted, double share) {
    var at = share * (sorted.Length - 1);
    var below = (int)at;
    return below + 1 >= sorted.Length ? sorted[^1] : sorted[below] + (at - below) * (sorted[below + 1] - sorted[below]);
  }

  /// <param name="Members">Who belonged to the pool; null while one of them was out of reach.</param>
  private readonly record struct Used(long Time, double Bytes, string? Members);

  private static List<Used> _Readings(HistoryAnswer history) {
    var free = Points(HistoryFrame.Pool, HistoryMetric.BytesFree).ToDictionary(p => p.Time, p => p.Mean);
    var members = history.Series.Where(s => s.Subject != HistoryFrame.Pool && s.Metric == HistoryMetric.Online)
      .SelectMany(s => s.Points.Select(p => (s.Subject, p.Time, Online: p.Lowest >= 1)))
      .ToLookup(m => m.Time);

    return [.. Points(HistoryFrame.Pool, HistoryMetric.BytesTotal).Where(p => free.ContainsKey(p.Time)).OrderBy(p => p.Time).Select(p => new Used(
      p.Time,
      (double)p.Mean - free[p.Time],
      members[p.Time].All(m => m.Online) ? string.Join(',', members[p.Time].Select(m => m.Subject).Order()) : null))];

    IEnumerable<HistoryPoint> Points(Guid subject, HistoryMetric metric)
      => history.Series.Where(s => s.Subject == subject && s.Metric == metric).SelectMany(s => s.Points);
  }

  /// <summary>
  /// Growth of each day that counts, oldest first. Not counted is a day with a member missing or the set of
  /// members changed. A day the pool was not mounted counts as one without growth, but not as measured.
  /// </summary>
  private static List<double> _DailyGrowth(List<Used> readings, long now, out int measured) {
    var growths = new List<double>();
    measured = 0;
    for (var day = Days; day > 0; --day) {
      var (from, to) = (now - day * _DAY, now - (day - 1) * _DAY);
      var first = readings.FindLastIndex(r => r.Time <= from);
      if (first < 0)
        continue; // before the history begins

      var last = readings.FindLastIndex(r => r.Time <= to);
      var members = readings[first].Members;
      if (members == null || readings.Skip(first).Take(last - first + 1).Any(r => r.Members != members))
        continue;

      growths.Add(readings[last].Bytes - readings[first].Bytes);
      if (last > first)
        ++measured;
    }

    return growths;
  }
}
