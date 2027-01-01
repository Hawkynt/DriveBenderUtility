using System.Collections.Concurrent;

namespace DivisonM.Vfs.Engine;

/// <summary>
/// What kind of device sits behind a physical volume, as far as the host can actually tell.
///
/// It is deliberately a THREE-valued answer. A queue depth that suits an SSD makes a spindle
/// thrash, and one that suits a spindle leaves an NVMe idle, so guessing wrong in either
/// direction costs real throughput — and pretending to know is worse than admitting we do not.
/// </summary>
public enum MediaClass {
  Unknown,
  Rotational,
  Solid,
}

/// <summary>
/// Classifies a physical volume by media, cached forever — a disk does not stop spinning
/// halfway through a mount.
///
/// Linux answers authoritatively from sysfs, which is exactly where
/// <see cref="PhysicalVolumeResolver"/> already resolved the whole-disk device name to. Every
/// other platform answers <see cref="MediaClass.Unknown"/>: the Windows equivalent is a
/// DeviceIoControl seek-penalty query, and an untested guess at it would silently mis-tune
/// every pool on that platform. Where the class is unknown the <c>hdd</c>/<c>ssd</c> keys of
/// <c>io.queueDepthPerVolume</c> simply do not bind, and a member name, a role or
/// <c>default</c> does — so the setting stays usable rather than half-working.
/// </summary>
public static class MediaProbe {

  private static readonly ConcurrentDictionary<string, MediaClass> _classified = new(StringComparer.OrdinalIgnoreCase);

  public static MediaClass Classify(string physicalVolumeId)
    => string.IsNullOrEmpty(physicalVolumeId) ? MediaClass.Unknown : _classified.GetOrAdd(physicalVolumeId, _Probe);

  /// <summary>Overrides the classification of one volume — for tests, which have no real hardware to ask.</summary>
  public static void Override(string physicalVolumeId, MediaClass media) => _classified[physicalVolumeId] = media;

  private static MediaClass _Probe(string physicalVolumeId) {
    if (!OperatingSystem.IsLinux() || !physicalVolumeId.StartsWith("/dev/", StringComparison.Ordinal))
      return MediaClass.Unknown;

    try {
      var device = physicalVolumeId["/dev/".Length..];
      var rotational = $"/sys/block/{device}/queue/rotational";
      if (!File.Exists(rotational))
        return MediaClass.Unknown;

      return File.ReadAllText(rotational).Trim() == "1" ? MediaClass.Rotational : MediaClass.Solid;
    } catch (IOException) {
      return MediaClass.Unknown;
    } catch (UnauthorizedAccessException) {
      return MediaClass.Unknown;
    }
  }

}

/// <summary>
/// Per-PHYSICAL-VOLUME I/O admission (<c>CFG.io.queueDepthPerVolume</c>, §6.4).
///
/// Two things the engine needs and had neither of:
///
/// 1. **A fan-out width.** A read that spans several blocks used to load them ONE AT A TIME
///    unless the file was duplicated AND the read was over the mirror-split threshold — so the
///    normal case ran a device at queue depth one, which is the single easiest way to leave
///    most of an SSD's throughput unused. <see cref="FanOutFor"/> says how many block loads a
///    single request may keep in flight, summed over the DISTINCT devices its copies live on:
///    that is what makes several storages in one tier add up rather than take turns.
///
/// 2. **A cap.** Fan-out without a bound is how twenty threads turn into hundreds of
///    outstanding requests at one disk. <see cref="Enter"/> is the per-device gate, and it is
///    keyed by <see cref="IVolumeIO.PhysicalVolumeId"/> rather than by member, because two
///    members carved out of one spindle ARE one queue however the manifest lists them.
///
/// The defaults are asymmetric on purpose. A spindle gets 2 (§6.4: a deep queue on rotating
/// media is seek thrash), a member whose operations park the caller for a network round trip
/// gets 4 (the blocking scheduler bounds the rest), and anything solid or unrecognised gets a
/// depth that scales with the host and is deliberately generous — a cap that binds on a fast
/// local device would cost throughput to protect against nothing.
/// </summary>
public sealed class VolumeQueues {

  /// <summary>The most blocks one request keeps in flight against a single device.</summary>
  private const int _MAX_FAN_OUT_PER_VOLUME = 16;

  /// <summary>The most blocks one request keeps in flight in total, however many devices it spans.</summary>
  private const int _MAX_FAN_OUT = 32;

  private readonly ConcurrentDictionary<string, SemaphoreSlim> _gates = new(StringComparer.OrdinalIgnoreCase);
  private readonly ConcurrentDictionary<Guid, int> _depths = new();
  private IReadOnlyDictionary<Guid, MemberRole> _roles;
  private PoolConfig _config;

  public VolumeQueues(PoolConfig config, IReadOnlyDictionary<Guid, MemberRole> roles) {
    this._config = config;
    this._roles = roles;
  }

  /// <summary>Re-reads the tuning after a live config reload; depths are recomputed on next use.</summary>
  public void UpdateConfig(PoolConfig config) {
    this._config = config;
    this._Reset();
  }

  /// <summary>Roles changed live (a member re-tiered), and the role is one of the depth keys.</summary>
  public void UpdateRoles(IReadOnlyDictionary<Guid, MemberRole> roles) {
    this._roles = roles;
    this._Reset();
  }

  private void _Reset() {
    this._depths.Clear();
    this._gates.Clear(); // a gate sized to the old depth would keep enforcing it forever
  }

  /// <summary>A permit on one device, released when it goes out of scope. A struct, so the hot path does not allocate.</summary>
  public readonly struct Admission(SemaphoreSlim? gate) : IDisposable {
    public void Dispose() => gate?.Release();
  }

  /// <summary>
  /// How long a request will queue behind a device's cap before giving up on the cap and going
  /// anyway. Long enough that no healthy device ever reaches it — at a depth of 2 and ten
  /// milliseconds a request, this is hundreds of queued requests — and finite because the cap is
  /// a TUNING knob and must never become a liveness hazard: a member that hangs while holding a
  /// permit would otherwise keep every later request to that device waiting on a semaphore
  /// instead of on the failover the engine already knows how to do.
  /// </summary>
  private static readonly TimeSpan _ADMISSION_TIMEOUT = TimeSpan.FromSeconds(5);

  /// <summary>
  /// Waits for room at the device behind <paramref name="volume"/>. The permit covers ONE leaf
  /// operation (a block read, a block write) and is never held across a call back into the
  /// engine, so admission can never be part of a cycle.
  /// </summary>
  public Admission Enter(IVolumeIO volume, long bytes = 0) => this.Enter(volume, IoKind.Write, bytes);

  /// <summary>
  /// Waits for room at the device behind <paramref name="volume"/>, holding it to whatever its
  /// manifest allows for this KIND of operation.
  ///
  /// The kind matters because the three compete for a disk on different terms: a read is what an
  /// application is blocked on, a write is what it is blocked on to be safe, and background work is
  /// the pool's own housekeeping, which moves far more data than either and which nobody is waiting
  /// for. An operator who wants to leave a disk usable for something else needs to hold the last one
  /// down without touching the first two.
  /// </summary>
  public Admission Enter(IVolumeIO volume, IoKind kind, long bytes) {
    this._Throttle(volume, kind, bytes);
    var gate = this._GateFor(volume);
    return gate.Wait(_ADMISSION_TIMEOUT) ? new(gate) : new(null); // over-subscribe rather than stall
  }

  /// <summary>
  /// Holds a member to the rate its manifest allows, if it set one.
  ///
  /// A pool is rarely the only thing using a disk. A mechanical drive shared with something else,
  /// or a cloud endpoint with a rate limit and a bill attached, is better served slowly than
  /// saturated. Two independent buckets, because the two limits mean different things: operations
  /// per second is what a seek-bound device runs out of, bytes per second is what a link runs out
  /// of, and a member may want either or both.
  ///
  /// The wait happens BEFORE taking a concurrency permit, so a throttled member never occupies a
  /// slot while doing nothing — otherwise a slow storage would throttle the pool rather than
  /// itself. Combined with load-aware placement, a throttled member simply receives less work: its
  /// in-flight count stays high, and new files go elsewhere.
  /// </summary>
  private void _Throttle(IVolumeIO volume, IoKind kind, long bytes) {
    if (!this._throttles.TryGetValue(volume.MemberId, out var throttle))
      return;

    var wait = throttle.Reserve(kind, bytes);

    // A limit is a target; the delay cap is the promise that honouring it costs no more than this.
    // Past the cap the operation proceeds having paid what it could, so a limit set far too low can
    // slow a pool down and can never wedge it. It bounds the QUEUEING only — device I/O already in
    // flight cannot be cancelled on a synchronous handle, and pretending otherwise would be a
    // guarantee the engine cannot keep.
    if (throttle.DelayCapFor(kind) is { } cap && wait > cap)
      wait = cap;

    this._RecordWait(volume.MemberId, wait);
    if (wait <= TimeSpan.Zero)
      return;

    var heldBack = this._heldBack.GetOrAdd(volume.MemberId, _ => new());
    heldBack.Enter();
    try {
      Thread.Sleep(wait);
    } finally {
      heldBack.Leave();
    }
  }

  private readonly ConcurrentDictionary<Guid, OccupancyMeter> _heldBack = new();

  /// <summary>Time operations have waited because of the member's limits, each counted for itself; never starts over.</summary>
  public TimeSpan TimeHeldBack(Guid memberId)
    => this._heldBack.TryGetValue(memberId, out var meter) ? meter.Total : TimeSpan.Zero;

  /// <summary>
  /// What a member's rate limit is currently costing per operation, as a decaying average in
  /// milliseconds — so the engine's readiness order can SEE a member it is itself holding back.
  ///
  /// The wait happens here, before the volume is touched, which means it is invisible to the
  /// latency EWMA that <see cref="MeasuredVolumeIO"/> keeps: a member limited to a crawl performs
  /// each operation as briskly as ever, it is simply made to wait first. So the readiness score saw
  /// a perfectly healthy member and kept sending it half of every duplicated read by rotation, each
  /// block then costing the full wait. Measured: a 48 MiB read of a duplicated file took 0.04s with
  /// both members healthy and 7.0s with one held to 1 MiB/s, with an untouched copy beside it.
  ///
  /// This closes that gap for the limits the pool applies ITSELF. A genuinely slow DEVICE was
  /// always visible, because its latency is real and lands inside the measurement.
  /// </summary>
  public double ThrottleWaitMsFor(Guid memberId)
    => this._throttleWaitMs.TryGetValue(memberId, out var wait) ? wait : 0.0;

  private readonly ConcurrentDictionary<Guid, double> _throttleWaitMs = new();

  /// <summary>Exponential moving average, so the cost decays once a member stops being held back.</summary>
  private void _RecordWait(Guid memberId, TimeSpan wait) {
    const double alpha = 0.25;
    var sample = wait.TotalMilliseconds;
    this._throttleWaitMs.AddOrUpdate(memberId, sample, (_, previous) => previous + alpha * (sample - previous));
  }

  private readonly ConcurrentDictionary<Guid, MemberThrottle> _throttles = new();

  /// <summary>Applies per-member rate limits; a member absent from the map is unlimited.</summary>
  public void SetThrottles(IEnumerable<(Guid MemberId, MemberLimits Limits)> limits) {
    this._throttles.Clear();
    // the recorded cost describes the limits that were in force; a member whose limit was just
    // lifted must not go on being avoided for a history that no longer applies
    this._throttleWaitMs.Clear();
    foreach (var (memberId, member) in limits)
      if (member.Any)
        this._throttles[memberId] = new(member);
  }

  /// <summary>The simple shape, kept because most callers and every older manifest still speak it.</summary>
  public void SetThrottles(IEnumerable<(Guid MemberId, int MaxIops, long MaxThroughput)> limits)
    => this.SetThrottles(limits.Select(l => (l.MemberId, MemberLimits.Simple(l.MaxIops, l.MaxThroughput))));

  /// <summary>
  /// A pair of token buckets — one counting operations, one counting bytes.
  ///
  /// Each refills continuously at its configured rate and holds at most one second of credit, so a
  /// member idle for a while may burst briefly and then settles to the limit. Deliberately not a
  /// fixed window: a window lets a caller spend the whole allowance instantly and then stall for
  /// the remainder, which reads to a user as a stutter rather than a limit.
  /// </summary>
  private sealed class MemberThrottle(MemberLimits limits) {
    private readonly Lock _lock = new();
    private double _operations = limits.MaxIops;

    // One byte bucket PER KIND. Sharing a single bucket would make the three rates meaningless the
    // moment more than one of them was set: a heal at its own generous rate would spend the credit a
    // read was about to need, and the read's limit would describe nothing.
    private readonly double[] _bytes = [
      limits.ThroughputFor(IoKind.Read),
      limits.ThroughputFor(IoKind.Write),
      limits.ThroughputFor(IoKind.Background),
    ];

    private long _lastTicks = Environment.TickCount64;

    public TimeSpan? DelayCapFor(IoKind kind) => limits.DelayCapFor(kind);

    public TimeSpan Reserve(IoKind kind, long bytes) {
      var rate = limits.ThroughputFor(kind);
      var index = (int)kind;

      lock (this._lock) {
        var now = Environment.TickCount64;
        var elapsed = Math.Max(0, now - this._lastTicks) / 1000.0;
        this._lastTicks = now;

        var wait = 0.0;

        // operations are counted whatever their kind: a seek is a seek, and a disk that runs out of
        // them does not care what the caller wanted
        if (limits.MaxIops > 0) {
          this._operations = Math.Min(limits.MaxIops, this._operations + elapsed * limits.MaxIops) - 1;
          if (this._operations < 0)
            wait = Math.Max(wait, -this._operations / limits.MaxIops);
        }

        // every bucket refills, not just the one being spent, or a kind that goes quiet for a while
        // would come back with no credit and pay for its own idleness
        for (var each = 0; each < this._bytes.Length; ++each) {
          var eachRate = limits.ThroughputFor((IoKind)each);
          if (eachRate > 0)
            this._bytes[each] = Math.Min(eachRate, this._bytes[each] + elapsed * eachRate);
        }

        if (rate > 0 && bytes > 0) {
          this._bytes[index] -= bytes;
          if (this._bytes[index] < 0)
            wait = Math.Max(wait, -this._bytes[index] / (double)rate);
        }

        return TimeSpan.FromSeconds(wait);
      }
    }
  }

  /// <summary>How many block loads a request over <paramref name="copies"/> may keep in flight at once.</summary>
  public int FanOutFor(IReadOnlyList<PhysicalCopy> copies) {
    if (copies.Count == 0)
      return 1;
    if (copies.Count == 1)
      return this.FanOutFor(copies[0].Volume); // the ordinary unduplicated file — no set, no sum

    var counted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    var total = 0;
    for (var index = 0; index < copies.Count; ++index) {
      var volume = copies[index].Volume;
      if (!counted.Add(volume.PhysicalVolumeId))
        continue; // two members on one spindle are one queue, not two

      total += this.FanOutFor(volume);
    }

    return Math.Clamp(total, 1, _MAX_FAN_OUT);
  }

  /// <summary>
  /// How many block loads one request may keep in flight against a SINGLE device — what a read
  /// that is not being split across copies gets, since fanning out wider than the one storage
  /// that will serve it only parks threads on that storage's own cap.
  /// </summary>
  public int FanOutFor(IVolumeIO volume) => Math.Clamp(this.DepthFor(volume), 1, _MAX_FAN_OUT_PER_VOLUME);

  /// <summary>The configured or defaulted queue depth of one member's device.</summary>
  public int DepthFor(IVolumeIO volume) => this._depths.GetOrAdd(volume.MemberId, _ => this._ResolveDepth(volume));

  private SemaphoreSlim _GateFor(IVolumeIO volume)
    => this._gates.GetOrAdd(volume.PhysicalVolumeId, _ => new(this.DepthFor(volume), int.MaxValue));

  /// <summary>
  /// Keys are tried most specific first: this member by name, then its role, then its media
  /// class, then <c>default</c>. Naming a member wins over naming its kind, which is what a
  /// user tuning one troublesome disk expects.
  /// </summary>
  private int _ResolveDepth(IVolumeIO volume) {
    if (this._config.Io?.QueueDepthPerVolume is { } configured)
      foreach (var key in this._KeysFor(volume))
        if (key != null && configured.TryGetValue(key, out var depth) && depth > 0)
          return depth;

    return _DefaultDepthFor(volume);
  }

  private IEnumerable<string?> _KeysFor(IVolumeIO volume) {
    yield return volume.DisplayName;
    yield return this._roles.TryGetValue(volume.MemberId, out var role) ? _RoleKey(role) : _RoleKey(MemberRole.Capacity);
    yield return MediaProbe.Classify(volume.PhysicalVolumeId) switch {
      MediaClass.Rotational => "hdd",
      MediaClass.Solid => "ssd",
      _ => null,
    };
    yield return "default";
  }

  private static string _RoleKey(MemberRole role) => role switch {
    MemberRole.Landing => "landing",
    MemberRole.ReadOnly => "readonly",
    MemberRole.Idle => "idle",
    _ => "capacity",
  };

  private static int _DefaultDepthFor(IVolumeIO volume) {
    if (volume.BlocksCallingThread)
      return 4; // each request parks a thread for a round trip; BlockingIoScheduler bounds the rest

    return MediaProbe.Classify(volume.PhysicalVolumeId) == MediaClass.Rotational
      ? 2 // §6.4: a spindle serves a deep queue by seeking, which is slower than serving it in order
      : Math.Clamp(Environment.ProcessorCount * 4, 32, 256);
  }

}
