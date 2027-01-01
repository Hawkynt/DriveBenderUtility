namespace DivisonM.Vfs.Engine;

/// <summary>
/// Adds up the time callers spend inside, those still inside included: one that waits for 30 s shows in every
/// second of them. Divided by the time passed it is how many were inside on average.
/// </summary>
public sealed class OccupancyMeter(TimeProvider? time = null) {

  private readonly TimeProvider _time = time ?? TimeProvider.System;
  private readonly Lock _lock = new();
  private int _inside;
  private long _since;
  private TimeSpan _total;

  public void Enter() => this._Change(1);
  public void Leave() => this._Change(-1);

  public TimeSpan Total => this._Change(0);

  private TimeSpan _Change(int by) {
    lock (this._lock) {
      var now = this._time.GetTimestamp();
      if (this._inside > 0)
        this._total += this._time.GetElapsedTime(this._since, now) * this._inside;

      this._since = now;
      this._inside += by;
      return this._total;
    }
  }
}
