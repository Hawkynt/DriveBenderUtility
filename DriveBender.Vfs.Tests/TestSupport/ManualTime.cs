namespace DivisonM.Vfs.Tests.TestSupport;

/// <summary>A clock the test moves by hand, so "a while ago" is exact rather than slept for.</summary>
public sealed class ManualTime : TimeProvider {
  private long _ticks = TimeSpan.TicksPerDay;
  public override long TimestampFrequency => TimeSpan.TicksPerSecond;
  public override long GetTimestamp() => Interlocked.Read(ref this._ticks);
  public void Advance(TimeSpan by) => Interlocked.Add(ref this._ticks, by.Ticks);
}
