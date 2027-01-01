using DivisonM.Vfs.History;

namespace DivisonM.Vfs.Overview;

/// <summary>How fast each member was in its fastest minute; what a disk did once it can do again.</summary>
public static class MeasuredSpeed {

  private static readonly HistoryLevel _MINUTES = HistoryLevel.All.Single(l => l.Step == 60);

  /// <returns>Bytes per second read and written by member; 0 where it moved nothing.</returns>
  public static IReadOnlyDictionary<Guid, (double Read, double Write)> FastestMinutes(string historyDirectory, long since) {
    var fastest = new Dictionary<Guid, (double Read, double Write)>();
    foreach (var frame in SegmentRing.ReadAll(historyDirectory, _MINUTES, since))
      foreach (var reading in frame.Readings) {
        if (reading.Subject == HistoryFrame.Pool || reading.Metric is not (HistoryMetric.ReadRate or HistoryMetric.WriteRate))
          continue;

        var (read, write) = fastest.GetValueOrDefault(reading.Subject);
        fastest[reading.Subject] = reading.Metric == HistoryMetric.ReadRate ? (Math.Max(read, reading.Mean), write) : (read, Math.Max(write, reading.Mean));
      }

    return fastest;
  }
}
