namespace DivisonM.Vfs.Overview;

/// <summary>
/// When the copies are counted (§6.13.1): a minute after the mount, when a member is lost or returns, when a
/// repair has run dry, on request, and otherwise once a day. Between two counts it rests ten times as long
/// as the last one took, unless one is requested. Times are those of a steady clock since the mount.
/// </summary>
public sealed class CopyCountSchedule {

  private static readonly TimeSpan _AFTER_MOUNT = TimeSpan.FromMinutes(1);
  private static readonly TimeSpan _DAILY = TimeSpan.FromDays(1);
  private const int _REST = 10;

  private readonly Lock _lock = new();
  private TimeSpan _due = _AFTER_MOUNT, _restedAt = TimeSpan.Zero, _started;
  private bool _requested, _changed;
  private int _begun, _ended;

  /// <summary>Counts at once, or again when a count is under way: that one may have passed the place that changed.</summary>
  /// <returns>The number of the count that will answer, for <see cref="HasEnded"/>.</returns>
  public int Request() {
    lock (this._lock) {
      this._requested = true;
      return this._begun + 1;
    }
  }

  public bool HasEnded(int number) {
    lock (this._lock)
      return this._ended >= number;
  }

  /// <summary>A member was lost or returned, or a repair has run dry.</summary>
  public void Changed() {
    lock (this._lock)
      this._changed = true;
  }

  /// <summary>Whether to count now; if so the count is taken as begun.</summary>
  public bool TryBegin(TimeSpan now) {
    lock (this._lock) {
      if (!this._requested && (now < this._restedAt || (!this._changed && now < this._due)))
        return false;

      (this._requested, this._changed, this._started) = (false, false, now);
      ++this._begun;
      return true;
    }
  }

  /// <param name="counted">False when it ended without a result: it is tried again after a minute, or the rest if that is longer.</param>
  public void Ended(TimeSpan now, bool counted) {
    lock (this._lock) {
      this._ended = this._begun;
      this._restedAt = now + (now - this._started) * _REST;
      this._due = counted ? now + _DAILY : now + _AFTER_MOUNT;
    }
  }
}
