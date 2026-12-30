namespace DivisonM.Mount;

/// <summary>
/// Publishes a mounted pool's statistics at a steady pace, on a thread of its own: the background pump
/// stands still while a reload flushes or a drain copies a large file, and that is when they matter.
/// </summary>
public sealed class MetricsLoop : IDisposable {

  private static readonly TimeSpan _LAST_PUBLISH = TimeSpan.FromSeconds(5);

  private readonly ManualResetEventSlim _stop = new();
  private readonly Thread _thread;

  public MetricsLoop(Action publish, TimeSpan interval) {
    this._thread = new(() => {
      do
        try {
          publish();
        } catch (Exception e) {
          DriveBender.Logger($"[Warning]publishing the pool's statistics failed: {e.Message}");
        }
      while (!this._stop.Wait(interval));
    }) { IsBackground = true, Name = "metrics" };
    this._thread.Start();
  }

  /// <summary>Stops, waiting for a publish under way; one stuck on a hung member is left behind.</summary>
  public void Dispose() {
    this._stop.Set();
    if (!this._thread.Join(_LAST_PUBLISH))
      DriveBender.Logger("[Warning]a member does not answer; the pool's last statistics were not finished");
  }
}
