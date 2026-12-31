namespace DivisonM.Vfs.History;

/// <summary>
/// Writes the history of one pool: each frame into the finest level, each finished period into the next.
/// The process holding the pool's mount lock is the only one to do so. What a coarser level had gathered
/// when the last process ended is rebuilt from the finer one, so it needs no goodbye. After an exception
/// make a new one; it goes on where the files end.
/// </summary>
public sealed class PoolHistory {

  /// <summary>How many of the finest frames may be on their way to the disk: one minute.</summary>
  private const int _FRAMES_PER_SYNC = 12;

  private readonly SegmentRing[] _rings;
  private readonly Condenser[] _condensers;
  private int _unsynced;

  public PoolHistory(string directory, IReadOnlyList<HistoryLevel>? levels = null) {
    levels ??= HistoryLevel.All;
    this._rings = [.. levels.Select(l => new SegmentRing(directory, l))];
    this._condensers = [.. levels.Skip(1).Select(l => new Condenser(l.Step))];
    for (var i = 1; i < levels.Count; ++i) {
      var since = this._rings[i].LastTime + levels[i].Step ?? long.MinValue;
      foreach (var frame in SegmentRing.ReadNewest(directory, levels[i - 1], since))
        if (this._condensers[i - 1].Add(frame) is { } finished)
          this._rings[i].Append(finished, toDisk: true);
    }
  }

  public static string DirectoryOf(string configRoot, Guid poolId) => Path.Combine(configRoot, "history", poolId.ToString("D"));

  public void Append(HistoryFrame frame) {
    this._unsynced = (this._unsynced + 1) % _FRAMES_PER_SYNC;
    this._rings[0].Append(frame, toDisk: this._unsynced == 0);
    for (var i = 0; i < this._condensers.Length; ++i) {
      if (this._condensers[i].Add(frame) is not { } finished)
        return;

      this._rings[i + 1].Append(finished, toDisk: true);
      frame = finished;
    }
  }
}
