namespace DivisonM.Vfs.History;

/// <summary>What to read: a period in Unix seconds, both ends included, and the most points per series.</summary>
public sealed record HistoryQuery(long From, long To, int Points) {
  public const int MaxPoints = 5000;

  /// <summary>Only these metrics; null for all.</summary>
  public IReadOnlyCollection<HistoryMetric>? Metrics { get; init; }

  /// <summary>Only this member, or <see cref="HistoryFrame.Pool"/>; null for all.</summary>
  public Guid? Subject { get; init; }

  public bool Wants(in Reading reading)
    => (this.Subject == null || this.Subject == reading.Subject) && (this.Metrics == null || this.Metrics.Contains(reading.Metric));
}

/// <param name="Seconds">For how long it was measured, which may be less than the step.</param>
public readonly record struct HistoryPoint(long Time, float Mean, float Lowest, float Highest, long Seconds);

public sealed record HistorySeries(Guid Subject, HistoryMetric Metric, IReadOnlyList<HistoryPoint> Points);

/// <param name="Step">Seconds each point stands for.</param>
public sealed record HistoryAnswer(long Step, IReadOnlyList<HistorySeries> Series);

/// <summary>Reads a pool's history while it is being written, or when nobody writes it.</summary>
public static class HistoryReader {

  public static HistoryAnswer Read(string directory, HistoryQuery query, IReadOnlyList<HistoryLevel>? levels = null) {
    levels ??= HistoryLevel.All;
    var perPoint = (double)(query.To - query.From) / Math.Clamp(query.Points, 1, HistoryQuery.MaxPoints);
    var chosen = 0;
    while (chosen + 1 < levels.Count && levels[chosen + 1].Step <= perPoint)
      ++chosen;

    var step = Math.Max(1, (long)Math.Ceiling(perPoint / levels[chosen].Step)) * levels[chosen].Step;
    var from = _Begin(query.From, step);
    var frames = SegmentRing.ReadAll(directory, levels[chosen], from, query.To).ToList();

    // what is not condensed yet is in the finer levels
    for (var finer = chosen - 1; finer >= 0; --finer) {
      var since = frames.Count == 0 ? from : frames.Max(f => f.Time) + levels[finer + 1].Step;
      frames.AddRange(SegmentRing.ReadAll(directory, levels[finer], since, query.To));
    }

    // what this level has dropped already is in the coarser ones
    for (var coarser = chosen + 1; coarser < levels.Count; ++coarser) {
      var first = frames.Count == 0 ? query.To + 1 : frames.Min(f => f.Time);
      var older = SegmentRing.ReadAll(directory, levels[coarser], _Begin(query.From, levels[coarser].Step), first - 1).ToList();
      if (!older.Exists(f => f.Time + levels[coarser].Step <= first))
        continue; // at most the period the history began in; the finer level has all of that

      frames.AddRange(older);
      step = Math.Max(step, levels[coarser].Step);
    }

    return new(step, _Series(frames, query, step, levels[0].Step));
  }

  /// <summary>When the history begins; null when there is none.</summary>
  public static long? FirstTime(string directory, IReadOnlyList<HistoryLevel>? levels = null)
    => (levels ?? HistoryLevel.All).Select(l => SegmentRing.FirstTime(directory, l)).Min();

  private static long _Begin(long time, long step) => time - time % step;

  private static List<HistorySeries> _Series(IEnumerable<HistoryFrame> frames, HistoryQuery query, long step, int secondsPerSample) {
    var series = new Dictionary<(Guid, HistoryMetric), SortedDictionary<long, Accumulator>>();
    foreach (var frame in frames)
      foreach (var reading in frame.Readings) {
        if (!query.Wants(reading))
          continue;

        if (!series.TryGetValue((reading.Subject, reading.Metric), out var points))
          series.Add((reading.Subject, reading.Metric), points = []);

        var time = _Begin(frame.Time, step);
        if (!points.TryGetValue(time, out var values))
          points.Add(time, values = new());

        values.Add(reading, frame.Samples);
      }

    return [.. series.OrderBy(s => s.Key).Select(s => new HistorySeries(s.Key.Item1, s.Key.Item2, [.. s.Value.Select(p => {
      var (mean, lowest, highest) = p.Value.Result;
      return new HistoryPoint(p.Key, mean, lowest, highest, p.Value.Samples * secondsPerSample);
    })]))];
  }
}
