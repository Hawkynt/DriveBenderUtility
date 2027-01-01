namespace DivisonM.Vfs.History;

/// <summary>What is measured. The numbers are in the files: never renumber, never reuse one; 1 to 127.</summary>
public enum HistoryMetric : byte {
  ReadRate = 1,
  WriteRate = 2,
  CacheHits = 3,
  CacheMisses = 4,
  DirtyFiles = 5,
  BytesFree = 6,
  BytesTotal = 7,
  LatencyMs = 8,
  Online = 9,
  Temperature = 10,
  WearUsedPercent = 11,
  SparePercent = 12,
  ReallocatedSectors = 13,
  PendingSectors = 14,
  MediaErrors = 15,
  Operations = 16,
  ShortFiles = 17,
  ShortBytes = 18,

  // operations per second by response time, see LatencyClasses
  UpTo125us = 19,
  UpTo250us = 20,
  UpTo500us = 21,
  UpTo1ms = 22,
  UpTo2ms = 23,
  UpTo4ms = 24,
  UpTo8ms = 25,
  UpTo16ms = 26,
  UpTo32ms = 27,
  UpTo64ms = 28,
  UpTo128ms = 29,
  UpTo256ms = 30,
  UpTo512ms = 31,
  UpTo1024ms = 32,
  Over1024ms = 33,

  /// <summary>Operations inside the member on average.</summary>
  UnderWay = 34,

  /// <summary>Operations waiting on average because a limit of the member holds them back.</summary>
  HeldBack = 35,
}

/// <summary>One value of one metric for one subject (a member, or <see cref="HistoryFrame.Pool"/>); condensed ones keep their extremes.</summary>
/// <param name="Samples">In how many measurements of its frame it was; 0 when it was in all of them.</param>
public readonly record struct Reading(Guid Subject, HistoryMetric Metric, float Mean, float Lowest, float Highest, int Samples = 0) {
  public static Reading Of(Guid subject, HistoryMetric metric, double value) => new(subject, metric, (float)value, (float)value, (float)value);
}

/// <summary>The readings of one moment, or of one condensed period.</summary>
/// <param name="Time">Unix seconds; the beginning of a condensed period.</param>
/// <param name="Samples">How many measurements went in: the weight when it is condensed further.</param>
public sealed record HistoryFrame(long Time, int Samples, IReadOnlyList<Reading> Readings) {

  /// <summary>The subject of what is measured for the pool as a whole.</summary>
  public static readonly Guid Pool = Guid.Empty;
}

/// <summary>One resolution of the history and how much of it is kept (FR-HISTORY).</summary>
/// <param name="Step">Seconds per frame.</param>
/// <param name="Segments">Files kept, the one being written included.</param>
/// <param name="MaxBytes">The most all of them take together.</param>
public sealed record HistoryLevel(string Name, int Step, int FramesPerSegment, int Segments, long MaxBytes) {

  /// <summary>Finest first; the segment being written comes on top of the span that is promised.</summary>
  public static readonly IReadOnlyList<HistoryLevel> All = [
    new("5s", 5, 4320, 13, 96L << 20),    // 6 h each, 3 days
    new("1m", 60, 1440, 31, 128L << 20),  // 1 day each, 30 days
    new("1h", 3600, 720, 62, 128L << 20), // 30 days each, 5 years
  ];
}
