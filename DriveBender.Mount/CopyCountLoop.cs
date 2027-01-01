using DivisonM.Vfs;
using DivisonM.Vfs.Engine;
using DivisonM.Vfs.Overview;

namespace DivisonM.Mount;

/// <summary>
/// Counts the copies of the pool this process has mounted, on a thread of its own, and keeps the last result
/// for the overview (FR-UI-PROTECT). Never throws: a count that fails costs only itself.
/// </summary>
public sealed class CopyCountLoop : IDisposable {

  private static readonly TimeSpan _POLL = TimeSpan.FromMilliseconds(500);
  private static readonly TimeSpan _LAST_COUNT = TimeSpan.FromSeconds(5);

  private readonly IHostEnvironment _host;
  private readonly PoolFileSystem _fs;
  private readonly PoolManifest _manifest;
  private readonly CopyCountSchedule _schedule = new();
  private readonly CancellationTokenSource _stop = new();
  private readonly long _started = System.Diagnostics.Stopwatch.GetTimestamp();
  private readonly Thread _thread;
  private volatile CopyCount? _latest;
  private long _healed;

  public CopyCountLoop(IHostEnvironment host, PoolFileSystem fs, PoolManifest manifest) {
    (this._host, this._fs, this._manifest) = (host, fs, manifest);
    this._latest = CopyCountStore.TryLoad(host, manifest.PoolId);
    fs.Watcher.MemberLost += this._OnMember;
    fs.Watcher.MemberReturned += this._OnMember;
    this._thread = new(this._Run) { IsBackground = true, Name = "copy-count" };
    this._thread.Start();
  }

  /// <summary>The last count, which may be one of an earlier mount.</summary>
  public CopyCount? Latest => this._latest;

  /// <summary>Counts at once and waits for the result.</summary>
  public CopyCount CountNow(OperationContext context) {
    context.Phase("counting copies");
    var number = this._schedule.Request();
    while (!this._schedule.HasEnded(number)) {
      context.ThrowIfStopping();
      if (this._stop.IsCancellationRequested)
        throw new PoolFsException(PoolFsError.Offline, "the pool is being unmounted");

      Thread.Sleep(50);
    }

    return this._lastSucceeded && this._latest is { } count
      ? count
      : throw new PoolFsException(PoolFsError.Offline, "the copies could not be counted: a member does not answer");
  }

  private volatile bool _lastSucceeded;

  private void _OnMember(IVolumeIO member) => this._schedule.Changed();

  private TimeSpan _Now => System.Diagnostics.Stopwatch.GetElapsedTime(this._started);

  private void _Run() {
    while (!this._stop.Token.WaitHandle.WaitOne(_POLL))
      try {
        // a repair has run dry: the healer has nothing left to do and made copies since the last look
        if (this._fs.CopiesHealed is var healed && healed != this._healed && !this._fs.HealPending) {
          this._healed = healed;
          this._schedule.Changed();
        }

        if (this._schedule.TryBegin(this._Now))
          this._Count();
      } catch (OperationCanceledException) {
        return;
      } catch (Exception e) {
        DriveBender.Logger($"[Warning]counting the copies of pool '{this._manifest.Name}' failed: {e.Message}");
      }
  }

  private void _Count() {
    CopyCount? count = null;
    try {
      count = new CopyCounter(this._fs, [.. this._manifest.Members.Select(m => new CountedMember(m.MemberId, m.MemberId.ToString(), false))])
        .Count(this._latest, DateTime.UtcNow, this._stop.Token);
      if (count == null)
        return;

      this._latest = count;
      CopyCountStore.Save(this._host, this._manifest.PoolId, count);
    } catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
      DriveBender.Logger($"[Warning]the copy count of pool '{this._manifest.Name}' could not be kept: {e.Message}");
    } finally {
      this._lastSucceeded = count != null;
      this._schedule.Ended(this._Now, count != null);
    }
  }

  /// <summary>Stops counting; a count stuck on a hung member is left behind.</summary>
  public void Dispose() {
    this._fs.Watcher.MemberLost -= this._OnMember;
    this._fs.Watcher.MemberReturned -= this._OnMember;
    this._stop.Cancel();
    this._thread.Join(_LAST_COUNT);
  }
}
