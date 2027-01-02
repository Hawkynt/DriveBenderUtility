using DivisonM.Vfs.Caching;
using DivisonM.Vfs.Integrity;

namespace DivisonM.Vfs.Engine;

/// <summary>One member as the engine sees it: its I/O backend plus manifest facts.</summary>
public sealed record EngineMember(IVolumeIO Io, MemberRole Role = MemberRole.Capacity, long ReserveBytes = 0,
  int MaxIops = 0, long MaxThroughput = 0) {

  /// <summary>
  /// The per-kind limit set. Defaults to the simple one-rate shape built from the pair above, so a
  /// caller that only knows about <c>maxThroughput</c> keeps working unchanged.
  /// </summary>
  public MemberLimits Limits { get; init; } = MemberLimits.None;

  /// <summary>What this member is actually held to, whichever shape the caller supplied.</summary>
  public MemberLimits EffectiveLimits => this.Limits.Any
    ? this.Limits with { MaxIops = this.Limits.MaxIops > 0 ? this.Limits.MaxIops : this.MaxIops }
    : MemberLimits.Simple(this.MaxIops, this.MaxThroughput);
}

/// <summary>
/// The VFS engine (CMP-VFS) over a set of pool members: presents the merged logical
/// namespace (FR-DIR), hides on-disk sidecars (FR-HIDE), serves block-aligned cached
/// reads with read-ahead (FR-RA) and mirror block routing (FR-MIRROR), reports
/// duplication-aware pool statistics (FR-STAT), and executes journalled, crash-safe
/// mutations (SAFE-WAL/SAFE-ORDER): every write is durable on all reachable copies
/// before it is acknowledged (M2 semantics — the tiered write-back cascade of M3
/// relaxes latency, never durability).
/// </summary>
public sealed class PoolFileSystem : IPoolFileSystem {

  private readonly Guid _poolId;
  private readonly IReadOnlyList<EngineMember> _members;
  private readonly CacheInstance _cache;
  private PoolConfig _config;
  private readonly PlacementResolver _placement;
  private readonly HandleTable _handles = new();
  private readonly Journal _journal;
  private readonly WriteBufferManager _writeBuffer;
  private readonly PoolTrash _trash;
  private readonly PoolSnapshots _snapshots;

  /// <summary>
  /// Paths at least one snapshot still points at the LIVE file for.
  ///
  /// The whole point of holding this in memory: a pool with no snapshots answers "is this pinned"
  /// with one lookup on an empty set, and a pool with snapshots answers it once per file and then
  /// never again, because a path leaves the set the moment its content has been preserved.
  /// </summary>
  private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _pinned = new(PoolPaths.PathComparer);

  /// <summary>
  /// Taking a snapshot excludes preserving a version, and nothing else. A preserve ends by dropping
  /// the path from <see cref="_pinned"/>, and a snapshot taken while it ran pinned that path anew: the
  /// drop then undid the new pin, and every later write to the file went unpreserved for a snapshot
  /// that still pointed at it. Preserves share the lock among themselves.
  /// </summary>
  private readonly ReaderWriterLockSlim _snapshotTaking = new(LockRecursionPolicy.SupportsRecursion);
  private readonly IntegrityService _integrity;
  private readonly ReadVerifier _readVerifier;

  /// <summary>Per-shard hashes and parity for files of a useful size (docs/Issues.md, "Integrity v2").</summary>
  private readonly BlockIntegrity _blocks;

  private Thread? _indexer;
  private volatile bool _indexerStopping;
  private readonly SemaphoreSlim _indexSignal = new(0);
  private readonly ActivityFeed _activity;
  // FR-RA, double-buffered: how many read-ahead chains one path may have running at once. With
  // ONE, the reader stalls at every window boundary — the chain that would fetch window N+1 is
  // not allowed to start until the chain fetching window N has finished, so the moment the
  // application catches up with the frontier it waits at device latency instead of cache latency.
  // Two means the next window is already loading while the current one is being consumed, which
  // is the whole point of a read-ahead. It is not more than two because the windows themselves
  // double as access stays sequential, so two chains already cover a long way ahead, and every
  // extra chain is another set of threads competing for the same device queue.
  private const int _MAX_PREFETCH_CHAINS = 2;
  private readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> _prefetching = new(PoolPaths.PathComparer);

  /// <summary>Claims one of this path's read-ahead slots; false when they are all in use.</summary>
  private bool _TryBeginPrefetch(string path) {
    while (true) {
      if (this._prefetching.TryAdd(path, 1))
        return true;

      if (!this._prefetching.TryGetValue(path, out var running))
        continue; // it was released between the two calls — try to claim it afresh

      if (running >= _MAX_PREFETCH_CHAINS)
        return false;

      if (this._prefetching.TryUpdate(path, running + 1, running))
        return true;
    }
  }

  private void _EndPrefetch(string path) {
    while (true) {
      if (!this._prefetching.TryGetValue(path, out var running))
        return;

      // the last one out REMOVES the key rather than leaving a zero behind: a mount that reads a
      // million files would otherwise accumulate a million entries that are never looked at again
      if (running <= 1) {
        if (((ICollection<KeyValuePair<string, int>>)this._prefetching).Remove(new(path, running)))
          return;

        continue; // the value changed under us — re-read and decide again
      }

      if (this._prefetching.TryUpdate(path, running - 1, running))
        return;
    }
  }

  // FR-STAGED-WRITE: a file between Create and its last Close lives under a temp physical name
  // (*.TEMP.$DRIVEBENDER, hidden on disk), so it never looks fully written until it is. The value
  // is the still-open Create journal sequence — the atomic temp→final rename is the LAST action
  // before that intent completes; a crash before it leaves only temps the recovery sweep removes.
  private readonly System.Collections.Concurrent.ConcurrentDictionary<string, long> _staging = new(PoolPaths.PathComparer);

  /// <summary>
  /// Staged paths that REPLACE an existing file (an overwrite: truncated to nothing, then written
  /// again). The old copies stay under the real name until the publish renames the replacement over
  /// them, so a replacement that is not published leaves the old file where it was.
  /// </summary>
  private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _overwrites = new(PoolPaths.PathComparer);

  /// <summary>
  /// Byte ranges of a file still being written (new, or an overwrite's replacement) whose write
  /// FAILED and has not been written successfully since. A file with such a range inside its length
  /// is not what its writer meant, so its last close does not publish it: a new file never appears
  /// half-written, and an overwrite leaves the old file. A writer that recovers, making room and
  /// writing the range again, clears it, and its file is published as any other.
  /// </summary>
  private readonly System.Collections.Concurrent.ConcurrentDictionary<string, List<(long Start, long End)>> _failedRanges = new(PoolPaths.PathComparer);

  private static string _StagedNameOf(string normalized) => normalized + "." + DriveBender.DriveBenderConstants.TEMP_EXTENSION;

  /// <summary>What the healer and the drainer check before publishing a copy they made without holding the file.</summary>
  private readonly WriteWatch _writeWatch = new();

  /// <summary>Files being written through a stripe session (docs/IncomingFiles.md), by pool path.</summary>
  private readonly System.Collections.Concurrent.ConcurrentDictionary<string, StripeSession> _stripes = new(PoolPaths.PathComparer);

  /// <summary>
  /// Stripe sessions already completed whose publish has not yet succeeded: the finals that are
  /// WHOLE, and whether the file is short of its duplication level. A retried publish must use this
  /// list rather than "every temp with the staged name", which also names a final whose fill failed
  /// and whose temp could not be removed — a torn copy, which the retry would rename into place.
  /// </summary>
  private readonly System.Collections.Concurrent.ConcurrentDictionary<string, (IReadOnlyList<PhysicalCopy> Whole, bool HealAfter)> _completedStripes = new(PoolPaths.PathComparer);

  /// <summary>Striped files closed under the performance policy, published in the background.</summary>
  private readonly System.Collections.Concurrent.ConcurrentQueue<string> _deferredPublishes = new();

  /// <summary>Closed files waiting for the background publisher (write.closeIsDurable off; see _QueuesPublish).</summary>
  private readonly System.Collections.Concurrent.ConcurrentQueue<string> _closedPublishes = new();
  private readonly SemaphoreSlim _closedPublishSignal = new(0);
  private int _closedPublishesPending;
  private Thread[]? _closedPublishers;
  private volatile bool _closedPublisherStopping;

  /// <summary>
  /// How many closed files may wait to be published before a close publishes its own file inline.
  /// The bound keeps the window a power cut can reach short when files arrive faster than the disks
  /// take them, and it is what turns an endless stream of small files into back-pressure rather than
  /// an ever-growing backlog of unsaved work.
  /// </summary>
  private const int _MAX_CLOSED_PUBLISHES_PENDING = 2048;


  private static bool _IsStagedName(string physical)
    => physical.EndsWith("." + DriveBender.DriveBenderConstants.TEMP_EXTENSION, StringComparison.OrdinalIgnoreCase);

  /// <summary>The physical name data ops must use: the staged temp while the file is being written, the real name after.</summary>
  private string _DataName(string normalized) => this._staging.ContainsKey(normalized) ? _StagedNameOf(normalized) : normalized;

  // SAFE-OFFLINE: namespace changes an offline member missed (deletes/renames) — replayed on
  // its return so stale files never resurrect into the pool
  private readonly TombstoneLog _tombstones;

  // FR-HEAL: paths whose duplication level must be re-established (a member returned, or a
  // scan found owed copies); drained incrementally by the background HealJob
  private readonly System.Collections.Concurrent.ConcurrentQueue<string> _healQueue = new();

  // Open "edit session" intents, by data path: one journal intent covering every write to a file
  // whose writes land on ALL its copies before returning, completed when the file is next flushed,
  // closed by its last writer, deleted, or unmounted. See Write.
  private readonly System.Collections.Concurrent.ConcurrentDictionary<string, long> _writeSessions = new(PoolPaths.PathComparer);
  private int _healScanRequested;
  private IEnumerator<string>? _healScan; // advanced only by HealStep (single pump thread)

  /// <summary>
  /// When to look again because a file was left under-duplicated, or default when nothing is owed.
  ///
  /// Healing is event-driven: a member returning asks for a scan, and the scan walks every file
  /// once. A file that could not be placed AT THAT MOMENT was simply dropped — the comment said a
  /// later heal would converge, but nothing schedules a later heal, so "later" meant the next
  /// member event, which may never come. A member returning is exactly when placement briefly
  /// fails, too: reachability is cached for about a second, so the first files the scan reaches see
  /// the returning member as still offline and find nowhere to put a copy. They stayed
  /// single-copy for the life of the mount while the files behind them in the queue healed
  /// normally, which is why this looked like slowness rather than permanent lost redundancy.
  /// </summary>
  private DateTime _healRetryAtUtc = DateTime.MaxValue;

  private static readonly TimeSpan _HEAL_RETRY_DELAY = TimeSpan.FromSeconds(15);

  // degraded-write warnings deduplicate per path; cleared when membership changes
  private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _degradedAckWarned = new(PoolPaths.PathComparer);

  // FR-STRIPE-READY: outstanding I/O per member — the stripe selector routes each block to the
  // storage that is READY, so a fast/idle SSD naturally takes more blocks than a slow/busy HDD
  private readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, int> _memberLoad = new();

  private void _BeginIo(Guid memberId) => this._memberLoad.AddOrUpdate(memberId, 1, static (_, v) => v + 1);
  private void _EndIo(Guid memberId) => this._memberLoad.AddOrUpdate(memberId, 0, static (_, v) => Math.Max(0, v - 1));

  // SAFE-DEGRADE, latency side: a storage that just failed an operation is almost certainly
  // about to fail the next one, and on a real dying disk that failure arrives via a driver
  // timeout measured in SECONDS. Trying it first for every block of a large read turns one bad
  // member into a pool-wide stall even though a healthy copy sits right beside it. A member that
  // throws is therefore parked at the BACK of the readiness order for a short window — never
  // removed, because it may simply have hit one bad sector and failover must stay a fallback,
  // not a fork in the code.
  private readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, long> _memberFaultedTicks = new();
  private const long _FAULT_COOLDOWN_MS = 5_000;

  private void _NoteMemberFault(Guid memberId) => this._memberFaultedTicks[memberId] = Environment.TickCount64;

  private bool _IsCoolingDown(Guid memberId) {
    if (!this._memberFaultedTicks.TryGetValue(memberId, out var at))
      return false;

    if (Environment.TickCount64 - at < _FAULT_COOLDOWN_MS)
      return true;

    // Expired entries are PRUNED rather than left to age in place: the fast path below is
    // "nothing has ever failed", and a single transient error hours ago would otherwise cost
    // every later read a lookup per copy per block for the lifetime of the mount.
    this._memberFaultedTicks.TryRemove(memberId, out _);
    return false;
  }

  /// <summary>
  /// Readiness score: a recent failure sinks a member outright, then queued work, then what it
  /// actually costs to use — lower is readier.
  ///
  /// The cost term is two things added together because a member can be slow in two ways the engine
  /// learns about differently. A slow DEVICE shows up in the measured latency, which is real time
  /// spent inside the volume. A member the pool is deliberately RATE-LIMITING does not: the wait is
  /// imposed before the volume is touched, so its operations look as brisk as anything else's and
  /// only the queue knows better. Leaving that out meant a member limited to a crawl was ranked
  /// equal to a healthy one and kept drawing half of every duplicated read.
  /// </summary>
  /// <summary>
  /// The admission hook the pool's own whole-file transfers pass their chunks through, so a drain or
  /// a heal is held to the destination member's rate limit exactly as a block write is.
  ///
  /// <see cref="WholeFilePublisher"/> streams straight into the member, so it never reached
  /// <see cref="VolumeQueues.Enter"/> and no limit applied — which made the largest thing the pool
  /// ever does to a disk the one thing that ignored the operator's "go easy on this member".
  /// Measured before the fix: a 24 MiB heal onto a member limited to 1 MiB/s finished in under six
  /// seconds.
  /// </summary>
  /// <summary>
  /// Charges one member for a chunk of the pool's own background copying, blocking until that
  /// member's limits allow it. Handed to the media/recovery/trash paths so an administrative copy
  /// is held to the same allowance as a drain (§6.4 "even heal and exchange").
  /// </summary>
  public void AdmitBulk(IVolumeIO member, long bytes) {
    if (this._abortBackground)
      throw new OperationCanceledException(
        "the pool is shutting down; this background copy is journalled and resumes on the next mount");

    this._queues.Enter(member, IoKind.Background, bytes).Dispose();
  }

  private volatile bool _abortBackground;

  /// <summary>
  /// Stops the pool's own copying at the next chunk boundary, for a shutdown that has waited long
  /// enough (FR-CLEAN-UNMOUNT).
  ///
  /// A clean unmount quiesces the scheduler first, which is right on a healthy pool: the drain
  /// finishes in well under a second and nothing is left over. But one unit of that work is a WHOLE
  /// FILE, so a deadline between units cannot bound it — eight megabytes down a member held to
  /// 64 KiB/s is over two minutes inside a single pump, the unmount request times out, and the
  /// process is killed. Throttling a disk must not cost the ability to shut down.
  ///
  /// Abandoning is safe and is deliberately preferred over finishing at full speed, which would
  /// only be bounded by the size of the file and would ignore the very limit the operator set. What
  /// is dropped is a copy the journal already describes: the intent stays incomplete, the staging
  /// file is orphaned, and the next mount reconciles both — the same state a power cut mid-drain
  /// leaves, which is separately covered. Nothing acknowledged is involved; durability belongs to
  /// <see cref="Unmount"/>, which runs afterwards and flushes on the foreground path this does not
  /// touch.
  /// </summary>
  public void AbortBackgroundWork() => this._abortBackground = true;

  private Action<long>? _AdmitBulkBetween(IVolumeIO source, IVolumeIO target)
    => WholeFilePublisher.Pace(this.AdmitBulk, source, target);

  /// <summary>
  /// Where a NEW file goes: <see cref="_LoadScore"/>, counting each file still being written that
  /// this member will keep as one more operation already queued here.
  ///
  /// A stripe session sends a file's blocks to whichever disk of the group is free first, so while a
  /// burst is written every disk carries about the same in-flight load, and that load stops telling
  /// the disks apart. The disks that keep a file must still end up holding all of it (the fill at
  /// close), so an open file is work owed to them. Found by a burst of 21 files on two identical
  /// members, every one kept by the first (0 / 21): with the in-flight load level, the free-space
  /// tie-break decided, and two members on one device report the same free space.
  ///
  /// Only placement counts this. Block routing must not: steering blocks away from the disks that
  /// keep the file would only make the fill copy more.
  /// </summary>
  private double _PlacementLoad(IVolumeIO volume) {
    var keeping = 0;
    foreach (var session in this._stripes.Values)
      if (session.KeepsOn(volume.MemberId))
        ++keeping;

    return this._LoadScore(volume, keeping);
  }

  private double _LoadScore(IVolumeIO volume) => this._LoadScore(volume, 0);

  private double _LoadScore(IVolumeIO volume, int owed) {
    if (this._IsCoolingDown(volume.MemberId))
      return 1_000_000.0;

    var inflight = (this._memberLoad.TryGetValue(volume.MemberId, out var queued) ? queued : 0) + owed;

    // What one more operation here is expected to cost: everything already queued, plus this one,
    // each taking what an operation on this member currently takes.
    //
    // The queue used to be weighted at a flat 1000 and the cost added beside it, which made "one
    // operation already in flight" exactly as bad as "every operation here takes a second". On a
    // healthy pool that is harmless — the cost term is ~0 and the queue orders the members, which is
    // what spreads load. It stops being harmless the moment one member is genuinely slow: a healthy
    // member with a single request outstanding scored 1000 and a member costing a full second per
    // block scored about the same, so a duplicated read kept being handed back to the slow one every
    // time the fast one was momentarily busy. Multiplying instead of adding keeps the load-spreading
    // (idle members still separate by queue depth, via the epsilon) and makes a slow member lose to
    // a busy fast one, which is the whole point of having two copies.
    //
    // Two further rules keep the measurement from deciding what it cannot tell apart. Both were found
    // by placement sending every new file to ONE of two identical members, 20 / 0.
    //
    // Latency below the floor counts AS the floor. Sub-millisecond readings are noise — a cold first
    // call, a cache hit, a scheduler tick — and ranked strictly they broke every tie, so the free-space
    // tiebreak that is meant to spread an idle pool never got a turn: 0.25 ms beat 0.003 ms every time.
    //
    // A measurement not refreshed within LatencyStaleAfter is ignored. An average only moves when the
    // member is used, so the member not chosen kept its first reading forever — here a cold-start
    // sample from mount, on real hardware the half-second of a spun-down disk waking — and was never
    // chosen again to correct it. Forgotten, it takes the next file and is measured honestly; a
    // member that really is slow shows it again at once, and is avoided again. One second, not
    // five: a burst of new files is over in a few seconds, and on a CI runner's slow disk a
    // five-second window let a mount-time reading decide an entire 21-file burst (21 / 0) — the
    // cost of the shorter window is at most one probing file a second on a member idle and slow.
    const double perOperationFloorMs = 1.0;
    var measuredMs = volume is MeasuredVolumeIO { Samples: > 0 } measured && measured.SinceLastSample < LatencyStaleAfter
      ? measured.AverageLatencyMs
      : 0.0;
    var perOperation = Math.Max(perOperationFloorMs, measuredMs) + this._queues.ThrottleWaitMsFor(volume.MemberId);

    return (inflight + 1) * perOperation;
  }

  /// <summary>How long a member's measured latency still counts for placement and read routing once it stops being refreshed.</summary>
  public static readonly TimeSpan LatencyStaleAfter = TimeSpan.FromSeconds(1);
  private readonly ShadowNamespace _shadow = new();
  private readonly MissedWrites _missed = new();

  /// <summary>
  /// Held SHARED by every operation that writes, creates, moves or removes something under a path —
  /// foreground and background alike — and EXCLUSIVELY by a folder rename.
  ///
  /// A folder rename moves every file under it at once, and until this existed it held a lease on
  /// the two folder paths and on no file inside them. So a write to a child could land between the
  /// rename flushing the children and moving the tree: its acknowledged copy was already on disk
  /// and moved with the folder, but the copy it still owed sat in the write buffer under the OLD
  /// path — and when that flushed there was nothing there any more, so it was dropped. The copies
  /// then disagreed for good: reads from the stale one returned the old bytes, and losing the
  /// other disk lost the write. A crossing test caught it in about one trial in forty.
  ///
  /// Leasing each child instead cannot close it: a handle opened after the rename looked is a child
  /// it never saw. And writes were only the first case: a CREATE that resolved its parent before the
  /// rename and placed the file after it recreated the old folder to hold it — whereupon every later
  /// create in the same copy saw that folder exist and went into it too, splitting one copy between
  /// the new name and a resurrected old one. The landing-zone drainer and the healer did the same
  /// with the folders they create on their target.
  ///
  /// Taken BEFORE any file lease, everywhere — the folder rename included — so it can never invert
  /// against a lease. Uncontended except against a folder rename, which is rare, so an operation pays
  /// one uncontended shared acquire.
  /// </summary>
  private readonly ReaderWriterLockSlim _folderRenameGate = new(LockRecursionPolicy.SupportsRecursion);

  private readonly struct GateHold(ReaderWriterLockSlim gate, bool exclusive) : IDisposable {
    public void Dispose() {
      if (exclusive)
        gate.ExitWriteLock();
      else
        gate.ExitReadLock();
    }
  }

  private GateHold _EnterNamespaceShared() {
    this._folderRenameGate.EnterReadLock();
    return new(this._folderRenameGate, false);
  }

  private GateHold _EnterNamespaceExclusive() {
    this._folderRenameGate.EnterWriteLock();
    return new(this._folderRenameGate, true);
  }

  /// <summary>
  /// Wraps a bulk copy's per-chunk pacing so the copy is ABANDONED at its next chunk once a folder
  /// rename is waiting for the gate. A background move holds the gate for the whole file, which on a
  /// throttled member can be minutes; a rename must not wait that out, and a move is always safe to
  /// abandon — the original is untouched until the copy is complete.
  /// </summary>
  private Action<long> _AbandonForFolderRename(Action<long>? pace) => bytes => {
    if (this._folderRenameGate.WaitingWriteCount > 0)
      throw new OperationCanceledException("A folder rename is waiting; the move is retried after it");

    pace?.Invoke(bytes);
  };

  // FR-PAR / §6.4: how wide a request may fan out across the storages behind it, and how much
  // any one device is allowed to have outstanding at once (CFG.io.queueDepthPerVolume)
  private readonly VolumeQueues _queues;
  private readonly MemberWatcher _watcher;
  private readonly Func<DateTime> _clock;
  private long _readAheadMin;
  private long _readAheadMax;
  private bool _readAheadEnabled;
  private bool _readAheadAdaptive;
  private long _mirrorSplitThreshold;
  private MemberLossPolicy _memberLossPolicy;
  private MountOptions? _mountOptions;

  public PoolFileSystem(Guid poolId, IReadOnlyList<EngineMember> members, CacheInstance cache, PoolConfig effectiveConfig, Journal? journal = null, Func<DateTime>? clock = null) {
    this._poolId = poolId;
    this._members = members;
    this._reserves = members.Where(m => m.ReserveBytes > 0).ToDictionary(m => m.Io.MemberId, m => m.ReserveBytes);
    this._cache = cache;
    this._config = effectiveConfig;
    this._journal = journal ?? new(new MemberJournalStore([.. members.Select(m => m.Io)]));
    this._clock = clock ?? (static () => DateTime.UtcNow);
    this._writeBuffer = new(cache, this._clock);
    this._trash = new([.. members.Select(m => m.Io)], this._journal, this._clock, this.AdmitBulk);
    this._snapshots = new([.. members.Select(m => m.Io)], this._journal, this._clock, this.AdmitBulk);
    this._integrity = new([.. members.Select(m => m.Io)], effectiveConfig.Integrity?.OnExternalEdit ?? ExternalEditPolicy.AcceptNewest, this.AdmitBulk);
    this._integrity.FileGuard = this._HoldForScrub;
    // with the checksum database off, nothing is recorded about content — block indexes included
    this._blocks = new([.. members.Select(m => m.Io)], effectiveConfig.Integrity?.Parity ?? 2,
      effectiveConfig.Integrity?.ChecksumDb == false ? long.MaxValue : Math.Max(1, SizeSpec.ParseBytes(effectiveConfig.Integrity?.BlockIndexMinSize ?? "1")),
      this.AdmitBulk);
    this._writeWatch.Listener = this._blocks.Changed;
    this._blocks.QueuedCallback = () => this._indexSignal.Release();
    this._blocks.Stopping = () => this._indexerStopping;
    this._readVerifier = new(this._integrity, this._Invalidate, this._RepairAfterReadCheck);
    this._activity = new(clock: this._clock);
    this._placement = new(
      poolId,
      [.. members.Select(m => m.Io)],
      cache.Metadata,
      effectiveConfig,
      members.ToDictionary(m => m.Io.MemberId, m => m.Role),
      members.ToDictionary(m => m.Io.MemberId, m => m.ReserveBytes),
      this._PlacementLoad, // new files go where the least work is already queued, or owed
      member => this._IsCoolingDown(member.MemberId), // and never at one that just refused a write
      this._missed);

    this._queues = new(effectiveConfig, members.ToDictionary(m => m.Io.MemberId, m => m.Role));
    this._queues.SetThrottles(members.Select(m => (m.Io.MemberId, m.EffectiveLimits)));
    this._tombstones = new([.. members.Select(m => m.Io)]);
    this._watcher = new([.. members.Select(m => m.Io)]);
    this._watcher.MemberLost += this._OnMemberLost;
    this._watcher.MemberReturned += this._OnMemberReturned;
    this._ApplyRuntimeConfig(effectiveConfig);
  }

  private void _ApplyRuntimeConfig(PoolConfig config) {
    var readAhead = config.ReadAhead;
    this._readAheadEnabled = readAhead?.Enabled ?? true;
    this._readAheadMin = SizeSpec.ParseBytes(readAhead?.MinWindow ?? "1MiB");
    this._readAheadMax = SizeSpec.ParseBytes(readAhead?.MaxWindow ?? "8MiB");
    this._readAheadAdaptive = readAhead?.Adaptive ?? true;
    this._mirrorSplitThreshold = SizeSpec.ParseBytes(config.Io?.MirrorReadSplitThreshold ?? "8MiB");
    this._memberLossPolicy = config.Resilience?.OnMemberLoss ?? MemberLossPolicy.RetainMetadata;

    // with the checksum database off there is nothing to check a read against
    this._readVerifier.Mode = config.Integrity?.ChecksumDb == false
      ? ReadVerification.Never
      : config.Integrity?.VerifyReads ?? ReadVerification.Never;

    // the repair strength and the protected size follow a live reload: new indexes use them, and
    // existing ones keep the parity they record
    if (this._blocks != null) {
      this._blocks.ParityShards = config.Integrity?.Parity ?? 2;
      this._blocks.MinFileBytes = config.Integrity?.ChecksumDb == false
        ? long.MaxValue
        : Math.Max(1, SizeSpec.ParseBytes(config.Integrity?.BlockIndexMinSize ?? "1"));
    }
  }

  public PlacementResolver Placement => this._placement;
  public Journal Journal => this._journal;
  public WriteBufferManager WriteBuffer => this._writeBuffer;
  public PoolTrash Trash => this._trash;
  public PoolSnapshots Snapshots => this._snapshots;
  public IntegrityService Integrity => this._integrity;
  public ActivityFeed Activity => this._activity;
  public Caching.CacheInstance Cache => this._cache;
  public MemberWatcher Watcher => this._watcher;
  public ShadowNamespace Shadow => this._shadow;
  public MemberLossPolicy MemberLossPolicy => this._memberLossPolicy;

  /// <summary>Every member the pool was mounted with, reachable or not.</summary>
  public IEnumerable<IVolumeIO> Members => this._members.Select(m => m.Io);

  /// <summary>Whether two copies on one disk count as two (<c>placement.shadowNeverSamePhysical</c> is off).</summary>
  public bool AllowsSameDisk => this._config.Placement?.ShadowNeverSamePhysical == false;

  /// <summary>New files and replacements not published yet; on the members they have a hidden name.</summary>
  internal IEnumerable<string> StagedFiles => this._staging.Keys;

  /// <summary>Whether the copies of a file are still being made by its writer.</summary>
  internal bool IsBeingWritten(string normalized)
    => this._staging.ContainsKey(normalized) || this._writeSessions.ContainsKey(normalized) || this._writeBuffer.IsDirty(normalized);

  /// <summary>Whether a member's copy of a file is known to be an old version.</summary>
  internal bool MissedAWrite(string normalized, Guid memberId) => this._missed.Contains(normalized, memberId);

  /// <summary>How many copies the healer has made since the mount.</summary>
  public long CopiesHealed => Interlocked.Read(ref this._copiesHealed);

  private long _copiesHealed;

  /// <summary>Files damaged beyond repair that are still there.</summary>
  public DamagedFiles Damaged { get; } = new();

  /// <summary>
  /// Something the pool's owner may want to know about was done, by whoever called or by the pool itself: a
  /// repair with its file (or the first of several), a snapshot with its name, the bin; and how many.
  /// Raised on the thread that did it, which must not be held up.
  /// </summary>
  public event Action<Changes.ChangeKind, string?, int>? Noticed;

  private void _Notice(Changes.ChangeKind kind, string? what, int count) {
    if (count > 0)
      this.Noticed?.Invoke(kind, what, count);
  }

  /// <summary>Polls member reachability and reacts per the drive-loss policy; the host/scheduler drives this (§10 SAFE-DEGRADE).</summary>
  public bool PollMembers() {
    var changed = this._watcher.Poll();

    // a member that went and came back between two polls: only the writes that missed it know
    foreach (var member in this._members)
      if (this._missed.IsAway(member.Io.MemberId) && member.Io.IsOnline && this._watcher.IsConsideredOnline(member.Io.MemberId)) {
        this._OnMemberReturned(member.Io);
        changed = true;
      }

    return changed;
  }

  /// <summary>
  /// Applies non-structural config changes to a mounted pool without unmount (CFG.reload):
  /// write policy, tiers, read-ahead, drive-loss policy, and cache sizing. Shrinking the
  /// cache flushes dirty write-buffer data down to the new cap first, never dropping it
  /// (SAFE-NOLOSS). Membership changes are not reload-able and are rejected.
  /// </summary>
  public void ReloadConfig(PoolConfig newConfig) {
    ConfigValidator.Validate(newConfig, GC.GetGCMemoryInfo().TotalAvailableMemoryBytes);

    // shrinking caches must not strand dirty data: flush everything owed first (SAFE-NOLOSS)
    if (this._writeBuffer.DirtyPaths.Count > 0)
      foreach (var path in this._writeBuffer.DirtyPaths)
        this.FlushPath(path);

    this._config = newConfig;
    this._ApplyRuntimeConfig(newConfig);

    // placement reads its tuning live from the config reference it was given; refresh caches so new policy takes effect
    this._cache.Metadata.InvalidatePool(this._poolId);
    this._placement.UpdateConfig(newConfig);
    this._queues.UpdateConfig(newConfig);
    this._activity.Publish(ActivityKind.Recovery, "", reason: "config reloaded");
    DriveBender.Logger("Configuration reloaded live");
  }

  /// <summary>
  /// Applies changed member roles live (reconfigure storage without remount): new writes land
  /// per the new tier layout right away; already-placed data moves via the drainer/rebalancer.
  /// </summary>
  public void UpdateMemberRoles(IReadOnlyDictionary<Guid, MemberRole> roles) {
    this._placement.UpdateRoles(roles);
    this._queues.UpdateRoles(roles); // the role is one of the queue-depth keys
    this._placement.InvalidateAll();
    this._activity.Publish(ActivityKind.Recovery, "", reason: "member roles reloaded");
    DriveBender.Logger("Member roles reloaded live");
  }

  /// <summary>
  /// Applies the manifest's per-member rate limits (<c>maxIops</c>, <c>maxThroughput</c>) to a
  /// RUNNING pool.
  ///
  /// These were read once, when the engine built its members, and a live reload did not touch them —
  /// it reloaded the config, the member roles and the duplication level, so everything ELSE the
  /// manifest says could be changed under a mounted pool and this one thing silently could not. The
  /// setting exists precisely for the situation you cannot unmount for ("the pool is taking too much
  /// of that disk, ease off"), which made it the least useful thing to require a remount.
  /// </summary>
  public void UpdateMemberReserves(IReadOnlyDictionary<Guid, long> reserves) {
    this._reserves = reserves;
    this._placement.UpdateReserves(reserves);
    this._placement.InvalidateAll();
    this._activity.Publish(ActivityKind.Recovery, "", reason: "member reserves reloaded");
    DriveBender.Logger("Member reserves reloaded live");
  }

  /// <summary>
  /// Bytes reserved on each member (<c>reserveBytes</c>): room the pool must never consume there.
  /// Replaced whole by a live reload; read without a lock.
  /// </summary>
  private volatile IReadOnlyDictionary<Guid, long> _reserves;

  private long _ReserveOf(Guid memberId) => this._reserves.TryGetValue(memberId, out var bytes) ? bytes : 0;

  /// <summary>
  /// Refuses growth that would reach into a member's reserve, before any byte lands. A reserve is a
  /// promise to leave room, and placement keeping it for NEW files was only half of it: a write that
  /// grew a file went straight through. Members sharing a physical volume are counted together, as
  /// <see cref="StatFs"/> counts them: each of their copies needs the room, from one pool of free
  /// space less all of their reserves. Without a reserve on any of them this costs nothing at all,
  /// not even the growth, which is only worked out when it matters.
  /// </summary>
  private void _RefuseIntoReserve(string path, IEnumerable<IVolumeIO> holders, Func<long> growth) {
    var reserves = this._reserves;
    if (reserves.Count == 0)
      return;

    long? needed = null;
    foreach (var volume in holders.GroupBy(h => h.PhysicalVolumeId, StringComparer.OrdinalIgnoreCase)) {
      var members = volume.DistinctBy(h => h.MemberId).ToArray();
      var reserved = members.Sum(m => reserves.TryGetValue(m.MemberId, out var bytes) ? bytes : 0);
      if (reserved <= 0)
        continue;

      needed ??= growth();
      if (needed <= 0)
        return;

      var free = members[0].BytesFree;
      if (free - reserved < needed * volume.Count())
        throw new PoolFsException(PoolFsError.NoSpace,
          $"'{path}' would grow into the room reserved on {members[0].DisplayName} ({reserved:N0} bytes reserved, {Math.Max(0, free - reserved):N0} usable)");
    }
  }

  public void UpdateMemberLimits(IEnumerable<(Guid MemberId, MemberLimits Limits)> limits) {
    this._queues.SetThrottles(limits);
    this._activity.Publish(ActivityKind.Recovery, "", reason: "member rate limits reloaded");
    DriveBender.Logger("Member rate limits reloaded live");
  }

  /// <summary>
  /// Records which members a content change of this file passes by (SAFE-OFFLINE). Called under the
  /// path's write lease on BOTH sides of the change: before the copies are resolved, so a member back
  /// but not yet dealt with is left out of them; after the change, for one that dropped out during it.
  /// </summary>
  private void _NoteMissedWrite(string normalized) {
    foreach (var member in this._members) {
      var id = member.Io.MemberId;
      if (!member.Io.IsOnline)
        this._missed.WentAway(id);
      if (this._missed.IsAway(id))
        this._missed.Add(normalized, id);
    }
  }

  /// <summary>
  /// Sets aside the copies of a file that missed a write, so only current ones carry its name; the
  /// healer makes the missing ones anew. Where every copy missed something none can be trusted over
  /// the others, and the scrub decides — once no absent member could hold a current one. The caller
  /// holds the path's write lease.
  /// </summary>
  /// <param name="replace">Copy the current version into its place at once, as a resync does, instead of leaving that to the healer.</param>
  /// <returns>False while a stale copy is still in reach under the name.</returns>
  private bool _SettleMissedLocked(string normalized, bool replace = false) {
    if (this._missed.IsEmpty || this._missed.Of(normalized) is not { Count: > 0 } stale)
      return true;

    var current = this._placement.ResolveCopies(normalized).FirstOrDefault(c => !stale.Contains(c.Volume.MemberId));
    var holders = this._members.Select(m => m.Io).Where(m => stale.Contains(m.MemberId)).ToArray();
    if (current == null) {
      if (this._members.Any(m => !m.Io.IsOnline && !stale.Contains(m.Io.MemberId)))
        return false; // the current copy may be on the one that is missing

      foreach (var member in holders.Where(m => m.IsOnline))
        this._missed.Remove(normalized, member.MemberId);

      this._integrity.ScrubFile(normalized, this._Invalidate);
      this._Invalidate(normalized);
      return true;
    }

    var settled = true;
    foreach (var member in holders.Where(m => m.IsOnline)) {
      var gone = true;
      foreach (var shadow in new[] { false, true })
        try {
          if (!member.FileExists(normalized, shadow))
            continue;

          if (!this._integrity.SetAside(member, normalized, shadow))
            gone = false;
          else if (replace)
            try {
              WholeFilePublisher.CopyBetween(current.Volume, normalized, current.Shadow, member, normalized, shadow,
                admit: this._AdmitBulkBetween(current.Volume, member));
            } catch (Exception e) when (e is PoolFsException or IOException) {
              DriveBender.Logger($"[Warning]Could not replace the stale copy of '{normalized}' on '{member.DisplayName}' yet: {e.Message}");

              // Without an atomic rename the copy was written under the real name, and what broke off
              // there is the newest file of all. Gone, the healer finds the file a copy short and makes
              // it; not removable, the member's copy stays known as stale.
              if (member.FileExists(normalized, shadow))
                member.Delete(normalized, shadow);
            }
        } catch (Exception e) when (e is PoolFsException or IOException) {
          gone = false;
        }

      if (gone && !this._missed.IsAway(member.MemberId)) {
        this._missed.Remove(normalized, member.MemberId);
        DriveBender.Logger($" - '{normalized}': the copy on '{member.DisplayName}' missed a write and is set aside for a current one");
      } else
        settled = false;
    }

    this._Invalidate(normalized);
    return settled;
  }

  /// <summary>
  /// The stale copies still in reach under a name after <see cref="_SettleMissedLocked"/> could not set
  /// them aside. <paramref name="copies"/> leaves them out, so whatever moves or removes the name has to
  /// take them along itself, or the old version turns up under it again.
  /// </summary>
  private IReadOnlyList<PhysicalCopy> _StaleCopiesLeft(string normalized, IReadOnlyList<PhysicalCopy> copies) {
    if (this._missed.IsEmpty || this._missed.Of(normalized) is not { Count: > 0 } stale)
      return [];

    return [..
      from member in this._Online
      where stale.Contains(member.MemberId)
      from shadow in new[] { false, true }
      where !copies.Any(c => c.Volume.MemberId == member.MemberId && c.Shadow == shadow) && member.FileExists(normalized, shadow)
      select new PhysicalCopy(member, shadow)
    ];
  }

  private void _OnMemberLost(IVolumeIO member) {
    this._missed.WentAway(member.MemberId);
    this._activity.Publish(ActivityKind.Recovery, "", reason: $"member lost: {member.DisplayName}");
    if (this._memberLossPolicy == MemberLossPolicy.DiscardInaccessible) {
      // drop cached metadata so the next listing reflects only surviving copies…
      this._cache.Metadata.InvalidatePool(this._poolId);
      this._placement.InvalidateAll();

      // …and prune the shadow namespace of paths with no accessible copy left
      foreach (var path in this._shadow.AllPaths())
        if (this._placement.ResolveCopies(path).Count == 0)
          this._shadow.Remove(path);
    }
    // retain-metadata: keep every cache and the shadow namespace so metadata stays complete
  }

  private void _OnMemberReturned(IVolumeIO member) {
    this._activity.Publish(ActivityKind.Recovery, "", reason: $"member returned: {member.DisplayName}");
    this._degradedAckWarned.Clear();
    this._memberFaultedTicks.TryRemove(member.MemberId, out _); // a member that came back is a candidate again

    // 0) heal its stale journal mirror so a compaction it missed can't resurrect old intents (SAFE-OFFLINE)
    this._journal.ReconcileMirrors();

    // 1) namespace changes it missed apply first (deletes/renames — no ghost resurrection, SAFE-OFFLINE)
    var replayed = this._tombstones.ReplayFor(member, [.. this._members.Select(m => m.Io.MemberId)]);
    if (replayed > 0)
      DriveBender.Logger($"Applied {replayed} missed namespace change(s) to returned member '{member.DisplayName}'");

    // 2) a returned member may hold newer/owed data; drop caches so listings see its copies
    this._cache.Metadata.InvalidatePool(this._poolId);
    this._placement.InvalidateAll();
    this._missed.Returned(member.MemberId); // only now: a copy list made while it was away is gone

    // 3) stale content reconciles (the newest write wins) …
    if (this._config.Integrity?.ChecksumDb != false)
      this._integrity.QuickScan(this._Invalidate);

    // … 4) and owed duplication heals in the background (FR-HEAL: full health as fast as possible)
    this.RequestHeal();
  }

  /// <summary>Dashboard counters for this pool (OPS-METRICS).</summary>
  public PoolMetrics GetMetrics()
    => this._activity.Snapshot(this._cache.Pages.GetStatistics(this._poolId), this._writeBuffer.DirtyPaths.Count);

  /// <summary>Time operations on a member have waited because of its limits (FR-UI-BOTTLENECK).</summary>
  public TimeSpan TimeHeldBack(Guid memberId) => this._queues.TimeHeldBack(memberId);

  /// <summary>Full checksum scrub: bit-rot repair and out-of-band reconciliation (FR-SCRUB, SAFE-OOB).</summary>
  public IReadOnlyList<IntegrityIssue> RunScrub() {
    // Block indexes first: where a file has them, they know which shards rotted and can repair each
    // copy from the others or from parity. Left to the copy-against-copy comparison, a copy rotted
    // after its whole-file checksum went stale is indistinguishable from an edit, and its rot could
    // be propagated over the intact copy. A full scrub reads every file anyway.
    var blockRepairs = new List<IntegrityIssue>();
    foreach (var path in this._AllLogicalFiles())
      try {
        if (this.RepairBlocks(path) is var shards and > 0)
          blockRepairs.Add(new(IntegrityIssueKind.BitRotRepaired, path, $"{shards} damaged shard(s) repaired from the file's block index"));
      } catch (Exception e) when (e is PoolFsException or IOException) {
        DriveBender.Logger($"[Warning]Block check of '{path}' during the scrub failed: {e.Message}");
      }

    this.IndexAllFiles(); // a pool that predates block indexes acquires them here, in the background
    var issues = blockRepairs.Concat(this._integrity.ScrubAll(this._Invalidate)).ToList();

    // Rot on every copy is the end of the line for a copy-versus-copy scrub. A file's block parity
    // may still rebuild it; what parity repairs is reported as repaired rather than as lost.
    for (var i = 0; i < issues.Count; ++i)
      if (issues[i].Kind == IntegrityIssueKind.BitRotUnrecoverable && this.RepairBlocks(issues[i].Path) is var repaired and > 0)
        issues[i] = new(IntegrityIssueKind.BitRotRepaired, issues[i].Path,
          $"Damaged on every copy; {repaired} shard(s) rebuilt from the file's parity");
    foreach (var issue in issues)
      this._activity.Publish(ActivityKind.Scrub, issue.Path, reason: $"{issue.Kind}: {issue.Message}");

    this._NoticeIssues(issues);
    return issues;
  }

  private void _NoticeIssues(IReadOnlyList<IntegrityIssue> issues) {
    var repaired = issues.Where(i => i.Kind is IntegrityIssueKind.BitRotRepaired or IntegrityIssueKind.StaleCopyRepaired).Select(i => i.Path).Distinct(PoolPaths.PathComparer).ToArray();
    this._Notice(Changes.ChangeKind.Repaired, repaired.FirstOrDefault(), repaired.Length);
    this.NoteDamage(issues);
  }

  /// <summary>
  /// Keeps the files which a repairing pass had to give up, after trying their parity. Each is noticed once.
  /// </summary>
  /// <returns>How many could not be repaired.</returns>
  public int NoteDamage(IEnumerable<IntegrityIssue> issues) {
    var (lost, added) = (0, new List<string>());
    foreach (var path in issues.Where(i => i.Kind == IntegrityIssueKind.BitRotUnrecoverable).Select(i => i.Path).Distinct(PoolPaths.PathComparer)) {
      try {
        if (this.RepairBlocks(path) > 0)
          continue;
      } catch (Exception e) when (e is PoolFsException or IOException) {
        // not repaired, then
      }

      ++lost;
      if (this.Damaged.Add(path, this._LookOf(path)))
        added.Add(path);
    }

    this._Notice(Changes.ChangeKind.RepairFailed, added.FirstOrDefault(), added.Count);
    return lost;
  }

  /// <summary>Takes over what an earlier mount knew; <see cref="RecheckDamaged"/> then looks whether it still holds.</summary>
  public void RememberDamaged(IReadOnlyDictionary<string, string> files) {
    foreach (var (path, look) in files)
      this.Damaged.Add(path, look);
  }

  /// <summary>
  /// Drops the damaged files that were deleted, written anew or repaired. Costs a look at their copies; only
  /// a file whose copies have changed is read.
  /// </summary>
  public void RecheckDamaged() {
    foreach (var (path, look) in this.Damaged.Snapshot())
      try {
        if (!this.IsMounted)
          return; // an unmounted engine no longer owns the members

        var now = this._LookOf(path);
        if (now == look)
          continue;

        if (now.Length == 0) {
          if (this._members.All(m => m.Io.IsOnline)) // else it may be on the one that is away
            this.Damaged.Remove(path);
        } else if (this._IsIntact(path) is { } intact) {
          if (intact)
            this.Damaged.Remove(path);
          else
            this.Damaged.Add(path, this._LookOf(path));
        }
      } catch (Exception e) when (e is PoolFsException or IOException) {
        // cannot be read now; the next look decides
      }
  }

  /// <summary>Member, size and time of each copy in reach; empty when there is none.</summary>
  private string _LookOf(string normalized) => string.Join(';',
    from member in this._Online
    from shadow in new[] { false, true }
    let meta = member.Stat(normalized, shadow)
    where meta is { IsDirectory: false }
    select string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{member.MemberId:N}{(shadow ? "s" : "p")}{meta.Value.Length}@{meta.Value.LastWriteTimeUtc.Ticks}"));

  /// <summary>Whether a file reads as what was written; null while it is in use.</summary>
  private bool? _IsIntact(string normalized) {
    if (this._HoldForScrub(normalized) is not { } hold)
      return null;

    using (hold) {
      if (this._integrity.ScrubFile(normalized, this._Invalidate).Any(i => i.Kind == IntegrityIssueKind.BitRotUnrecoverable))
        return false;

      // a file without an index has only its checksums, and those agree
      var indexed = this._placement.ResolveCopies(normalized).Select(c => this._DamagedShards(c, normalized)).Where(d => d != null).ToArray();
      return indexed.Length == 0 || indexed.Any(d => d!.Count == 0);
    }
  }

  /// <summary>Builds the background workers for this pool (CMP-BG): owed-copy sync (with the deferred window) and the landing-zone drainer.</summary>
  public BackgroundScheduler CreateScheduler() {
    var write = this._config.Write;
    var deferWindow = (write?.Policy ?? WritePolicy.WriteBack) == WritePolicy.Deferred
      ? DurationSpec.Parse(write?.DeferWindow ?? "5s")
      : TimeSpan.Zero;
    var maxDefer = TimeSpan.FromSeconds(write?.MaxDeferSeconds ?? 30);
    var jobs = new List<IBackgroundJob> {
      new OwedSyncJob(this, deferWindow, maxDefer), new DeferredPublishJob(this), new DrainJob(this), new MemberWatchJob(this), new HealJob(this),
      new TrimIdleResourcesJob([.. this._members.Select(m => m.Io)]),
    };

    // the configured scrub cadence had no job behind it — the setting existed and nothing ran it
    if (this._config.Integrity?.ChecksumDb != false) {
      var quick = ScrubCadence(this._config.Integrity?.ScrubberSchedule, TimeSpan.FromHours(24));
      var deep = ScrubCadence(this._config.Integrity?.DeepScrubSchedule, TimeSpan.Zero);
      if (quick > TimeSpan.Zero || deep > TimeSpan.Zero)
        jobs.Add(new ScrubJob(this, quick, deep, this._clock));
    }
    if (this._config.Trash?.Enabled == true)
      jobs.Add(new TrashMaintenanceJob(this));

    // always present and idle unless snapshots.schedule is set: it reads the setting on every pump,
    // so a schedule turned on by a live reload runs without a remount
    jobs.Add(new SnapshotScheduleJob(this));

    return new(jobs);
  }

  /// <summary>
  /// Turns a scrub schedule into an interval. Accepts a plain duration ("36h"), the
  /// <c>idle-</c> cadences the default configuration uses, and "off"/null for disabled.
  /// </summary>
  public static TimeSpan ScrubCadence(string? schedule, TimeSpan fallback) {
    if (schedule == null)
      return fallback;

    var text = schedule.Trim().ToLowerInvariant();
    if (text.Length == 0 || text == "off" || text == "never" || text == "manual")
      return TimeSpan.Zero;

    // "idle-weekly" and friends: the cadence is the period; "idle" is a hint about WHEN within it,
    // which the cooperative pump already honours by yielding to foreground work
    var period = text.StartsWith("idle-", StringComparison.Ordinal) ? text[5..] : text;
    return period switch {
      "hourly" => TimeSpan.FromHours(1),
      "daily" => TimeSpan.FromDays(1),
      "weekly" => TimeSpan.FromDays(7),
      "monthly" => TimeSpan.FromDays(30),
      _ => _TryDuration(period, fallback),
    };
  }

  private static TimeSpan _TryDuration(string text, TimeSpan fallback) {
    try {
      return DurationSpec.Parse(text);
    } catch (Exception) {
      DriveBender.Logger($"[Warning]Unrecognised scrub schedule '{text}' — using {fallback}");
      return fallback;
    }
  }

  /// <summary>The cheap integrity pass: only files whose metadata deviates, or whose checksum a write marked stale.</summary>
  public IReadOnlyList<IntegrityIssue> RunQuickScrub() {
    var issues = this._integrity.QuickScan(this._Invalidate);
    this._NoticeIssues(issues);
    return issues;
  }

  /// <summary>Applies the configured trash retention and size cap, purging oldest first (§6.14).</summary>
  public int PurgeTrash() {
    var trashConfig = this._config.Trash;
    var retention = DurationSpec.Parse(trashConfig?.Retention ?? "7d");
    var maxSizeSpec = SizeSpec.Parse(trashConfig?.MaxSize ?? "5%");
    var maxSize = maxSizeSpec.ResolveBytes(this.StatFs().BytesTotal);
    var purged = this._trash.Purge(retention, maxSize);
    this._Notice(Changes.ChangeKind.BinEmptied, null, purged);
    return purged;
  }

  /// <summary>Restores a trashed item to its original path and re-establishes its duplication level (FR-TRASH).</summary>
  public void RestoreFromTrash(string originalPath) {
    this._RequireWritable();
    var normalized = PoolPaths.Normalize(originalPath);
    this._SettleClosed(normalized);
    _RefuseWriteToSnapshotTree(normalized);

    // The version to bring back is chosen BEFORE anything else moves: when the name is taken, the file
    // holding it goes to the bin first, and would otherwise be the newest entry, restored straight back.
    string? version = null;
    for (var swapped = false; ; swapped = true) {
      using (this._EnterNamespaceShared()) // before any lease: a folder rename must not move the path mid-operation
      using (this._handles.AcquireWrite(normalized)) {
        version ??= this._trash.NewestVersionOf(normalized)
                    ?? throw new PoolFsException(PoolFsError.NotFound, $"No trash entry for '{originalPath}'");

        // Only onto a free name, under its lease. Renaming the binned file over whatever held the name
        // replaced a newer file outright, or left two primaries on two disks. A name being written is
        // refused; one held by a closed file is a SWAP, the file there going to the bin in its place —
        // refusing that made every version the bin keeps of a replaced file unrestorable, since its
        // name is always taken. Only where that file would really reach the bin, never by deleting it.
        var taken = this._staging.ContainsKey(normalized) || this._placement.ResolveCopies(normalized).Count > 0;
        if (!taken) {
          // The bin keeps a file on the disk it was deleted from. A disk that has since become idle (it
          // is being retired) or read-only takes no new files, and a restored file is new to it: the
          // entry is moved to where a new file of its size would be placed, and restored there.
          _ = this._trash.Restore(normalized, this._TakesNewFiles, this._placement.ChoosePrimaryTarget, version)
              ?? throw new PoolFsException(PoolFsError.NotFound, $"No trash entry for '{originalPath}'");

          this._Invalidate(normalized);
          this._EnsureShadows(normalized, this._placement.ResolveCopies(normalized));
          this._Invalidate(normalized);
          DriveBender.Logger($" - Restored '{normalized}' from trash");
          return;
        }

        if (swapped || this._staging.ContainsKey(normalized) || this._handles.IsOpen(normalized) || !this._BinFor(normalized).Keeps)
          throw new PoolFsException(PoolFsError.Exists,
            $"'{normalized}' is in use, or exists again and the recycle bin is off here — rename or delete that file first, then restore");

        // Being on is not the same as taking THIS file: one over trash.maxFileSize, or on a disk short of
        // trash.minFreeSpace, is deleted for good by the unlink below. The swap would then have
        // destroyed the live file to bring back an older one.
        if (this._BinRefuses(normalized, this._placement.ResolveCopies(normalized), replaced: false) is { } why)
          throw new PoolFsException(PoolFsError.Exists,
            $"'{normalized}' exists again and the recycle bin would not keep it ({why}) — rename or delete that file first, then restore");
      }

      this.Unlink(normalized); // into the bin: the restore is a swap
    }
  }

  public bool IsMounted => this._mountOptions != null;
  public bool IsReadOnly => this._mountOptions?.ReadOnly ?? false;

  private IEnumerable<IVolumeIO> _Online => this._members.Where(m => m.Io.IsOnline).Select(m => m.Io);

  public void Mount(MountOptions options) {
    if (this._mountOptions != null)
      throw new PoolFsException(PoolFsError.Exists, "Pool is already mounted");

    if (!this._Online.Any())
      throw new PoolFsException(PoolFsError.Offline, "No pool member is online — refusing to mount");

    // heal any stale journal mirror (a member that missed a compaction) BEFORE reading it for
    // recovery, so a long-completed intent can never be replayed as interrupted (SAFE-OFFLINE)
    this._journal.ReconcileMirrors();

    // recovery before serving: roll forward, reconcile, clean temps (FR-RECOVER)
    var report = new PoolRecovery([.. this._Online], this._journal, this.AdmitBulk, this._snapshots).Run();
    if (report.AnythingDone) {
      DriveBender.Logger($"Recovery: {report.RolledForward} rolled forward, {report.Reconciled} reconciled, {report.TempsRemoved} staging files removed");
      this._activity.Publish(ActivityKind.Recovery, "", report.RolledForward + report.Reconciled, reason: "journal replay on mount");
    }

    // members that were offline while the pool last changed replay what they missed (SAFE-OFFLINE)
    var tombstonesReplayed = this._tombstones.Replay([.. this._Online], [.. this._members.Select(m => m.Io.MemberId)]);
    if (tombstonesReplayed > 0)
      DriveBender.Logger($"Applied {tombstonesReplayed} missed namespace change(s) from the tombstone log");

    // externally-modified members are caught before serving stale data (FR-OOB-MOUNT)
    if (this._config.Integrity?.ChecksumDb != false) {
      var oob = this._integrity.QuickScan(this._Invalidate);
      foreach (var issue in oob)
        DriveBender.Logger($"[Integrity]{issue.Kind}: {issue.Path} — {issue.Message}");
    }

    this._mountOptions = options;
    this._StartClosedPublisher();
    this._StartIndexer();

    // Which paths the snapshots still point at the LIVE file for. Held in memory because it is
    // consulted before every write, and therefore rebuilt from the members here — without this a
    // remount comes up with an empty set and the snapshots quietly stop protecting anything, which
    // is the worst way for this feature to fail: nothing errors, nothing warns, and the versions
    // simply are not kept.
    this._RebuildPinned();

    // any under-duplication (writes taken while a member was away, deferred shadow placement)
    // converges in the background without waiting for an explicit repair (FR-HEAL)
    this.RequestHeal();
  }

  public void Unmount() {
    if (this._mountOptions == null)
      return;

    // clean unmount: staged files publish and every owed copy applies before the mount releases (FR-CLEAN-UNMOUNT)
    this._StopClosedPublisher();
    this._StopIndexer();

    // A repair writes into the members on its own thread. One still running after the unmount could
    // land on top of whatever the next mount writes there, so the unmount waits for them — bounded,
    // like the rest of the shutdown; a repair that has not started by then finds the pool unmounted
    // and leaves the damage to the next read or scrub.
    var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
    while (Volatile.Read(ref this._repairsInFlight) > 0 && DateTime.UtcNow < deadline)
      Thread.Sleep(10);
    if (this._PublishInParallel(this._staging.Keys.ToArray(), skipOpen: false) is { Count: > 0 } unpublished)
      throw new PoolFsException(PoolFsError.IoError,
        $"{unpublished.Count} file(s) could not be published before unmounting and stay under their temp names: {string.Join(", ", unpublished.Take(5))}");
    foreach (var path in this._writeBuffer.DirtyPaths)
      this.FlushPath(path);

    // every session's writes are on every copy; nothing is left for recovery to reconcile
    foreach (var dataPath in this._writeSessions.Keys.ToArray())
      this._CloseWriteSession(dataPath);

    this._integrity.SaveAll();
    this._mountOptions = null;
  }

  public void Dispose() => this.Unmount();

  private void _RequireMounted() {
    if (this._mountOptions == null)
      throw new PoolFsException(PoolFsError.InvalidArgument, "Pool is not mounted");
  }

  private void _RequireWritable() {
    this._RequireMounted();
    if (this.IsReadOnly)
      throw new PoolFsException(PoolFsError.AccessDenied, "Pool is mounted read-only");
  }

  #region metadata

  #region the snapshot tree inside the namespace

  /// <summary>
  /// The folder a snapshot can be browsed through, from any file manager: <c>.snapshots/&lt;name&gt;/…</c>.
  ///
  /// Deliberately NOT returned by a directory listing, which is the same choice ZFS makes for
  /// <c>.zfs</c> and for the same reason: a backup or sync tool walking the pool would recurse into
  /// it and copy every version of every file it has ever held. It is navigable if you ask for it by
  /// name, and invisible if you do not — which is exactly the behaviour that makes it safe to leave
  /// switched on.
  /// </summary>
  public const string SnapshotTreeName = ".snapshots";

  private static bool _IsSnapshotTree(string normalized)
    => normalized.Equals(SnapshotTreeName, PoolPaths.PathComparison)
       || normalized.StartsWith(SnapshotTreeName + "/", PoolPaths.PathComparison);

  /// <summary>Splits <c>.snapshots/&lt;name&gt;/rest/of/path</c> into its parts.</summary>
  private (string? name, string rest) _SplitSnapshotPath(string normalized) {
    var tail = normalized.Length == SnapshotTreeName.Length ? "" : normalized[(SnapshotTreeName.Length + 1)..];
    if (tail.Length == 0)
      return (null, "");

    var slash = tail.IndexOf('/');
    return slash < 0 ? (tail, "") : (tail[..slash], tail[(slash + 1)..]);
  }

  private SnapshotEntry? _SnapshotNamed(string name)
    => this._snapshots.List().FirstOrDefault(s => s.Name.Equals(name, StringComparison.OrdinalIgnoreCase));

  /// <summary>Everything under one snapshot, as a path set — so the tree can be walked a level at a time.</summary>
  private IReadOnlyList<DirEntry> _ListSnapshotFolder(SnapshotEntry snapshot, string folder) {
    var prefix = folder.Length == 0 ? "" : folder + "/";
    var entries = new Dictionary<string, DirEntry>(PoolPaths.PathComparer);

    foreach (var (path, _, length) in this.BrowseSnapshot(snapshot.Id)) {
      if (prefix.Length > 0 && !path.StartsWith(prefix, PoolPaths.PathComparison))
        continue;

      var tail = path[prefix.Length..];
      var slash = tail.IndexOf('/');
      if (slash < 0)
        entries[tail] = new(tail, NodeKind.File, length, snapshot.CreatedUtc, snapshot.CreatedUtc);
      else
        // a folder is implied by the paths under it; snapshots record files, not directories
        entries.TryAdd(tail[..slash], new(tail[..slash], NodeKind.Directory, 0, snapshot.CreatedUtc, snapshot.CreatedUtc));
    }

    return [.. entries.Values.OrderBy(e => e.Name, PoolPaths.PathComparer)];
  }

  private IReadOnlyList<DirEntry> _ReadSnapshotTree(string normalized) {
    var (name, rest) = this._SplitSnapshotPath(normalized);
    if (name == null)
      return [.. this._snapshots.List().Select(s => new DirEntry(s.Name, NodeKind.Directory, 0, s.CreatedUtc, s.CreatedUtc))];

    var snapshot = this._SnapshotNamed(name)
                   ?? throw new PoolFsException(PoolFsError.NotFound, $"No snapshot named '{name}'");

    return this._ListSnapshotFolder(snapshot, rest);
  }

  private FileMeta _StatSnapshotTree(string normalized) {
    var (name, rest) = this._SplitSnapshotPath(normalized);
    if (name == null)
      // a real timestamp, not DateTime.MinValue: that converts to a negative time_t, which several
      // file managers render as 1601 and at least one refuses to enter at all
      return new(0, this._clock(), this._clock(), FileAttributes.Directory | FileAttributes.Hidden | FileAttributes.ReadOnly);

    var snapshot = this._SnapshotNamed(name)
                   ?? throw new PoolFsException(PoolFsError.NotFound, $"No snapshot named '{name}'");

    if (rest.Length == 0)
      return new(0, snapshot.CreatedUtc, snapshot.CreatedUtc, FileAttributes.Directory | FileAttributes.ReadOnly);

    foreach (var (path, _, length) in this.BrowseSnapshot(snapshot.Id)) {
      if (PoolPaths.PathComparer.Equals(path, rest))
        return new(length, snapshot.CreatedUtc, snapshot.CreatedUtc, FileAttributes.ReadOnly);

      if (path.StartsWith(rest + "/", PoolPaths.PathComparison))
        return new(0, snapshot.CreatedUtc, snapshot.CreatedUtc, FileAttributes.Directory | FileAttributes.ReadOnly);
    }

    throw new PoolFsException(PoolFsError.NotFound, $"Snapshot '{name}' does not contain '{rest}'");
  }

  /// <summary>
  /// A snapshot is history: everything under the tree is read-only, and saying so with EACCES is
  /// the only honest answer. Silently accepting a write into a snapshot would be the worst of both
  /// — the caller believes it edited the past, and nothing did.
  /// </summary>
  private static void _RefuseWriteToSnapshotHandle(NodeHandle handle) {
    if (handle.Value < 0)
      throw new PoolFsException(PoolFsError.AccessDenied,
        "This handle is onto a snapshot's copy of a file, which is a record of what the pool held and cannot be changed.");
  }

  /// <summary>
  /// Names the pool keeps for itself on its members — staging temps, the shadow-copy folders, the
  /// utility folder, pool info files — cannot be created through the mount.
  ///
  /// They are hidden from listings, but nothing stopped an application from creating one, and the
  /// pool treats them as its own: a file called <c>notes.TEMP.$DRIVEBENDER</c> could be written, read
  /// back and fsynced, and the next mount's recovery then deleted it as an abandoned write.
  /// </summary>
  private static void _RefuseReservedName(string normalized) {
    foreach (var segment in normalized.Split('/'))
      if (segment.Length > 0 && PoolPaths.IsHiddenName(segment))
        throw new PoolFsException(PoolFsError.InvalidArgument,
          $"'{normalized}' uses a name the pool reserves for its own files ('{segment}') and cannot be created");
  }

  private static void _RefuseWriteToSnapshotTree(string normalized) {
    if (_IsSnapshotTree(normalized))
      throw new PoolFsException(PoolFsError.AccessDenied,
        $"'{normalized}' is inside the snapshot view, which is a record of what the pool held and cannot be changed. "
        + "Restore the file to its original path instead.");
  }

  /// <summary>
  /// A handle onto a file as a snapshot saw it.
  ///
  /// Kept OUTSIDE the ordinary handle table on purpose. That table is keyed on live pool paths and
  /// carries leases, write buffers, read-ahead state and staging — every one of which is about a
  /// file the pool can still change. A snapshot handle points at a version that nothing may touch,
  /// so it needs none of that, and letting it into the table would mean every one of those
  /// mechanisms has to know about a path that does not really exist.
  ///
  /// Negative handle values, so a snapshot handle can never be confused with a real one.
  /// </summary>
  private readonly System.Collections.Concurrent.ConcurrentDictionary<long, (IVolumeIO Member, string Path, bool Shadow)> _snapshotHandles = new();

  private long _nextSnapshotHandle;

  private NodeHandle _OpenSnapshotTreeFile(string normalized) {
    var (name, rest) = this._SplitSnapshotPath(normalized);
    if (name == null || rest.Length == 0)
      throw new PoolFsException(PoolFsError.IsADirectory, $"'{normalized}' is a folder in the snapshot view");

    var snapshot = this._SnapshotNamed(name)
                   ?? throw new PoolFsException(PoolFsError.NotFound, $"No snapshot named '{name}'");

    // A folder resolves to no version and no live file for the same reason a lost file does —
    // snapshots record paths, and a folder is only ever implied by the paths beneath it. Saying
    // "nothing remains" about a directory would report data loss where there is none, so ask
    // whether anything in the snapshot lives under this name before letting the resolver speak.
    if (this._snapshots.PathsIn(snapshot.Id).Any(p => p.StartsWith(rest + "/", PoolPaths.PathComparison)))
      throw new PoolFsException(PoolFsError.IsADirectory, $"'{normalized}' is a folder in the snapshot view");

    var source = this._ResolveSnapshotSource(snapshot, rest);

    var handle = new NodeHandle(-Interlocked.Increment(ref this._nextSnapshotHandle));
    this._snapshotHandles[handle.Value] = source;
    return handle;
  }

  private int _ReadSnapshotHandle(NodeHandle handle, Span<byte> buffer, long offset) {
    if (!this._snapshotHandles.TryGetValue(handle.Value, out var source))
      throw new PoolFsException(PoolFsError.StaleHandle, "This snapshot handle has been closed");

    using var stream = source.Member.OpenRead(source.Path, source.Shadow);
    if (offset > 0)
      stream.Seek(offset, SeekOrigin.Begin);

    var rented = new byte[buffer.Length];
    var read = 0;
    while (read < rented.Length) {
      var got = stream.Read(rented, read, rented.Length - read);
      if (got <= 0)
        break;

      read += got;
    }

    rented.AsSpan(0, read).CopyTo(buffer);
    return read;
  }

  #endregion

  public FileMeta GetAttributes(string path) {
    this._RequireMounted();
    var normalized = PoolPaths.Normalize(path);
    if (_IsSnapshotTree(normalized))
      return this._StatSnapshotTree(normalized);

    // A file's logical length comes from TWO reads — the durable stat of a physical copy plus
    // the write buffer's overlay of the bytes still owed to the others — and they must be
    // atomic against a flush. FlushPath moves bytes from the overlay onto the copies while
    // holding this path's write lease; a caller that took the pre-flush stat (the lagging copy,
    // still short) and then the post-flush overlay (now empty) reports a length SHORTER than an
    // acknowledged write, and caches it for the whole metadata TTL (SAFE-COHERE, SAFE-NOLOSS).
    // A shared lease costs a lock pair and keeps concurrent readers concurrent.
    using var lease = this._handles.AcquireRead(normalized);
    return this._GetAttributesLocked(normalized, path);
  }

  /// <summary>The stat itself; the caller holds at least a shared lease on the path.</summary>
  private FileMeta _GetAttributesLocked(string normalized, string path) {
    var key = new MetadataKey(this._poolId, normalized, MetadataKind.Stat);
    if (this._cache.Metadata.TryGet<FileMeta>(key, out var cached))
      return this._OverlayMeta(normalized, cached);

    var meta = this._StatUncached(normalized);
    if (meta == null) {
      // retain-metadata: a path whose only copy vanished is still visible from the shadow namespace (§10 SAFE-DEGRADE)
      if (this._memberLossPolicy == MemberLossPolicy.RetainMetadata && this._shadow.Get(normalized) is { } remembered)
        return new(remembered.Length, DateTime.MinValue, remembered.LastWriteTimeUtc, remembered.Kind == NodeKind.Directory ? FileAttributes.Directory : FileAttributes.Normal);

      throw new PoolFsException(PoolFsError.NotFound, $"Path not found: {path}");
    }

    this._cache.Metadata.Put(key, meta.Value);
    this._shadow.Record(normalized, new(meta.Value.IsDirectory ? NodeKind.Directory : NodeKind.File, meta.Value.Length, meta.Value.LastWriteTimeUtc));
    return this._OverlayMeta(normalized, meta.Value);
  }

  private FileMeta _OverlayMeta(string normalized, FileMeta meta) {
    if (meta.IsDirectory || !this._writeBuffer.IsDirty(normalized))
      return meta;

    return meta with { Length = this._writeBuffer.OverlayLength(normalized, meta.Length) };
  }

  private FileMeta? _StatUncached(string normalized) {
    if (normalized.Length == 0)
      return new(0, DateTime.MinValue, DateTime.MinValue, FileAttributes.Directory);

    // logical size = one copy's size, never the sum of copies (FR-STAT). Statted with failover:
    // trusting copies[0] alone meant a single dying storage failed the whole stat even though
    // every other copy was readable.
    var dataName = this._DataName(normalized);
    var copies = this._placement.ResolveCopies(dataName);
    if (copies.Count > 0)
      return this._stripes.TryGetValue(normalized, out var stripe) && _StatAnyCopy(copies, dataName) is { } temp
        ? temp with { Length = stripe.Length } // the blocks are spread over the group; no temp alone has the length
        : _StatAnyCopy(copies, dataName);

    foreach (var member in this._Online)
      if (member.FolderExists(normalized, false))
        return new(0, DateTime.MinValue, DateTime.MinValue, FileAttributes.Directory);

    return null;
  }

  public void SetAttributes(string path, FileMetaPatch patch) {
    this._RequireWritable();
    this._SettleClosed(PoolPaths.Normalize(path));
    using var namespaceHold = this._EnterNamespaceShared(); // before any lease: a folder rename must not move the path mid-operation
    var normalized = PoolPaths.Normalize(path);
    _RefuseWriteToSnapshotTree(normalized);
    using var lease = this._handles.AcquireWrite(normalized); // copies must not move under the stamp
    var dataName = this._DataName(normalized);
    var copies = this._placement.ResolveCopies(dataName);
    if (copies.Count == 0) {
      // Not a file, so perhaps a folder. Looking only among file copies answered NotFound for every
      // folder, and copy engines stamp each folder they create with the source's times — Explorer,
      // robocopy, cp -a and rsync -a all do — so a tree copy failed on its first folder with
      // "directory does not exist", about a folder it had just made. Retrying got a little further
      // each time, one folder at a time.
      if (this._StampFolder(normalized, patch))
        return;

      throw new PoolFsException(PoolFsError.NotFound, $"Path not found: {path}");
    }

    // A snapshot proves an untouched live file is still its content by the file's modification time,
    // so new times on a pinned file would turn the snapshot's read of it into "that copy is not
    // available" — for a `touch` that changed no byte. The content is kept first, as for a write.
    if (patch.CreationTimeUtc != null || patch.LastWriteTimeUtc != null || patch.Permissions != null) {
      this._PreserveIfPinned(normalized, wholeFileReplaced: false);
      copies = this._placement.ResolveCopies(dataName);
    }

    // a file still being written through a stripe session gets filled at close, which would move
    // these times again: the session keeps them and puts them back on the finished copies
    if (this._stripes.TryGetValue(normalized, out var striped)) {
      striped.PendingCreationTimeUtc = patch.CreationTimeUtc ?? striped.PendingCreationTimeUtc;
      striped.PendingLastWriteTimeUtc = patch.LastWriteTimeUtc ?? striped.PendingLastWriteTimeUtc;
      striped.PendingPermissions = patch.Permissions ?? striped.PendingPermissions;
    }

    foreach (var copy in copies) {
      if (!_IsStagedName(dataName))
        WholeFilePublisher.SeparateIfLinked(copy.Volume, dataName, copy.Shadow); // linked names share times and mode as well
      copy.Volume.SetTimestamps(dataName, copy.Shadow, patch.CreationTimeUtc, patch.LastWriteTimeUtc);

      // EVERY copy, not just the primary: a file that is private on one member and readable on
      // another is private only until a read happens to be served by the other one
      if (patch.Permissions is { } mode && (copy.Volume.Caps & BackendCaps.Permissions) != 0)
        copy.Volume.SetPermissions(dataName, copy.Shadow, mode);
    }

    this._cache.Metadata.InvalidatePath(this._poolId, normalized);
    this._writeWatch.Changed(normalized); // new times are a change too: a hard link is only made between files whose times match
  }

  /// <summary>
  /// Stamps a folder on every member that holds it, and says whether any did.
  ///
  /// Every member, not the first: a folder exists wherever something beneath it was placed, and a
  /// listing reports whichever member it enumerates first, so stamping one copy leaves the folder's
  /// times depending on which disk answered.
  /// </summary>
  private bool _StampFolder(string normalized, FileMetaPatch patch) {
    if (normalized.Length == 0)
      return true; // the pool root always exists; its own times belong to the member roots

    var any = false;
    foreach (var member in this._Online) {
      if (!member.FolderExists(normalized, false))
        continue;

      any = true;
      member.SetFolderTimestamps(normalized, patch.CreationTimeUtc, patch.LastWriteTimeUtc);
      if (patch.Permissions is { } mode && (member.Caps & BackendCaps.Permissions) != 0)
        member.SetPermissions(normalized, false, mode);
    }

    if (any)
      this._cache.Metadata.InvalidatePath(this._poolId, normalized);

    return any;
  }

  public IReadOnlyList<DirEntry> ReadDirectory(string path) {
    this._RequireMounted();
    var normalized = PoolPaths.Normalize(path);
    if (_IsSnapshotTree(normalized))
      return this._ReadSnapshotTree(normalized); // never cached: a snapshot list changes under the caller

    var key = new MetadataKey(this._poolId, normalized, MetadataKind.DirectoryListing);
    if (this._cache.Metadata.TryGet<IReadOnlyList<DirEntry>>(key, out var cached))
      return cached;

    var entries = new Dictionary<string, DirEntry>(PoolPaths.PathComparer);
    var folderSeen = normalized.Length == 0;

    // Captured BEFORE the members are enumerated. A listing takes each entry's length from
    // whichever member enumerates it first — which may be the copy still lagging behind an
    // acknowledged write — and never consulted the write buffer, so a file with owed bytes
    // listed at its stale on-disk size. Every path that is dirty NOW is re-stated under its
    // own lease below; a path clean at this point has no owed bytes to miss, and one that goes
    // dirty later is a write concurrent with the listing, where any snapshot is legal.
    var dirtyAtStart = this._writeBuffer.DirtyPaths;

    foreach (var member in this._Online) {
      if (!member.FolderExists(normalized, false))
        continue;

      folderSeen = true;
      foreach (var entry in member.List(normalized, false)) {
        if (PoolPaths.IsHiddenName(entry.Name) || entries.ContainsKey(entry.Name))
          continue;

        entries.Add(entry.Name, new(
          entry.Name,
          entry.IsDirectory ? NodeKind.Directory : NodeKind.File,
          entry.Length,
          entry.LastWriteTimeUtc,
          entry.LastWriteTimeUtc));
      }
    }

    // shadow-only files: a primary may be lost while its shadow copy survives
    foreach (var member in this._Online) {
      if (!member.FolderExists(normalized, true))
        continue;

      folderSeen = true;
      foreach (var entry in member.List(normalized, true)) {
        if (entry.IsDirectory || PoolPaths.IsHiddenName(entry.Name) || entries.ContainsKey(entry.Name))
          continue;

        entries.Add(entry.Name, new(entry.Name, NodeKind.File, entry.Length, entry.LastWriteTimeUtc, entry.LastWriteTimeUtc));
      }
    }

    // files still being written are physically hidden temps — the listing shows them logically
    // with their live size (FR-STAGED-WRITE)
    var stagingPrefix = normalized.Length == 0 ? "" : normalized + "/";
    foreach (var stagedPath in this._staging.Keys) {
      if (!stagedPath.StartsWith(stagingPrefix, PoolPaths.PathComparison)
          || stagedPath.Length <= stagingPrefix.Length
          || stagedPath.IndexOf('/', stagingPrefix.Length) >= 0)
        continue;

      var name = stagedPath[stagingPrefix.Length..];
      if (entries.ContainsKey(name))
        continue;

      var meta = this._StatUncached(stagedPath);
      var length = this._writeBuffer.OverlayLength(stagedPath, meta?.Length ?? 0);
      var written = meta?.LastWriteTimeUtc ?? this._clock();
      entries[name] = new(name, NodeKind.File, length, written, written);
      folderSeen = true;
    }

    // retain-metadata: complete the listing with remembered entries whose members have dropped out (§10 SAFE-DEGRADE)
    if (this._memberLossPolicy == MemberLossPolicy.RetainMetadata && (folderSeen || this._shadow.Get(normalized)?.Kind == NodeKind.Directory))
      foreach (var remembered in this._shadow.Children(normalized))
        if (!PoolPaths.IsHiddenName(remembered.Name) && !entries.ContainsKey(remembered.Name)) {
          entries[remembered.Name] = remembered;
          folderSeen = true;
        }

    if (!folderSeen)
      throw new PoolFsException(PoolFsError.NotFound, $"Folder not found: {path}");

    // owed bytes made visible: each still-dirty child is re-stated with its lease held, so the
    // durable length and the overlay are read atomically against a flush (SAFE-COHERE)
    var childPrefix = normalized.Length == 0 ? "" : normalized + "/";
    foreach (var dirty in dirtyAtStart) {
      if (!dirty.StartsWith(childPrefix, PoolPaths.PathComparison))
        continue;

      var name = dirty[childPrefix.Length..];
      if (name.Length == 0 || name.IndexOf('/') >= 0 || !entries.TryGetValue(name, out var listed) || listed.Kind != NodeKind.File)
        continue;

      using var lease = this._handles.AcquireRead(dirty);
      var durable = this._StatUncached(dirty);
      if (durable is not { } meta)
        continue;

      entries[name] = listed with { Length = this._writeBuffer.OverlayLength(dirty, meta.Length) };
    }

    IReadOnlyList<DirEntry> result = [.. entries.Values.OrderBy(e => e.Name, PoolPaths.PathComparer)];
    this._cache.Metadata.Put(key, result);

    // remember the live namespace so it survives a later member loss
    this._shadow.Record(normalized, new(NodeKind.Directory, 0, DateTime.MinValue));
    foreach (var entry in result)
      this._shadow.Record(normalized.Length == 0 ? entry.Name : $"{normalized}/{entry.Name}", new(entry.Kind, entry.Length, entry.LastWriteTimeUtc));

    return result;
  }

  #endregion

  #region namespace

  private bool _ParentExists(string normalized) {
    var parent = PoolPaths.GetParent(normalized);
    return parent.Length == 0 || this._Online.Any(m => m.FolderExists(parent, false));
  }

  public NodeHandle Create(string path, NodeKind kind, CreateFlags flags) {
    this._RequireWritable();
    this._SettleClosed(PoolPaths.Normalize(path));
    using var namespaceHold = this._EnterNamespaceShared(); // before any lease: a folder rename must not move the path mid-operation
    var normalized = PoolPaths.Normalize(path);
    _RefuseWriteToSnapshotTree(normalized);
    _RefuseReservedName(normalized);
    if (kind == NodeKind.Directory) {
      this.MakeDir(normalized);
      return NodeHandle.Invalid;
    }

    if (!this._ParentExists(normalized))
      throw new PoolFsException(PoolFsError.NotFound, $"Parent folder not found: {path}");

    // exclusive so two concurrent creates of one path cannot both take the "new file" branch
    // and race the staged-temp lifecycle; disposal is idempotent, so the early return below
    // may release it before calling back into a lock-taking public method
    using var lease = this._handles.AcquireWrite(normalized);

    // A closed file whose publish is still pending (the performance policy defers it) IS the file at
    // this name. It is published first, so this create meets it as the existing file it is — rather
    // than staging a second temp under the same name, after which the older publish would land last.
    if (this._staging.ContainsKey(normalized) && !this._handles.IsOpen(normalized))
      this._PublishStagedLocked(normalized);

    // A name another handle is still writing for the first time HAS a file at it — only its staged
    // temp so far, which ResolveCopies does not see. Treated as absent, a second create staged a
    // second temp under the same name and replaced the first one's stripe session: two primaries
    // published side by side, and O_EXCL answered success over a file that existed. It is the
    // existing file: joined, and truncated if asked, exactly like a published one.
    if (this._staging.ContainsKey(normalized)) {
      if ((flags & CreateFlags.Exclusive) != 0)
        throw new PoolFsException(PoolFsError.Exists, $"File already exists: {path}");

      var joined = this._handles.Open(normalized, AccessMode.ReadWrite).Handle;
      lease.Dispose(); // SetLength re-takes this very lock through the handle (NoRecursion)
      if ((flags & CreateFlags.Truncate) != 0)
        this.SetLength(joined, 0);

      return joined;
    }

    var existing = this._placement.ResolveCopies(normalized);
    if (existing.Count > 0) {
      if ((flags & CreateFlags.Exclusive) != 0)
        throw new PoolFsException(PoolFsError.Exists, $"File already exists: {path}");

      // The cheap path, and the one that matters. Creating over an existing file with Truncate is
      // what File.WriteAllBytes does, what every save-to-a-temp-and-rename editor does, and what a
      // backup tool does: the caller is replacing the whole file, so the old one is RENAMED into
      // the snapshot store and nothing is read or written.
      //
      // Which leaves no file at this path — so the create must then take the NEW-file branch below
      // rather than open something that is no longer there. That is the right shape anyway: the
      // replacement is staged to a temp and published by a rename, exactly as any new file is, and
      // the pair of renames is the whole design. Opening for writing WITHOUT that promise cannot do
      // this, and falls to the conservative copy in Open.
      if ((flags & CreateFlags.Truncate) != 0 && this._pinned.ContainsKey(normalized)) {
        this._PreserveIfPinned(normalized, wholeFileReplaced: true);
        existing = this._placement.ResolveCopies(normalized);

        // The store keeps ONE copy of the content, so with duplication the others are still here,
        // holding the very bytes just preserved. Left in place, they took the create down the
        // existing-file branch: a truncate of whichever copies remained, one short of the
        // duplication level, and the first write was then refused for want of a second copy — a
        // plain save over a snapshotted file failed. They go, as the replace was going to drop them,
        // and the replacement is a new file placed at full duplication like any other.
        if (existing.Count > 0 && !this._pinned.ContainsKey(normalized)) {
          this._RecordTombstoneForOffline(JournalOp.Delete, normalized);
          foreach (var copy in existing)
            copy.Volume.Delete(normalized, copy.Shadow);

          this._Invalidate(normalized);
          existing = this._placement.ResolveCopies(normalized);
        }
      }
    }

    if (existing.Count > 0) {
      var handleForExisting = this._handles.Open(normalized, AccessMode.ReadWrite).Handle;
      lease.Dispose(); // SetLength re-takes this very lock through the handle (NoRecursion)
      if ((flags & CreateFlags.Truncate) != 0)
        this.SetLength(handleForExisting, 0);

      return handleForExisting;
    }

    // staged temp-name lifecycle needs an atomic rename on every member to publish; members
    // without it (whole-file remote backends) fall back to writing the final name in place
    var staged = this._Online.All(m => (m.Caps & BackendCaps.AtomicRename) != 0);
    var physical = staged ? _StagedNameOf(normalized) : normalized;
    var parent = PoolPaths.GetParent(normalized);

    // A new file used to commit to the FIRST member placement offered and fail outright if that
    // member would not take it. Which is fine when a member is either working or gone — and wrong
    // for the way storage most often breaks in the field: a filesystem that hits a write error
    // remounts itself READ-ONLY. Such a member is reachable, reads perfectly, and refuses every
    // write, so placement kept choosing it and roughly half of all new files failed with a bare
    // "access denied" while a perfectly writable member sat beside it. The write path has redirected
    // around a storage that fails mid-write for some time (SAFE-DEGRADE); creation had no such path.
    //
    // Noting the fault is what does the routing: a member that has just failed sinks to the back of
    // the readiness order, which is the same order placement chooses by, so the retry lands
    // somewhere else and so does every create after it until the member recovers.
    var attempts = Math.Max(1, this._members.Count);
    IVolumeIO? target = null;
    PoolFsException? refusal = null;
    long sequence = 0;
    for (var attempt = 0; attempt < attempts; ++attempt) {
      target = this._placement.ChoosePrimaryTarget(0);
      if (target == null)
        break;

      // A STAGED new file is not journaled at all. The intent exists so recovery can reconcile an
      // interrupted mutation, and nothing here can be left torn: the temp is invisible, recovery's
      // orphan sweep removes it on every mount whatever the journal says, and nothing exists yet at
      // the final name for an interrupted publish to disagree with. The publish journals for itself
      // if that stops being true (see _PublishStagedLocked). Measured: this barrier and its
      // completion were a quarter of what a small file cost. An unstaged create (a whole-file
      // remote member writing the final name in place) still journals, because it IS the file.
      sequence = staged ? 0 : this._journal.LogIntent(JournalOp.Create, physical, memberId: target.MemberId);
      try {
        if (parent.Length > 0)
          target.EnsureFolder(parent, false);

        // A staged temp is created, not made durable: nothing about it survives a crash on
        // purpose (recovery sweeps it), and its content is made durable once, at publish.
        using (var stream = target.OpenWrite(physical, false, true))
          if (!staged)
            stream.Flush();

        refusal = null;
        break;
      } catch (PoolFsException e) {
        this._journal.Complete(sequence, JournalOp.Create); // this member is not taking the file after all
        this._NoteMemberFault(target.MemberId);
        this._placement.InvalidateAll(); // the next choice must not come from a cached placement
        refusal = e;
        target = null;
      }
    }

    if (target == null)
      throw refusal ?? new PoolFsException(PoolFsError.NoSpace, "No pool member can take the new file");

    this._integrity.RecordWholeFile(target, physical, false, []);
    this._EnsureShadows(physical, []);
    if (staged) {
      this._completedStripes.TryRemove(normalized, out _); // a new file: nothing of an earlier one's session applies
      this._staging[normalized] = sequence; // the Create intent stays open until the publish rename
    } else
      this._journal.Complete(sequence, JournalOp.Create);

    this._Invalidate(normalized);
    this._Invalidate(physical);
    if (staged)
      this._StartStripe(normalized, target);

    this._shadow.Record(normalized, new(NodeKind.File, 0, this._clock()));
    return this._handles.Open(normalized, AccessMode.ReadWrite).Handle;
  }

  #region stripe sessions

  /// <summary>
  /// Opens a stripe session for a new file (docs/IncomingFiles.md): its FINALS are the staged temps
  /// just created (primary and shadows), its HELPERS every other disk of the same group — the
  /// landing zone's or the storage's, whichever the file was placed in. Idle and read-only disks are
  /// never in a group. A group of one disk has nothing to stripe over, and the RAM-ack opt-in keeps
  /// its own path.
  /// </summary>
  private void _StartStripe(string normalized, IVolumeIO primaryTarget) {
    var effective = ConfigResolver.ResolveForFolder(this._config, PoolPaths.GetParent(normalized));
    if (effective.Write?.Policy == WritePolicy.Performance && (effective.Write?.AcceptVolatileAck ?? false))
      return;

    // A file that lands in the landing zone always gets a session — even a landing zone of one disk,
    // even with striping off — because the session is also what moves it to the storage group when
    // it does not fit or outgrows the zone. Without striping it simply has no helpers.
    var group = this._RoleOf(primaryTarget);
    var striping = effective.Write?.Striping != false;
    if (!striping && group != MemberRole.Landing)
      return;

    var stagedName = _StagedNameOf(normalized);
    var finals = this._placement.ResolveCopies(stagedName)
      .OrderBy(c => c.Shadow) // the primary first: it is filled first when fewer copies are required
      .Select(c => new StripeSession.Member(c.Volume, stagedName, c.Shadow, IsFinal: true))
      .ToList();
    if (finals.Count == 0)
      return;

    var token = Guid.NewGuid().ToString("N")[..8];
    var helperName = $"{normalized}.{token}.STRIPE.{DriveBender.DriveBenderConstants.TEMP_EXTENSION}";
    var helpers = this._members
      .Where(m => m.Role == group && m.Io.IsOnline && (m.Io.Caps & BackendCaps.AtomicRename) != 0)
      .Where(m => finals.All(f => f.Volume.MemberId != m.Io.MemberId) && !this._IsCoolingDown(m.Io.MemberId))
      .Select(m => new StripeSession.Member(m.Io, helperName, false, IsFinal: false))
      .Take(striping ? StripeSession.MaxMembers - finals.Count : 0)
      .ToList();
    if (finals.Count + helpers.Count < 2 && group != MemberRole.Landing)
      return;

    var copiesPerBlock = Math.Min(finals.Count, ConfigValidator.EffectiveMinCopiesBeforeAck(effective.Write, effective.Duplication));
    this._stripes[normalized] = new([.. finals, .. helpers], this._cache.Pages.BlockSize, copiesPerBlock, this._LoadScore,
      this._StripeWrite, this._StripeRead, allowDegraded: this._config.Resilience?.AcceptDegradedWrites ?? true);
  }

  /// <summary>One run of a stripe session onto one disk: through its queue, visible to readiness, no barrier (it is a temp).</summary>
  private void _StripeWrite(StripeSession.Member member, long offset, ReadOnlySpan<byte> data, bool create) {
    this._BeginIo(member.Volume.MemberId);
    try {
      using var admission = this._queues.Enter(member.Volume, IoKind.Write, data.Length);
      if (create && PoolPaths.GetParent(member.Path) is { Length: > 0 } parent)
        member.Volume.EnsureFolder(parent, member.Shadow); // a helper may never have held this folder
      using var stream = member.Volume.OpenWrite(member.Path, member.Shadow, create);
      stream.Seek(offset, SeekOrigin.Begin);
      stream.Write(data);
    } catch (Exception) {
      this._NoteMemberFault(member.Volume.MemberId);
      throw;
    } finally {
      this._EndIo(member.Volume.MemberId);
    }
  }

  private int _StripeRead(StripeSession.Member member, long offset, Span<byte> buffer) {
    this._BeginIo(member.Volume.MemberId);
    try {
      using var admission = this._queues.Enter(member.Volume, IoKind.Read, buffer.Length);
      using var stream = member.Volume.OpenRead(member.Path, member.Shadow);
      if (offset >= stream.Length)
        return 0;

      stream.Seek(offset, SeekOrigin.Begin);
      return stream.Read(buffer);
    } finally {
      this._EndIo(member.Volume.MemberId);
    }
  }

  private static void _TruncateMember(StripeSession.Member member, long length) => member.Volume.Truncate(member.Path, member.Shadow, length);

  /// <summary>
  /// Ends a stripe session before its file is published: fills every final that can be completed
  /// and deletes the helpers' temps (and any final that could not be). Afterwards the remaining
  /// staged temps are whole files, and the ordinary publish makes them durable and renames them.
  /// Put back on failure, so a later close or the unmount tries again.
  /// </summary>
  /// <returns>
  /// The copies to publish — exactly the finals now whole, never "every temp with the staged name",
  /// so a final that failed part-way can never be renamed into place — and whether the file is left
  /// short of its duplication level and needs healing once published.
  /// </returns>
  private (IReadOnlyList<PhysicalCopy> Publish, bool HealAfter) _CompleteStripe(string normalized, StripeSession stripe) {
    try {
      var stagedName = _StagedNameOf(normalized);
      var finals = stripe.Finals.ToArray();

      // Every final that is still reachable is filled — in parallel, one per disk, so waiting for
      // all of them costs about what waiting for one does, and a published file is fully duplicated
      // from the moment it has its name. A final that cannot be completed (its disk refused, or
      // failed) is dropped; the copies that are whole are published, and the healer makes up the rest.
      var candidates = finals.Where(f => f.Volume.IsOnline).ToArray();
      var whole = new System.Collections.Concurrent.ConcurrentBag<StripeSession.Member>();
      var refusals = new System.Collections.Concurrent.ConcurrentBag<Exception>();
      Parallel.ForEach(candidates, final => {
        try {
          stripe.Fill(final, _TruncateMember);
          whole.Add(final);
        } catch (Exception e) when (e is PoolFsException or IOException) {
          refusals.Add(e);
        }
      });

      // No final could be completed, so the acknowledged blocks live on helpers only: the helper
      // missing the fewest takes the staged name and becomes the primary.
      if (whole.IsEmpty)
        foreach (var heir in stripe.CreatedHelpers().Where(h => h.Volume.IsOnline).OrderBy(stripe.MissingOn).ToArray())
          try {
            heir.Volume.AtomicReplace(heir.Path, stagedName, false);
            var promoted = stripe.Promote(heir, stagedName);
            stripe.Fill(promoted, _TruncateMember);
            whole.Add(promoted);
            break;
          } catch (Exception e) when (e is PoolFsException or IOException) {
            refusals.Add(e);
          }

      if (whole.IsEmpty)
        System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(
          refusals.FirstOrDefault() ?? new PoolFsException(PoolFsError.IoError, $"No disk could complete '{normalized}'")).Throw();

      var fill = whole.OrderBy(f => f.Shadow).ToArray();

      // what the application stamped on the open file, back on every finished copy (filling moved it)
      if (stripe.PendingCreationTimeUtc != null || stripe.PendingLastWriteTimeUtc != null || stripe.PendingPermissions != null)
        foreach (var final in fill) {
          if (stripe.PendingPermissions is { } mode && (final.Volume.Caps & BackendCaps.Permissions) != 0)
            final.Volume.SetPermissions(final.Path, final.Shadow, mode);
          if ((final.Volume.Caps & BackendCaps.Timestamps) != 0)
            final.Volume.SetTimestamps(final.Path, final.Shadow, stripe.PendingCreationTimeUtc, stripe.PendingLastWriteTimeUtc);
        }
      // only temps that exist: a helper that never took a block has none, and deleting it anyway cost
      // every disk of the group an operation per file — and, being quick, taught placement that an
      // idle slow disk was fast
      foreach (var member in finals.Except(fill).Concat(stripe.CreatedHelpers()).Distinct())
        try {
          member.Volume.Delete(member.Path, member.Shadow);
        } catch (PoolFsException) {
          // an orphaned temp is swept on the next mount
        }

      this._Invalidate(stagedName);
      var duplication = this._placement.DuplicationLevelFor(PoolPaths.GetParent(normalized));
      return ([.. fill.Select(f => new PhysicalCopy(f.Volume, f.Shadow))], fill.Length < duplication);
    } catch {
      this._stripes[normalized] = stripe;
      throw;
    }
  }

  private MemberRole _RoleOf(IVolumeIO volume) => this._members.FirstOrDefault(m => m.Io.MemberId == volume.MemberId)?.Role ?? MemberRole.Capacity;

  /// <summary>Whether a member may receive a file the pool did not already have there: never an idle or read-only one (live roles).</summary>
  private bool _TakesNewFiles(IVolumeIO volume) => this._placement.RoleOf(volume.MemberId) is not (MemberRole.Idle or MemberRole.ReadOnly);

  /// <summary>
  /// Keeps a landing-zone file inside the landing zone only while it fits there (docs/IncomingFiles.md):
  /// when <paramref name="newLength"/> would take the landing final past the fast tier's low watermark,
  /// the session moves to the storage group before the bytes are written — which, before the first
  /// block, is a file that never landed at all. False when it stays where it is.
  /// </summary>
  private bool _RehomeIfOutgrown(string normalized, StripeSession stripe, long newLength) {
    var growth = newLength - stripe.Length;
    if (growth <= 0)
      return false;

    var landingFinals = stripe.Finals.Where(f => this._RoleOf(f.Volume) == MemberRole.Landing).ToArray();
    if (landingFinals.Length == 0 || landingFinals.All(f => this._placement.LandingCanTake(f.Volume, growth)))
      return false;

    return this._RehomeStripe(normalized, stripe, newLength);
  }

  /// <summary>Gives the session storage-group finals (with fresh staged temps) and storage helpers; false when the storage group cannot take the file.</summary>
  private bool _RehomeStripe(string normalized, StripeSession stripe, long size) {
    var stagedName = _StagedNameOf(normalized);
    var parent = PoolPaths.GetParent(normalized);
    var duplication = this._placement.DuplicationLevelFor(parent);

    var primary = this._placement.ChooseDrainTarget(size, []);
    if (primary == null) {
      DriveBender.Logger($"[Warning]'{normalized}' outgrew the landing zone, but no storage disk can take {size:N0} bytes — it stays where it is");
      return false;
    }

    var finals = new List<StripeSession.Member> { new(primary, stagedName, false, IsFinal: true) };
    var holders = new List<IVolumeIO> { primary };
    while (finals.Count < duplication && this._placement.ChooseShadowTarget(size, holders, MemberRole.Capacity) is { } shadow) {
      finals.Add(new(shadow, stagedName, true, IsFinal: true));
      holders.Add(shadow);
    }

    foreach (var final in finals) {
      if (parent.Length > 0)
        final.Volume.EnsureFolder(parent, final.Shadow);
      using (final.Volume.OpenWrite(stagedName, final.Shadow, true)) { }
    }

    var helperName = $"{normalized}.{Guid.NewGuid().ToString("N")[..8]}.STRIPE.{DriveBender.DriveBenderConstants.TEMP_EXTENSION}";
    var striping = ConfigResolver.ResolveForFolder(this._config, parent).Write?.Striping != false;
    var helpers = this._members
      .Where(m => m.Role == MemberRole.Capacity && m.Io.IsOnline && (m.Io.Caps & BackendCaps.AtomicRename) != 0)
      .Where(m => holders.All(h => h.MemberId != m.Io.MemberId) && stripe.Members.All(s => s.Volume.MemberId != m.Io.MemberId))
      .Where(m => !this._IsCoolingDown(m.Io.MemberId))
      .Select(m => new StripeSession.Member(m.Io, helperName, false, IsFinal: false))
      .Take(striping ? Math.Max(0, StripeSession.MaxMembers - stripe.Members.Count - finals.Count) : 0)
      .ToList();

    stripe.Rehome(finals, helpers);
    this._Invalidate(stagedName);
    this._activity.Publish(ActivityKind.Rebalance, normalized, size, toMember: primary.DisplayName,
      reason: stripe.Length == 0 ? "does not fit the landing zone — written to storage" : "outgrew the landing zone — continues in storage");
    return true;
  }

  /// <summary>
  /// The space optimizer for this mounted pool (docs/SpaceSavings.md), or null when the pool's
  /// settings turn both of its jobs off. It holds no file while it reads (<see cref="_SpaceFeed"/>),
  /// and its reads are charged to each member's background allowance like any other pool job.
  /// </summary>
  public SpaceOptimizer? CreateSpaceOptimizer() {
    var space = this._config.Space;
    var deduplicate = space?.Deduplicate ?? true;
    var sparsify = space?.Sparsify ?? true;
    if (!deduplicate && !sparsify || this.IsReadOnly)
      return null;

    return new([.. this._members.Select(m => m.Io)], () => new _SpaceFeed(this), deduplicate, sparsify, this.AdmitBulk);
  }

  /// <summary>Runs the space optimizer now; an empty report when it is off.</summary>
  public SpaceReport OptimizeSpace(OperationContext? operation = null) => this.CreateSpaceOptimizer()?.Run(operation) ?? SpaceReport.Empty;

  /// <summary>
  /// The space optimizer's view of this pool. A watch hears every change the engine makes to a path
  /// (<see cref="WriteWatch"/>: writes, truncates, renames, deletes, new times, owed copies landing)
  /// and every change anyone makes on a member's disk (<see cref="MemberChangeFeed"/>). The commit
  /// window takes the path's lease WITHOUT waiting and only when the file is closed, clean and not
  /// staged, so an application never waits on the optimizer for longer than one rename; when the
  /// window cannot be had at once, the file waits for the next pass instead.
  /// </summary>
  private sealed class _SpaceFeed(PoolFileSystem fs) : IChangeFeed, IDisposable {

    private readonly MemberChangeFeed _disks = new(fs._members.Select(m => m.Io));

    public IPathWatch Watch(string path) {
      var normalized = PoolPaths.Normalize(path);
      var disk = this._disks.Watch(normalized);
      var token = fs._writeWatch.Begin(normalized);

      // a file with writes still owed to a copy, or still being written, is not as its copies show
      var unsettled = fs._staging.ContainsKey(normalized) || fs._writeBuffer.IsDirty(normalized);
      return new _Watch(fs, normalized, token, disk, unsettled);
    }

    public IDisposable? TryCommit(IReadOnlyList<IPathWatch> watches) {
      if (watches.Any(w => w.Changed))
        return null;

      var paths = watches.Select(w => w.Path).Distinct(PoolPaths.PathComparer).Order(StringComparer.Ordinal).ToList();
      // a folder rename must not move a path mid-commit; one that is under way or waiting wins
      if (!fs._folderRenameGate.TryEnterReadLock(0))
        return null;

      IDisposable? gate = new GateHold(fs._folderRenameGate, false);
      var leases = new List<IDisposable>();
      try {
        foreach (var path in paths) {
          if (fs._handles.TryAcquireWrite(path, TimeSpan.Zero) is not { } lease)
            return null;

          leases.Add(lease);
          if (fs._staging.ContainsKey(path) || fs._writeBuffer.IsDirty(path) || fs._handles.IsOpen(path))
            return null;
        }

        // checked again with the leases held: no write can be in flight now, and one that landed
        // since the watch began has reported itself
        if (watches.Any(w => w.Changed))
          return null;

        var window = new _Window(fs, paths, leases, gate);
        leases = [];
        gate = null;
        return window;
      } finally {
        foreach (var lease in leases)
          lease.Dispose();
        gate?.Dispose();
      }
    }

    public void Dispose() => this._disks.Dispose();

    private sealed class _Watch(PoolFileSystem fs, string path, long token, IPathWatch disk, bool unsettled) : IPathWatch {
      public string Path => path;
      public bool Changed => unsettled || disk.Changed || fs._writeWatch.Changed(path, token);

      public void Dispose() {
        fs._writeWatch.End(path);
        disk.Dispose();
      }
    }

    /// <summary>Closes a commit window, after dropping what the pool cached about paths whose data may now be shared.</summary>
    private sealed class _Window(PoolFileSystem fs, List<string> paths, List<IDisposable> leases, IDisposable gate) : IDisposable {
      public void Dispose() {
        try {
          foreach (var path in paths)
            fs._Invalidate(path);
        } finally {
          foreach (var lease in leases)
            lease.Dispose();
          gate.Dispose();
        }
      }
    }
  }

  /// <summary>Publishes one striped file closed under the performance policy; false when there was none to do.</summary>
  public bool PublishOneDeferredStripe() {
    while (this._deferredPublishes.TryDequeue(out var path)) {
      if (!this._staging.ContainsKey(path) || this._handles.IsOpen(path))
        continue; // published or deleted since, or reopened: its next close decides again

      using var namespaceHold = this._EnterNamespaceShared();
      this._PublishStaged(path);
      return true;
    }

    return false;
  }

  /// <summary>
  /// Whether this close hands its file to the background publisher instead of publishing it before
  /// it returns — which is what POSIX asks of a close (nothing: the barrier is fsync), and what
  /// <c>write.closeIsDurable</c> turns back off.
  ///
  /// Making every close durable meant one flush and one rename per copy, in series, before the
  /// application could open its next file; a copy tool writing small files spent nearly all its time
  /// waiting on disk barriers one at a time. Queued, the publishes of many files run side by side,
  /// and the filesystem folds their flushes into far fewer journal commits.
  ///
  /// What it costs is exactly POSIX's bargain: a power cut within about a second of the close loses
  /// that file's new content. Never into a torn file — a publish still flushes before it renames —
  /// so what remains is the previous version, or no file for a new one. An fsync publishes at once.
  /// </summary>
  private bool _QueuesPublish(string path) {
    if (this._closedPublishers == null || this._closedPublisherStopping)
      return false;

    var effective = ConfigResolver.ResolveForFolder(this._config, PoolPaths.GetParent(path));
    if (effective.Write?.CloseIsDurable == true)
      return false;

    if (Volatile.Read(ref this._closedPublishesPending) >= _MAX_CLOSED_PUBLISHES_PENDING)
      return false; // back-pressure: the disks are behind, so this close pays for its own file

    Interlocked.Increment(ref this._closedPublishesPending);
    this._closedPublishes.Enqueue(path);
    this._closedPublishSignal.Release();
    return true;
  }

  /// <summary>
  /// Publishes a file whose writer has closed it but whose background publish has not run yet,
  /// before anything else is done to it.
  ///
  /// A staged file is "being written for the first time" everywhere else in the engine: a delete
  /// drops it as a file that never existed, a snapshot leaves it out, a restore sees its name as in
  /// use. Those rules are right for a file still open for its first write, and wrong for one its
  /// writer has finished — so the moment anything reaches for such a file, it becomes the ordinary
  /// published file it would have been with a durable close. Called before the namespace gate is
  /// taken, as every caller's own gate follows.
  /// </summary>
  private void _SettleClosed(string normalized) {
    if (!this._staging.ContainsKey(normalized) || this._handles.IsOpen(normalized))
      return;

    using var namespaceHold = this._EnterNamespaceShared();
    using var lease = this._handles.AcquireWrite(normalized);
    if (this._staging.ContainsKey(normalized) && !this._handles.IsOpen(normalized))
      this._PublishStagedLocked(normalized);
  }

  /// <summary>
  /// Starts the publishers: several threads, each taking the next closed file the moment it is free.
  /// Their flushes overlap, and the filesystem folds overlapping flushes into shared journal commits.
  /// Batches were tried first and lost to plain synchronous closes under many writers: a batch
  /// waits for its slowest file before the next one starts, and the disk idles in between.
  /// </summary>
  /// <summary>Puts a closed, still-staged file back in the publisher's queue (a publish of it failed).</summary>
  private void _RequeueClosed(string path) {
    if (this._closedPublishers == null || this._closedPublisherStopping || this._handles.IsOpen(path))
      return; // the unmount, or the next close, publishes it

    Interlocked.Increment(ref this._closedPublishesPending);
    this._closedPublishes.Enqueue(path);
    this._closedPublishSignal.Release();
  }

  private void _StartClosedPublisher() {
    if (this._closedPublishers != null || this.IsReadOnly)
      return;

    this._closedPublisherStopping = false;
    this._closedPublishers = [.. Enumerable.Range(0, Math.Clamp(Environment.ProcessorCount, 4, 16))
      .Select(i => new Thread(this._RunClosedPublisher) { IsBackground = true, Name = $"pool-publish-{i}" })];
    foreach (var worker in this._closedPublishers)
      worker.Start();
  }

  /// <summary>Stops taking closes into the queue and publishes everything already in it.</summary>
  private void _StopClosedPublisher() {
    var workers = this._closedPublishers;
    if (workers == null)
      return;

    this._closedPublisherStopping = true;
    this._closedPublishSignal.Release(workers.Length);
    foreach (var worker in workers)
      worker.Join();

    this._closedPublishers = null;
    var left = new List<string>();
    while (this._closedPublishes.TryDequeue(out var path)) {
      Interlocked.Decrement(ref this._closedPublishesPending);
      left.Add(path);
    }

    this._PublishInParallel([.. left.Distinct(PoolPaths.PathComparer)], skipOpen: true); // the unmount publishes any that fail
  }

  private void _RunClosedPublisher() {
    while (!this._closedPublisherStopping) {
      if (!this._closedPublishes.TryDequeue(out var path)) {
        this._closedPublishSignal.Wait(TimeSpan.FromMilliseconds(250));
        continue;
      }

      Interlocked.Decrement(ref this._closedPublishesPending);

      try {
        // Decided under the file's lease, not before it: a publish another thread is running (a
        // settle, a snapshot, a back-pressured close) takes the file off the staging list before it
        // renames, and a check made in between dropped a file whose publish then FAILED and put it
        // back — staged again, and in nobody's queue.
        using var namespaceHold = this._EnterNamespaceShared();
        using var lease = this._handles.AcquireWrite(path);
        if (!this._staging.ContainsKey(path) || this._handles.IsOpen(path))
          continue; // published, deleted or renamed since, or reopened: its next close decides again

        this._PublishStagedLocked(path);
      } catch (Exception e) when (e is not OutOfMemoryException) {
        // it stays staged; tried again shortly, and at the latest by the unmount
        DriveBender.Logger($"[Warning]Could not publish '{path}' yet: {e.Message}");
        Thread.Sleep(TimeSpan.FromMilliseconds(500)); // a failing disk is not retried in a tight loop
        this._RequeueClosed(path);
      }
    }
  }

  /// <summary>
  /// Publishes several staged files side by side. Each publish is the same flush-then-rename as
  /// ever; running them together is what lets the filesystem share one journal commit among many
  /// files' flushes. Returns the paths whose publish failed (they stay staged).
  /// </summary>
  private List<string> _PublishInParallel(IReadOnlyList<string> paths, bool skipOpen) {
    var failed = new System.Collections.Concurrent.ConcurrentBag<string>();
    Parallel.ForEach(paths, new ParallelOptions { MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount, 4, 16) }, path => {
      if (!this._staging.ContainsKey(path) || (skipOpen && this._handles.IsOpen(path)))
        return; // published, deleted or renamed since, or reopened: its next close decides again

      try {
        using var namespaceHold = this._EnterNamespaceShared();
        this._PublishStaged(path);
      } catch (Exception e) when (e is PoolFsException or IOException or UnauthorizedAccessException) {
        DriveBender.Logger($"[Warning]Could not publish '{path}' yet: {e.Message}");
        failed.Add(path);
      }
    });

    return [.. failed];
  }

  /// <summary>
  /// Publishing a striped file waits for its finals to be filled — unless the folder's policy is
  /// performance, where the close returns at once and the publish runs in the background.
  /// </summary>
  private bool _DefersPublish(string path) {
    if (!this._stripes.ContainsKey(path))
      return false;

    var effective = ConfigResolver.ResolveForFolder(this._config, PoolPaths.GetParent(path));
    if (effective.Write?.Policy != WritePolicy.Performance)
      return false;

    this._deferredPublishes.Enqueue(path);
    return true;
  }

  #endregion

  /// <summary>
  /// Brings a file up to its folder's duplication level D by creating missing shadow copies
  /// (SAFE-DUP), streamed from an existing copy so the file is never held in RAM (SAFE-BIGFILE).
  /// </summary>
  private void _EnsureShadows(string normalized, IReadOnlyList<PhysicalCopy> knownCopies) {
    var duplication = this._placement.DuplicationLevelFor(PoolPaths.GetParent(normalized));
    if (duplication < 2)
      return;

    var holders = knownCopies.Count > 0
      ? knownCopies.Select(c => c.Volume).ToList()
      : [.. this._Online.Where(m => m.FileExists(normalized, false) || m.FileExists(normalized, true))];
    if (holders.Count == 0)
      return;

    var sourceVol = holders[0];
    var sourceShadow = knownCopies.Count > 0 ? knownCopies[0].Shadow : !sourceVol.FileExists(normalized, false);
    var size = sourceVol.Stat(normalized, sourceShadow)?.Length ?? 0;

    // Members that have just REFUSED this copy, kept apart from the ones that hold it. Both are
    // excluded from the next choice, for different reasons: a holder already has the data, and a
    // refuser has proved it cannot take it. Without the second list a two-member pool with one
    // frozen disk picks the frozen one on every pass, for ever.
    var refused = new List<IVolumeIO>();

    while (holders.Count < duplication) {
      var target = this._placement.ChooseShadowTarget(size, [.. holders, .. refused]);
      if (target == null) {
        DriveBender.Logger($"[Warning]Duplication level {duplication} for '{normalized}' not placeable — no independent failure domain left; owed copies deferred (SAFE-PHYS)");
        return;
      }

      var parent = PoolPaths.GetParent(normalized);
      try {
        target.EnsureFolder(parent, true);
        if (size == 0 && _IsStagedName(normalized) && (target.Caps & BackendCaps.AtomicRename) != 0) {
          // The duplicate of a brand-new file, made at Create before a byte is written. The full
          // publish below — temp file, durability barrier, rename — protects a VISIBLE file from a
          // torn copy, and there is nothing here to protect: the file is empty, invisible until it
          // is published, and covered by the still-open Create intent; a crash leaves an orphaned
          // temp that recovery's sweep removes on every mount. Measured, that publish was a quarter
          // of the whole cost of creating a small file.
          using (target.OpenWrite(normalized, true, true)) { }
        } else
          WholeFilePublisher.CopyBetween(sourceVol, normalized, sourceShadow, target, normalized, true,
            admit: this._AdmitBulkBetween(sourceVol, target));
      } catch (PoolFsException e) {
        // A member with no ROOM for the second copy already defers it and lets the write succeed —
        // and a member that cannot take it because its filesystem went read-only under us, or its
        // controller started refusing, is the same situation reached by a different road. Failing
        // the whole write there loses a file the pool could perfectly well have stored on a healthy
        // member, for the sake of a redundancy the healer exists to restore. This is the commonest
        // real disk failure there is: ext4 remounts itself read-only on the first I/O error.
        DriveBender.Logger(
          $"[Warning]'{target.DisplayName}' refused the duplicate copy of '{normalized}' ({e.Error}: {e.Message}) — "
          + "the file is stored, and the owed copy is deferred to the healer");
        this._NoteMemberFault(target.MemberId); // and nothing else gets placed there until it recovers
        this._placement.InvalidateAll();
        refused.Add(target);
        continue;
      }

      this._activity.Publish(ActivityKind.Duplicate, normalized, size,
        fromMember: sourceVol.DisplayName, toMember: target.DisplayName,
        reason: $"duplication level {duplication}");
      holders.Add(target);
    }
  }

  public void Rename(string from, string to, RenameFlags flags) {
    this._RequireWritable();
    var fromNormalized = PoolPaths.Normalize(from);
    var toNormalized = PoolPaths.Normalize(to);
    this._SettleClosed(fromNormalized);
    this._SettleClosed(toNormalized);
    _RefuseWriteToSnapshotTree(fromNormalized);
    _RefuseWriteToSnapshotTree(toNormalized);
    _RefuseReservedName(toNormalized);

    // renaming a path to itself (identical, or only a case change on a case-insensitive backend)
    // must NEVER go through the overwrite path — "the target" resolves to the source's own copies,
    // and deleting them would destroy the file. An exact no-op returns; a case change flips in place.
    var sameFile = fromNormalized.Equals(toNormalized, PoolPaths.PathComparison);
    if (fromNormalized.Equals(toNormalized, StringComparison.Ordinal))
      return; // pure no-op

    // Differing ONLY in case is the dangerous shape. Where the storage folds the two names into
    // one file, "the target" IS the source and the overwrite path below would delete the very file
    // being renamed. The engine's own comparison follows the PLATFORM, which is right for its
    // internal maps and not sufficient here: an NTFS volume or an SMB share mounted under Linux is
    // case-insensitive on a platform that is not, so the member is asked rather than assumed.
    var caseOnly = fromNormalized.Equals(toNormalized, StringComparison.OrdinalIgnoreCase);

    // A folder rename takes the namespace gate EXCLUSIVELY, a file rename shares it — and either
    // way BEFORE the leases, as every other operation does, so no order can invert. Which one this
    // is has to be guessed before the leases and confirmed after; a guess of "file" that turns out
    // to be a folder goes round again as a folder.
    for (var asFolder = this._IsFolderOnly(fromNormalized); ; asFolder = true) {
      using var namespaceHold = asFolder ? this._EnterNamespaceExclusive() : this._EnterNamespaceShared();

      // exclusive on BOTH endpoints for the whole rename, acquired in a deterministic ordinal
      // order so two renames in opposite directions can never deadlock. A case-only rename maps
      // to ONE state (the table is case-insensitive) and therefore takes a single lease.
      var takeFirst = string.CompareOrdinal(fromNormalized, toNormalized) <= 0 ? fromNormalized : toNormalized;
      var takeSecond = takeFirst == fromNormalized ? toNormalized : fromNormalized;
      using var leaseFirst = this._handles.AcquireWrite(takeFirst);
      using var leaseSecond = sameFile ? null : this._handles.AcquireWrite(takeSecond);

      // renaming a file that is still being written publishes it first (temp → final), then renames
      if (this._staging.ContainsKey(fromNormalized))
        this._PublishStagedLocked(fromNormalized);

      // and a TARGET whose publish is still pending is published before it is replaced: left
      // pending, its publish would land after the rename and put the older file back over the newer
      if (!sameFile && this._staging.ContainsKey(toNormalized) && !this._handles.IsOpen(toNormalized))
        this._PublishStagedLocked(toNormalized);

      // a stale copy of either name would keep it, or turn up under it again
      this._SettleMissedLocked(fromNormalized);
      if (!sameFile)
        this._SettleMissedLocked(toNormalized);

      var copies = this._placement.ResolveCopies(fromNormalized);
      if (copies.Count == 0) {
        // not a file — folders resolve by their directory presence (FR-RENAME for directories)
        if (this._Online.Any(m => m.FolderExists(fromNormalized, false))) {
          if (!asFolder)
            continue; // became a folder since the guess: again, with the gate held exclusively

          this._RenameFolder(fromNormalized, toNormalized);
          return;
        }

        throw new PoolFsException(PoolFsError.NotFound, $"Path not found: {from}");
      }

      // Both names stop having block indexes BEFORE anything moves: the rename completes its intent
      // before the end of the move, and a crash in between left the target's old index on disk with
      // nothing in the journal to say it had been replaced.
      this._blocks.Changed(fromNormalized);
      this._blocks.Changed(toNormalized);
      this._RenameFileLocked(from, to, flags, fromNormalized, toNormalized, sameFile, caseOnly, copies);
      return;
    }
  }

  /// <summary>
  /// Moves a file that is open for writing aside to "&lt;name&gt; (displaced &lt;when&gt;)&lt;ext&gt;" in its folder,
  /// so a rename can take its name without losing it. A file still being written for the first time
  /// is published first, exactly as renaming such a file publishes it; its writer then carries on in
  /// place under the new name. The caller holds the path's write lease and the namespace gate.
  /// </summary>
  private void _DisplaceLocked(string normalized) {
    if (this._staging.ContainsKey(normalized))
      this._PublishStagedLocked(normalized);

    this._SettleMissedLocked(normalized);
    var copies = this._placement.ResolveCopies(normalized);
    if (copies.Count == 0)
      return; // nothing under the name to keep

    for (var attempt = 1; ; ++attempt) {
      var displaced = this._DisplacedNameFor(normalized, attempt);
      if (this._placement.ResolveCopies(displaced).Count > 0 || this._staging.ContainsKey(displaced))
        continue;

      // a name nobody can be holding yet; should somebody be, the next one is taken rather than waited for
      using var lease = this._handles.TryAcquireWrite(displaced, TimeSpan.Zero);
      if (lease == null)
        continue;

      this._RenameFileLocked(normalized, displaced, RenameFlags.None, normalized, displaced, sameFile: false, caseOnly: false, copies);
      DriveBender.Logger($"[Warning]'{normalized}' was still open for writing when another file was renamed over it; it is kept as '{displaced}'");
      this._activity.Publish(ActivityKind.Write, displaced, reason: $"kept beside '{normalized}': still being written when another file took its name");
      return;
    }
  }

  private string _DisplacedNameFor(string normalized, int attempt) {
    var name = PoolPaths.GetName(normalized);
    var dot = name.LastIndexOf('.');
    var (stem, extension) = dot > 0 ? (name[..dot], name[dot..]) : (name, "");
    var when = this._clock().ToLocalTime().ToString("yyyy-MM-dd HH-mm-ss", System.Globalization.CultureInfo.InvariantCulture);
    var displaced = attempt == 1 ? $"{stem} (displaced {when}){extension}" : $"{stem} (displaced {when}, {attempt}){extension}";
    var parent = PoolPaths.GetParent(normalized);
    return parent.Length == 0 ? displaced : $"{parent}/{displaced}";
  }

  /// <summary>
  /// A handle whose file was deleted while it was open reaches nothing any more. It used to stay bound
  /// to the NAME, so once a new file took the name, the old writer's next write went into the new file.
  /// </summary>
  private static void _RefuseDeleted(HandleTable.OpenHandle open) {
    if (open.File.Deleted)
      throw new PoolFsException(PoolFsError.StaleHandle, "The file was deleted while this handle was open");
  }

  /// <summary>
  /// A delete of a file the application still has open: every copy is renamed to a hidden name beside
  /// it (journalled as the delete it is), the open state follows, and the last close removes it. A
  /// power cut before then leaves temps the next mount sweeps, which is also what POSIX does with a
  /// file deleted while open: it does not outlive the machine going down. The caller holds the lease.
  /// </summary>
  private void _RemoveNameKeepingOpenFile(string normalized, IReadOnlyList<PhysicalCopy> copies, IReadOnlyList<long>? staleIntents) {
    var hidden = $"{normalized}.{Guid.NewGuid().ToString("N")[..8]}.OPEN.{DriveBender.DriveBenderConstants.TEMP_EXTENSION}";
    var sequence = this._journal.LogIntent(JournalOp.Delete, normalized);
    foreach (var copy in copies)
      copy.Volume.AtomicReplace(normalized, hidden, copy.Shadow);

    this._journal.Complete(sequence, JournalOp.Delete);
    this._InvalidateChecksums(normalized);
    foreach (var staleSequence in staleIntents ?? [])
      this._journal.Complete(staleSequence, JournalOp.Write);

    this._Invalidate(normalized);
    this._Invalidate(hidden);
    this._shadow.Remove(normalized);
    this._handles.RenamePath(normalized, hidden);
    this._handles.RemoveAtLastClose(hidden);
  }

  /// <summary>The last handle on a file deleted while open is gone: the hidden copies go with it.</summary>
  private void _RemoveDeletedOpenFile(string hidden) {
    using var lease = this._handles.AcquireWrite(hidden);
    this._writeBuffer.Drain(hidden);
    foreach (var copy in this._placement.ResolveCopies(hidden))
      try {
        copy.Volume.Delete(hidden, copy.Shadow);
      } catch (PoolFsException) {
        // swept as a temp on the next mount
      }

    this._Invalidate(hidden);
    this._shadow.Remove(hidden); // reads through the open handles remembered it
  }

  /// <summary>
  /// Turns a truncate-to-nothing of an existing file into a staged replacement: an empty temp beside
  /// each copy, on the same disk and on the same side (primary or shadow), so the publish at the last
  /// close renames each one over exactly the copy it replaces. Until then every read and write of the
  /// path goes to the replacement, as it would to a truncated file, while the old copies are still
  /// on disk. The old content is never truncated in place, so an overwrite that fails part-way (no
  /// room, a disk that drops, a power cut) leaves the old file, not neither version.
  ///
  /// Not for a file a snapshot pins (the store already keeps its old version, by rename) and not
  /// where any copy's storage cannot rename atomically; those truncate in place as before. The
  /// caller holds the path's write lease.
  /// </summary>
  private bool _TryBeginOverwriteLocked(string path) {
    if (this._staging.ContainsKey(path) || this._pinned.ContainsKey(path))
      return false;

    var copies = this._placement.ResolveCopies(path);
    if (copies.Count == 0 || copies.Any(c => (c.Volume.Caps & BackendCaps.AtomicRename) == 0))
      return false;

    this._FlushPathLocked(path); // owed blocks land on the old copies first: they are the version kept if this fails
    this._CloseWriteSession(path); // the old file's edit session ends here; the replacement is a new file

    var stagedName = _StagedNameOf(path);
    var made = new List<PhysicalCopy>();
    try {
      foreach (var copy in copies) {
        using (var stream = copy.Volume.OpenWrite(stagedName, copy.Shadow, true))
          stream.SetLength(0); // never inherit a stale temp's tail
        made.Add(copy);
      }
    } catch (PoolFsException) {
      foreach (var copy in made)
        try {
          copy.Volume.Delete(stagedName, copy.Shadow);
        } catch (PoolFsException) {
          // swept on the next mount
        }

      throw;
    }

    this._staging[path] = 0; // a publish over an existing name journals for itself (see _PublishStagedLocked)
    this._overwrites[path] = 0;
    this._Invalidate(stagedName);
    this._Invalidate(path);
    this._shadow.Record(path, new(NodeKind.File, 0, this._clock()));
    return true;
  }

  /// <summary>
  /// Whether the bin takes this version, beyond being on: why not, or null when it does. A file larger
  /// than <c>trash.maxFileSize</c> skips it; while the member that would keep it has less usable room
  /// than <c>trash.minFreeSpace</c>, nothing new goes to it; and a REPLACED version is kept only when
  /// the bin has none of that file from within <c>trash.replacedInterval</c>, so a log or a database
  /// rewritten all the time does not fill the bin one save at a time. Deletes ignore the interval.
  /// </summary>
  private string? _BinRefuses(string normalized, IReadOnlyList<PhysicalCopy> copies, bool replaced) {
    var trash = ConfigResolver.ResolveForFolder(this._config, PoolPaths.GetParent(normalized)).Trash;
    if (trash == null || copies.Count == 0)
      return null;

    var keeper = copies.OrderBy(c => c.Shadow).First();
    var volume = keeper.Volume;
    var total = volume.BytesTotal;
    if (trash.MaxFileSize is { } maxFileSize && (volume.Stat(normalized, keeper.Shadow)?.Length ?? 0) is var length
        && length > SizeSpec.Parse(maxFileSize).ResolveBytes(total))
      return $"it is larger than trash.maxFileSize ({length:N0} bytes)";

    if (total > 0 && volume.BytesFree - this._ReserveOf(volume.MemberId) < SizeSpec.Parse(trash.MinFreeSpace ?? "10%").ResolveBytes(total))
      return $"{volume.DisplayName} has less room than trash.minFreeSpace";

    if (replaced && trash.ResolvedReplacedInterval is var interval && interval > TimeSpan.Zero
        && this._trash.LastKeptUtc(normalized) is { } last && this._clock() - last < interval)
      return "a version of it was kept within trash.replacedInterval";

    return null;
  }

  private void _NoteSkippedBin(string normalized, string why, bool replaced) {
    var what = replaced ? "the version replaced" : "the deleted file";
    if (replaced)
      DriveBender.Logger($" - Not keeping {what} of '{normalized}' in the recycle bin: {why}");
    else
      DriveBender.Logger($"[Warning]Not keeping {what} '{normalized}' in the recycle bin: {why}; it is removed for good");
    this._activity.Publish(ActivityKind.Write, normalized, reason: $"{what} skipped the recycle bin: {why}");
  }

  /// <summary>Whether the recycle bin is on where this path lives, and whether it keeps a single copy.</summary>
  private (bool Keeps, bool DropDuplicates) _BinFor(string normalized) {
    var trash = ConfigResolver.ResolveForFolder(this._config, PoolPaths.GetParent(normalized)).Trash;
    return (trash?.Enabled == true, trash?.DropDuplicatesInTrash ?? true);
  }

  /// <summary>
  /// With the recycle bin on, a version about to be REPLACED goes to the bin, as a deleted one does:
  /// saving over the wrong file and renaming over the wrong file are what the bin is for. The owed
  /// bytes of the version are applied first, so the bin keeps the file the pool acknowledged. The
  /// caller holds the path's write lease and replaces the file afterwards.
  /// </summary>
  private void _KeepReplacedInBin(string normalized, IReadOnlyList<PhysicalCopy> copies) {
    var (keeps, dropDuplicates) = this._BinFor(normalized);
    if (!keeps || copies.Count == 0)
      return;

    if (this._BinRefuses(normalized, copies, replaced: true) is { } why) {
      this._NoteSkippedBin(normalized, why, replaced: true);
      return;
    }

    this._FlushBeforeKeeping(normalized);
    this._trash.KeepReplaced(normalized, this._placement.ResolveCopies(normalized), dropDuplicates);
    this._activity.Publish(ActivityKind.Write, normalized, reason: "the version replaced is kept in the recycle bin");
  }

  /// <summary>A path that is a folder on some member and a file on none — what a folder rename moves.</summary>
  private bool _IsFolderOnly(string normalized)
    => this._placement.ResolveCopies(normalized).Count == 0 && this._Online.Any(m => m.FolderExists(normalized, false));

  /// <summary>The file half of <see cref="Rename"/>, under its gate and both leases.</summary>
  private void _RenameFileLocked(string from, string to, RenameFlags flags, string fromNormalized, string toNormalized, bool sameFile, bool caseOnly,
    IReadOnlyList<PhysicalCopy> copies) {

    if (!this._ParentExists(toNormalized))
      throw new PoolFsException(PoolFsError.NotFound, $"Target parent folder not found: {to}");

    // A rename destroys a snapshot's view of BOTH endpoints and neither is obvious. The source path
    // stops naming this content, so a snapshot that recorded it would resolve to a live file that is
    // no longer there — the file is not lost, but the snapshot's account of it silently is. The
    // target, when it already exists, is overwritten outright, which is a delete wearing a different
    // verb.
    //
    // Preserved by COPY rather than by rename, unlike the other paths: the live file has to stay
    // where it is for the rename itself to have something to move. A rename of a pinned file
    // therefore costs what an in-place modification costs, and is rare enough for that to be the
    // right trade against making the rename itself a multi-step operation that can fail half way.
    //
    // A case-only rename has no distinct target to conflict with or overwrite — its "target copies"
    // ARE the source; only a genuinely different path is a real target. And a rename that is refused
    // changes nothing, so the refusal comes before any preserving: a copy made first was store space
    // spent on nothing, with the target dropped from the pinned set on the way.
    // A target somebody is still WRITING is never replaced out from under its writer: it is moved
    // aside to a name beside it first, and the writer's handle goes with it, as any open file follows
    // a rename. Its later writes and its close land there, and the rename takes the freed name.
    // Replacing it instead lost data either way: discarded, the writer's work was gone; left bound to
    // the name, the writer's next write went into the file that was renamed in.
    if (!sameFile && (flags & RenameFlags.ReplaceExisting) != 0 && this._handles.IsOpenForWrite(toNormalized))
      this._DisplaceLocked(toNormalized);

    var targetCopies = sameFile ? [] : this._placement.ResolveCopies(toNormalized);
    var staleCopies = this._StaleCopiesLeft(fromNormalized, copies);

    // A target still being written (open, so its publish could not be done above) has no copy under
    // its name yet — only a temp — but the name is taken all the same. Left alone, its publish at the
    // last close renamed the temp over this rename's file and the renamed file's bytes were gone.
    var stagedTarget = !sameFile && this._staging.ContainsKey(toNormalized);
    if ((targetCopies.Count > 0 || stagedTarget) && (flags & RenameFlags.ReplaceExisting) == 0)
      throw new PoolFsException(PoolFsError.Exists, $"Target already exists: {to}");

    this._PreserveIfPinned(fromNormalized, wholeFileReplaced: false);
    if (!sameFile)
      this._PreserveIfPinned(toNormalized, wholeFileReplaced: false);

    this._FlushPathLocked(fromNormalized); // pending mutations land under the old name first

    // replaced, as a delete of a file still being written replaces it: it never becomes visible
    if (stagedTarget)
      this._DiscardStagedLocked(toNormalized);

    // a file renamed over is replaced: with the bin on, it is kept there first. BEFORE the intent: once
    // the intent is durable, recovery finishes the rename, and a version not yet binned by then would
    // be replaced without ever reaching the bin
    if (!caseOnly)
      this._KeepReplacedInBin(toNormalized, targetCopies);

    this._RecordTombstoneForOffline(JournalOp.Rename, fromNormalized, toNormalized);
    var sequence = this._journal.LogIntent(JournalOp.Rename, fromNormalized, toNormalized);

    // Overwrite-on-rename leaves no orphans, and never an empty name. A copy of the old target where
    // the source has a copy of its own (same disk, same side) is REPLACED by the atomic rename below,
    // so the name always holds one version or the other. Only target copies with no source copy to
    // take their place are deleted, and they go first: until the renames, the name keeps its other
    // copies. Deleting every target copy first left a window in which the name held nothing, and
    // recovery read "no target" as "the rename never started", so a power cut there left the name
    // empty. Never deleted either: the SOURCE wearing the other spelling, which is what a case-only
    // rename means on a member whose storage does not distinguish the two.
    foreach (var stale in targetCopies) {
      if (caseOnly && !stale.Volume.IsCaseSensitive)
        continue;

      if (copies.Any(c => c.Volume.MemberId == stale.Volume.MemberId && c.Shadow == stale.Shadow))
        continue; // replaced in place by the rename below

      stale.Volume.Delete(toNormalized, stale.Shadow);
    }

    // namespace-atomic per member: the name flips via rename on every member holding a copy (FR-RENAME)
    foreach (var copy in copies)
      Move(copy);

    // stale copies nobody could set aside move along, and stay known as stale under the new name; the
    // current ones have moved by now, so a member that refuses owes the rename instead of failing it
    foreach (var copy in staleCopies)
      try {
        Move(copy);
      } catch (PoolFsException e) {
        this._tombstones.Record(JournalOp.Rename, fromNormalized, toNormalized, [copy.Volume.MemberId]);
        DriveBender.Logger($"[Warning]The stale copy of '{fromNormalized}' on '{copy.Volume.DisplayName}' could not be renamed — recorded for replay: {e.Message}");
      }

    this._journal.Complete(sequence, JournalOp.Rename);
    this._writeWatch.Changed(fromNormalized);
    this._writeWatch.Changed(toNormalized);
    this._integrity.RenameFile(fromNormalized, toNormalized);
    this.Damaged.Remove(toNormalized); // the file that had this name is gone
    this.Damaged.Rename(fromNormalized, toNormalized);

    // a member that is away keeps the replaced file under the new name: the rename it replays finds
    // the name taken and drops the file that was moved there
    this._missed.Rename(fromNormalized, toNormalized);
    if (targetCopies.Count > 0)
      this._NoteMissedWrite(toNormalized);

    this._handles.RenamePath(fromNormalized, toNormalized);
    this._shadow.Rename(fromNormalized, toNormalized);
    this._Invalidate(fromNormalized);
    this._Invalidate(toNormalized);
    this._RememberAsideName(fromNormalized, toNormalized);
    return;

    void Move(PhysicalCopy copy) {
      var parent = PoolPaths.GetParent(toNormalized);
      if (parent.Length > 0)
        copy.Volume.EnsureFolder(parent, false);
      if (copy.Shadow)
        copy.Volume.EnsureFolder(parent, true);

      copy.Volume.AtomicReplace(fromNormalized, toNormalized, copy.Shadow);
    }
  }

  /// <summary>
  /// What a file set aside by the kernel was called before (docs/Issues.md): hidden name, original.
  ///
  /// On Linux, deleting a file that is still open is not an unlink. FUSE renames it to
  /// <c>.fuse_hiddenNNNN</c> in the same folder and unlinks that name once the last handle closes.
  /// The recycle bin then kept the file under the hidden name, one nobody deleted, recognises or can
  /// restore by. A delete of such a name bins the file as what it was called before.
  /// </summary>
  private readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> _asideNames = new(PoolPaths.PathComparer);

  private static bool _IsKernelAsideName(string path) => PoolPaths.GetName(path).StartsWith(".fuse_hidden", StringComparison.Ordinal);

  private void _RememberAsideName(string from, string to) {
    // a name moved on keeps the name it was set aside from, if any; a user's own rename is what the user meant
    var original = this._asideNames.TryRemove(from, out var earlier) ? earlier : from;
    if (_IsKernelAsideName(to) && !_IsKernelAsideName(original))
      this._asideNames[to] = original;
    else
      this._asideNames.TryRemove(to, out _);
  }

  /// <summary>
  /// Renames a directory subtree (FR-RENAME for folders): the folder flips via one directory
  /// rename on every member that holds it — the embedded shadow folders travel along — then
  /// checksums, open handles, the shadow namespace and caches follow the new prefix.
  /// </summary>
  private void _RenameFolder(string fromNormalized, string toNormalized) {
    if (toNormalized.Length == 0 || fromNormalized.Length == 0)
      throw new PoolFsException(PoolFsError.AccessDenied, "The pool root cannot be renamed");
    if ((toNormalized + "/").StartsWith(fromNormalized + "/", PoolPaths.PathComparison))
      throw new PoolFsException(PoolFsError.InvalidArgument, $"Cannot move a folder into itself: {fromNormalized} → {toNormalized}");
    if (!this._ParentExists(toNormalized))
      throw new PoolFsException(PoolFsError.NotFound, $"Target parent folder not found: {toNormalized}");
    if (this._Online.Any(m => m.FolderExists(toNormalized, false) || m.FileExists(toNormalized, false)))
      throw new PoolFsException(PoolFsError.Exists, $"Target already exists: {toNormalized}");

    // the caller holds the namespace gate EXCLUSIVELY: nothing reaches a child from the flush
    // below until every open child follows the move
    System.Diagnostics.Debug.Assert(this._folderRenameGate.IsWriteLockHeld);

    // dirty children must land under the old name before the tree moves (SAFE-NOLOSS), and
    // children still being written publish first so no temp names travel with the subtree
    var fromPrefix = fromNormalized + "/";
    foreach (var stagedChild in this._staging.Keys.Where(k => k.StartsWith(fromPrefix, PoolPaths.PathComparison)).ToArray())
      this._PublishStaged(stagedChild);
    foreach (var dirty in this._writeBuffer.DirtyPaths.Where(p => p.StartsWith(fromPrefix, PoolPaths.PathComparison)).ToArray())
      this.FlushPath(dirty);

    // Edit sessions are keyed by path too, and the close that ends one looks under the file's NEW
    // name, so a session left open here would never be completed. Completing it is safe: every
    // write takes the gate this rename holds exclusively, so none is in flight, and each copy
    // already has every acknowledged write. The next write opens a session under the new name.
    foreach (var session in this._writeSessions.Keys.Where(k => k.StartsWith(fromPrefix, PoolPaths.PathComparison)).ToArray())
      this._CloseWriteSession(session);

    // A snapshot recorded its files by PATH, and after the move those paths name nothing, so each
    // pinned child is preserved first, as a file rename preserves its source. Without it the moved
    // file looks like any other live file, and the first edit to it overwrites the only bytes the
    // snapshot promised. Only pinned children pay; the settled content is what gets set aside.
    foreach (var pinnedChild in this._pinned.Keys.Where(k => k.StartsWith(fromPrefix, PoolPaths.PathComparison)).ToArray())
      using (this._handles.AcquireWrite(pinnedChild))
        this._PreserveIfPinned(pinnedChild, wholeFileReplaced: false);

    this._RecordTombstoneForOffline(JournalOp.Rename, fromNormalized, toNormalized);
    var sequence = this._journal.LogIntent(JournalOp.Rename, fromNormalized, toNormalized);

    var parent = PoolPaths.GetParent(toNormalized);
    foreach (var member in this._Online.Where(m => m.FolderExists(fromNormalized, false))) {
      if (parent.Length > 0)
        member.EnsureFolder(parent, false);

      member.RenameFolder(fromNormalized, toNormalized);
    }

    this._journal.Complete(sequence, JournalOp.Rename);
    this._integrity.RenameSubtree(fromNormalized, toNormalized);
    this.Damaged.Rename(fromNormalized, toNormalized);
    this._missed.RenameSubtree(fromNormalized, toNormalized);
    this._handles.RenameSubtree(fromNormalized, toNormalized);
    this._shadow.Rename(fromNormalized, toNormalized);

    // every cached child listing/placement under the old prefix is stale — drop the pool's caches —
    // and so are the children's cached blocks, under both names. The new name may hold blocks left
    // there before: reads do not wait for this rename, so one in flight can cache the old path's
    // bytes after the old side is dropped, and such blocks turn stale only when a folder takes that
    // name back — the rename that brings it back drops them here as its target.
    this._cache.Metadata.InvalidatePool(this._poolId);
    this._cache.Pages.InvalidateSubtree(this._poolId, fromNormalized);
    this._cache.Pages.InvalidateSubtree(this._poolId, toNormalized);
    this._placement.InvalidateAll();
    DriveBender.Logger($"Renamed folder '{fromNormalized}' to '{toNormalized}' across {this._Online.Count(m => m.FolderExists(toNormalized, false))} member(s)");
  }

  #region snapshots

  /// <summary>
  /// Takes a snapshot of the pool as it is now (docs/Snapshots.md). No data is copied: the
  /// namespace is recorded, and from here on nothing may destroy a version those paths point at.
  /// </summary>
  public SnapshotEntry TakeSnapshot(string name) {
    this._RequireWritable();

    // The name is a folder in the snapshot view (.snapshots/<name>), found case-insensitively. A
    // second snapshot of the same name was taken and then unreachable there, shadowed by the first;
    // a name with a separator in it named a folder that cannot exist.
    name = name?.Trim() ?? "";
    if (name.Length == 0 || name is "." or ".." || name.IndexOfAny(['/', '\\']) >= 0 || name.Any(char.IsControl))
      throw new PoolFsException(PoolFsError.InvalidArgument, $"'{name}' cannot name a snapshot: it becomes the folder .snapshots/<name>");
    if (this._SnapshotNamed(name) != null)
      throw new PoolFsException(PoolFsError.Exists, $"A snapshot named '{name}' already exists");

    var configured = this._config.Snapshots;
    if ((configured?.OnReserveFull ?? SnapshotReservePolicy.DropOldest) == SnapshotReservePolicy.Refuse) {
      var reserve = SizeSpec.Parse(configured?.Reserve ?? "10%").ResolveBytes(this.StatFs().BytesTotal);
      if (reserve > 0 && this._snapshots.StoreBytes() > reserve)
        throw new PoolFsException(PoolFsError.NoSpace,
          $"The snapshot store is over its {reserve:N0}-byte reserve and the policy is 'refuse' — "
          + "delete a snapshot, or raise snapshots.reserve.");
    }

    this._PublishClosedStaged();
    var paths = this._AllLogicalFiles().ToArray();
    this._snapshotTaking.EnterWriteLock();
    try {
      var taken = this._snapshots.Take(name, paths);
      foreach (var path in paths)
        this._pinned[path] = 0;

      this._Notice(Changes.ChangeKind.SnapshotTaken, taken.Name, 1);
      return taken;
    } finally {
      this._snapshotTaking.ExitWriteLock();
    }
  }

  /// <summary>
  /// Publishes every file whose writer has closed it but whose publish is still pending (the
  /// performance policy publishes a striped file in the background).
  ///
  /// Such a file is saved as far as its writer can tell, yet on disk it is still a hidden temp, and a
  /// snapshot records the published names — so it was simply not in the snapshot, and nothing kept
  /// its content when it was later overwritten. A file still OPEN for its first write stays out: it
  /// has no content yet that anybody has finished.
  /// </summary>
  private void _PublishClosedStaged() {
    foreach (var path in this._staging.Keys.ToArray()) {
      if (this._handles.IsOpen(path))
        continue;

      try {
        using var namespaceHold = this._EnterNamespaceShared();
        using var lease = this._handles.AcquireWrite(path);
        if (this._staging.ContainsKey(path) && !this._handles.IsOpen(path))
          this._PublishStagedLocked(path);
      } catch (PoolFsException e) {
        DriveBender.Logger($"[Warning]'{path}' could not be published before the snapshot and is not in it: {e.Message}");
      }
    }
  }

  public IReadOnlyList<SnapshotEntry> ListSnapshots() => this._snapshots.List();

  /// <summary>What every scheduled snapshot's name starts with; the rest is the moment it was due, in UTC.</summary>
  public const string ScheduledSnapshotPrefix = "auto-";

  /// <summary>The name a scheduled snapshot taken at <paramref name="utc"/> gets: <c>auto-20260930-060000</c> — sortable, and a valid folder name everywhere.</summary>
  public static string ScheduledSnapshotName(DateTime utc) => ScheduledSnapshotPrefix + utc.ToString("yyyyMMdd-HHmmss", System.Globalization.CultureInfo.InvariantCulture);

  /// <summary>When the schedule looks again; MinValue = at the next pump. Only the background pump touches it.</summary>
  private DateTime _snapshotScheduleCheckUtc = DateTime.MinValue;

  /// <summary>The interval the check above was computed for, so a reloaded schedule is honoured at once.</summary>
  private TimeSpan _snapshotScheduleInterval;

  /// <summary>How long a refused scheduled snapshot waits before it is tried again, at most.</summary>
  private static readonly TimeSpan _SCHEDULE_RETRY = TimeSpan.FromHours(1);

  /// <summary>
  /// Takes the scheduled snapshot when one is due (<c>snapshots.schedule</c>), and drops the oldest
  /// scheduled snapshots beyond the kept count. True when a snapshot was taken. Driven by the
  /// background pump, so it answers "not due" from memory and looks at the store only when it is.
  ///
  /// Due is measured from the newest SCHEDULED snapshot the store holds that is not dated in the
  /// future — so a remount does not take an extra one, and a clock stepped backwards does not stop the
  /// schedule until it catches up. A snapshot the reserve policy refuses is logged and tried again
  /// after the interval or an hour, whichever is sooner; it never fails the pump.
  /// </summary>
  public bool RunSnapshotSchedule() {
    if (this._mountOptions == null || this.IsReadOnly)
      return false;

    var interval = this._ScheduleInterval();
    if (interval != this._snapshotScheduleInterval) {
      this._snapshotScheduleInterval = interval;
      this._snapshotScheduleCheckUtc = DateTime.MinValue; // a changed schedule is looked at now
    }

    if (interval <= TimeSpan.Zero)
      return false;

    var now = this._clock();
    if (now < this._snapshotScheduleCheckUtc)
      return false;

    var last = this._snapshots.List()
      .Where(s => s.Name.StartsWith(ScheduledSnapshotPrefix, StringComparison.OrdinalIgnoreCase) && s.CreatedUtc <= now)
      .Select(s => (DateTime?)s.CreatedUtc)
      .Max();
    if (last is { } previous && now - previous < interval) {
      this._snapshotScheduleCheckUtc = previous + interval;
      return false;
    }

    try {
      var taken = this.TakeSnapshot(ScheduledSnapshotName(now));
      DriveBender.Logger($" - Scheduled snapshot '{taken.Name}' taken");
    } catch (PoolFsException e) {
      DriveBender.Logger($"[Warning]The scheduled snapshot was not taken: {e.Message}");
      this._snapshotScheduleCheckUtc = now + (interval < _SCHEDULE_RETRY ? interval : _SCHEDULE_RETRY);
      return false;
    }

    this._snapshotScheduleCheckUtc = now + interval;
    this._PruneScheduledSnapshots();
    return true;
  }

  private TimeSpan _ScheduleInterval() {
    try {
      var interval = this._config.Snapshots?.Schedule?.Interval ?? TimeSpan.Zero;
      return interval <= TimeSpan.Zero ? TimeSpan.Zero
        : interval < SnapshotScheduleConfig.MinimumInterval ? SnapshotScheduleConfig.MinimumInterval
        : interval;
    } catch (ManifestException) {
      return TimeSpan.Zero; // a mount validates its config; an unvalidated one with a bad interval schedules nothing
    }
  }

  /// <summary>Deletes the oldest scheduled snapshots beyond <c>snapshots.schedule.keep</c>; hand-taken ones are never touched.</summary>
  private void _PruneScheduledSnapshots() {
    var keep = Math.Max(1, this._config.Snapshots?.Schedule?.Keep ?? 7);
    var scheduled = this._snapshots.List()
      .Where(s => s.Name.StartsWith(ScheduledSnapshotPrefix, StringComparison.OrdinalIgnoreCase))
      .OrderBy(s => s.CreatedUtc)
      .ToList();

    foreach (var expired in scheduled.Take(Math.Max(0, scheduled.Count - keep))) {
      DriveBender.Logger($" - Scheduled snapshot '{expired.Name}' dropped: {keep} are kept");
      this._snapshots.Delete(expired.Id);
      this._Notice(Changes.ChangeKind.SnapshotDeleted, expired.Name, 1);
    }

    if (scheduled.Count > keep)
      this._RebuildPinned();
  }

  /// <summary>Forgets a snapshot and releases whatever only it was holding.</summary>
  public int DeleteSnapshot(Guid id) {
    this._RequireWritable();
    var name = this._snapshots.List().FirstOrDefault(s => s.Id == id)?.Name;
    var released = this._snapshots.Delete(id);
    this._RebuildPinned();
    if (name != null)
      this._Notice(Changes.ChangeKind.SnapshotDeleted, name, 1);
    return released;
  }

  /// <summary>
  /// Keeps the version store inside the reserve, dropping the oldest snapshots until it fits.
  ///
  /// Enforced BEFORE the aside that would grow the store rather than after, because "after" means a
  /// pool can always be pushed one file past its ceiling — and the file that does it is arbitrarily
  /// large. Checked only when there is at least one snapshot, so a pool that does not use the
  /// feature never pays for it.
  ///
  /// Dropping the oldest is the default because the alternative — refusing to take new snapshots —
  /// turns the feature off without saying so. Both are the operator's to choose.
  /// </summary>
  private void _EnforceSnapshotReserve() {
    var configured = this._config.Snapshots;
    var reserve = SizeSpec.Parse(configured?.Reserve ?? "10%").ResolveBytes(this.StatFs().BytesTotal);
    if (reserve <= 0)
      return;

    var policy = configured?.OnReserveFull ?? SnapshotReservePolicy.DropOldest;
    if (policy == SnapshotReservePolicy.Refuse)
      return; // nothing is dropped; Take refuses instead, where the caller can be told

    // oldest first, because the promise this keeps is that RECENT history is available
    foreach (var snapshot in this._snapshots.List()) {
      if (this._snapshots.StoreBytes() <= reserve)
        return;

      if (this._snapshots.List().Count <= 1)
        return; // never drop the only snapshot to satisfy a ceiling — that is not a policy, it is a no-op feature

      DriveBender.Logger(
        $"[Warning]Snapshot store is over its {reserve:N0}-byte reserve — dropping '{snapshot.Name}' "
        + $"({snapshot.CreatedUtc:u}), the oldest");
      this._snapshots.Delete(snapshot.Id);
      this._Notice(Changes.ChangeKind.SnapshotDeleted, snapshot.Name, 1);
    }
  }

  /// <summary>
  /// Everything a snapshot recorded, with where each path's content actually lives now.
  ///
  /// <c>Preserved</c> distinguishes the two: a path whose content had to be set aside, and one that
  /// nothing has touched since — for which the live file IS the snapshot's content and no copy of it
  /// exists or is needed. Presenting those identically would make a snapshot of an idle pool look
  /// empty.
  /// </summary>
  public IReadOnlyList<(string Path, bool Preserved, long Length)> BrowseSnapshot(Guid id) {
    this._RequireMounted();
    var snapshot = this._snapshots.List().FirstOrDefault(s => s.Id == id)
                   ?? throw new PoolFsException(PoolFsError.NotFound, $"No snapshot {id:D}");

    var listed = new List<(string, bool, long)>();
    foreach (var path in this._snapshots.PathsIn(id).OrderBy(p => p, PoolPaths.PathComparer)) {
      if (this._snapshots.Resolve(id, path) is { } version) {
        listed.Add((path, true, version.member.Stat(version.versionPath, false)?.Length ?? 0));
        continue;
      }

      if (this._placement.ResolveCopies(this._DataName(path)).Count == 0)
        continue; // deleted, and its version already released with the snapshot that held it

      // Listed either way, because the snapshot really did hold this path and hiding that would be
      // its own kind of lie — but a live file that has CHANGED since is not the snapshot's content,
      // so its size is not reported as though it were. Opening it says why, at length.
      listed.Add(this._LiveFileIsStillAsOf(path, snapshot.CreatedUtc)
        ? (path, false, this._StatUncached(path)?.Length ?? 0)
        : (path, false, 0L));
    }

    return listed;
  }

  /// <summary>
  /// Whether the LIVE file at a path is still, provably, what a snapshot saw.
  ///
  /// A snapshot copies nothing when it is taken, so most of what it holds is the live file itself —
  /// and reading through to that file is what makes a snapshot of an idle pool free. The danger is
  /// the same fallback reached for the wrong reason: if a version WAS set aside and has since been
  /// lost — a disk pulled, a sidecar deleted, somebody tidying the hidden folder — then falling
  /// through hands back TODAY's content under the snapshot's name. No error, no way for the caller
  /// to tell, and a restore driven off it overwrites the good copy with the newer one. That is worse
  /// than failing, because failing is detectable.
  ///
  /// The proof is the file's own modification time, which is durable, needs no extra bookkeeping and
  /// cannot be invalidated by damage to the snapshot store: a file not written since the snapshot
  /// was taken cannot have changed since the snapshot was taken. Anything newer has changed, so the
  /// live file is definitively NOT the snapshot's content and the missing version has to be
  /// reported rather than papered over.
  /// </summary>
  private bool _LiveFileIsStillAsOf(string normalized, DateTime takenUtc) {
    var meta = this._StatUncached(normalized);
    return meta is { } found && found.LastWriteTimeUtc <= takenUtc;
  }

  /// <summary>
  /// Where a path's content as of a snapshot actually lives, or an exception saying why it does not.
  /// The single door every snapshot read goes through, so the honesty rule cannot be forgotten at one
  /// of them.
  /// </summary>
  private (IVolumeIO member, string path, bool shadow) _ResolveSnapshotSource(SnapshotEntry snapshot, string normalized) {
    if (this._snapshots.Resolve(snapshot.Id, normalized) is { } version)
      return (version.member, version.versionPath, false);

    if (!this._snapshots.PathsIn(snapshot.Id).Contains(normalized, PoolPaths.PathComparer))
      throw new PoolFsException(PoolFsError.NotFound, $"Snapshot '{snapshot.Name}' does not contain '{normalized}'");

    var copies = this._placement.ResolveCopies(this._DataName(normalized));
    if (copies.Count == 0)
      throw new PoolFsException(PoolFsError.NotFound,
        $"'{normalized}' was in snapshot '{snapshot.Name}', but neither a preserved version nor the live file remains");

    if (!this._LiveFileIsStillAsOf(normalized, snapshot.CreatedUtc))
      throw new PoolFsException(PoolFsError.IoError,
        $"Snapshot '{snapshot.Name}' preserved '{normalized}', and that copy is not available — the "
        + "member holding it may be offline, or the store may have been altered. The live file has "
        + "changed since the snapshot was taken, so it is NOT what the snapshot holds and will not be "
        + "served in its place.");

    return (copies[0].Volume, this._DataName(normalized), copies[0].Shadow);
  }

  /// <summary>
  /// Opens a file as it was at a snapshot, read-only.
  ///
  /// Two sources, one contract: a preserved version, or the live file when nothing has touched it.
  /// The caller cannot tell which, and should not have to.
  /// </summary>
  public Stream OpenSnapshotFile(Guid id, string path) {
    this._RequireMounted();
    var normalized = PoolPaths.Normalize(path);
    var snapshot = this._snapshots.List().FirstOrDefault(s => s.Id == id)
                   ?? throw new PoolFsException(PoolFsError.NotFound, $"No snapshot {id:D}");

    var source = this._ResolveSnapshotSource(snapshot, normalized);
    return source.member.OpenRead(source.path, source.shadow);
  }

  /// <summary>
  /// Puts a file back as it was at a snapshot, over whatever is live now.
  ///
  /// The live file is not simply overwritten: it is first preserved for any OTHER snapshot that
  /// still points at it, by the same path every other write takes. Restoring an old version must not
  /// destroy a newer one that something else promised.
  /// </summary>
  public void RestoreFromSnapshot(Guid id, string path) {
    this._RequireWritable();
    var normalized = PoolPaths.Normalize(path);
    var snapshot = this._snapshots.List().FirstOrDefault(s => s.Id == id)
                   ?? throw new PoolFsException(PoolFsError.NotFound, $"No snapshot {id:D}");

    // A file untouched since the snapshot IS its content already (the resolver has just proved it,
    // or it would have thrown). Restoring it anyway set the live file aside and wrote it back byte
    // for byte: a full copy, and a version in the store identical to the file beside it.
    var located = this._ResolveSnapshotSource(snapshot, normalized);
    if (!located.path.StartsWith(PoolSnapshots.SnapshotPrefix + "/", PoolPaths.PathComparison)) {
      DriveBender.Logger($" - '{normalized}' is unchanged since snapshot {id:D}; nothing to restore");
      return;
    }

    using var source = located.member.OpenRead(located.path, located.shadow);
    var handle = this.Create(normalized, NodeKind.File, CreateFlags.Truncate);
    try {
      var buffer = new byte[WholeFilePublisher.CopyBufferSize];
      long offset = 0;
      for (int read; (read = source.Read(buffer, 0, buffer.Length)) > 0; offset += read)
        this.Write(handle, buffer.AsSpan(0, read), offset, WriteMode.Normal);
    } finally {
      this.Close(handle);
    }

    DriveBender.Logger($" - Restored '{normalized}' from snapshot {id:D}");
  }

  private void _RebuildPinned() {
    // Added to, never cleared first. Emptying the set and then walking every snapshot index and the
    // whole version store left every path unprotected for the length of that walk, and a write in
    // that window destroyed what a surviving snapshot still needed. A path that no longer needs
    // protecting costs one lookup at its next write, which drops it (see _PreserveIfPinned).
    foreach (var path in this._snapshots.PinnedPaths())
      this._pinned[path] = 0;
  }

  /// <summary>
  /// Preserves a file's current content for the snapshots that still point at it, before whatever
  /// is about to happen to it destroys it.
  ///
  /// <paramref name="wholeFileReplaced"/> is what decides the cost, and it is the difference the
  /// design turns on. When the caller is replacing the file outright — a truncate to nothing, a
  /// delete — the live file is RENAMED into the store and nothing is read or written. When it is
  /// modifying in place, the untouched bytes have to survive too, so the content is copied and the
  /// live file left where it is. The first case is what File.WriteAllBytes, every save-to-temp
  /// editor and every backup tool does; the second is what costs.
  /// </summary>
  private void _PreserveIfPinned(string normalized, bool wholeFileReplaced) {
    // ContainsKey alone: it reads without a lock, where IsEmpty on an EMPTY dictionary takes every
    // one of its locks — on the write path of a pool with no snapshots, that is every write
    if (!this._pinned.ContainsKey(normalized))
      return;

    this._snapshotTaking.EnterReadLock();
    try {
      this._PreserveIfPinnedHeld(normalized, wholeFileReplaced);
    } finally {
      this._snapshotTaking.ExitReadLock();
    }
  }

  private void _PreserveIfPinnedHeld(string normalized, bool wholeFileReplaced) {
    var pins = this._snapshots.SnapshotsNeeding(normalized);
    if (pins.Count == 0) {
      this._pinned.TryRemove(normalized, out _);
      return;
    }

    // The version is made from ONE copy, and under write-back a copy can be behind an acknowledged
    // write for the length of the defer window. The caller holds this path's write lease, so the owed
    // bytes are applied first and every copy is the file the pool acknowledged. Set aside unflushed,
    // the version missed that write — and a delete then discarded the owed bytes for good.
    this._FlushBeforeKeeping(normalized);

    var copies = this._placement.ResolveCopies(this._DataName(normalized));
    if (copies.Count == 0) {
      this._pinned.TryRemove(normalized, out _);
      return;
    }

    // One copy is preserved, not all of them: the store holds the CONTENT, and a second aside of
    // the same bytes on another member buys the snapshot nothing the first one has not already
    // bought it. Which copy is arbitrary; the first readable one keeps this cheap.
    var source = copies[0];
    if (wholeFileReplaced)
      this._snapshots.Aside(source.Volume, this._DataName(normalized), source.Shadow, pins);
    else {
      var versionPath = this._snapshots.AsideByCopy(source.Volume, this._DataName(normalized), source.Shadow, pins);
      DriveBender.Logger($" - Preserved '{normalized}' for {pins.Count} snapshot(s) by copy ({versionPath}) — an in-place modification cannot be preserved by rename");
    }

    this._pinned.TryRemove(normalized, out _);
    this._Invalidate(normalized);
    this._EnforceSnapshotReserve();
  }

  /// <summary>
  /// Applies the writes still owed to a file's lagging copies before one of its copies is kept aside —
  /// in the snapshot store or the recycle bin. The caller holds the path's write lease.
  ///
  /// A member refusing the owed bytes does not stop the operation that asked (a delete must not fail
  /// because a disk is full); the copy kept is then as current as that member allows, and it is said.
  /// </summary>
  private void _FlushBeforeKeeping(string normalized) {
    if (!this._writeBuffer.IsDirty(normalized))
      return;

    try {
      this._FlushPathLocked(normalized);
    } catch (PoolFsException e) {
      DriveBender.Logger($"[Warning]'{normalized}' still owes a copy acknowledged bytes ({e.Message}); the copy kept aside may be behind them");
    }
  }

  #endregion

  /// <summary>
  /// Throws exactly what a delete of this path would throw, without deleting anything.
  ///
  /// The Windows drivers do not remove a file where they are told to. WinFsp asks <c>CanDelete</c>
  /// and Dokan asks <c>DeleteFile</c>, both of which are validation only; the removal happens later,
  /// in <c>Cleanup</c>, where a driver callback must never let an exception escape and a failure can
  /// therefore only be logged. So a path the engine refuses to delete is reported to the application
  /// as a successful delete, and the file quietly stays — which is the one outcome worse than
  /// failing, because nothing downstream can tell.
  ///
  /// Validation has to answer the same question the operation does, so it asks the same code.
  /// </summary>
  public void RequireUnlinkable(string path) {
    this._RequireWritable();
    _RefuseWriteToSnapshotTree(PoolPaths.Normalize(path));
  }

  public void Unlink(string path) {
    this._RequireWritable();
    this._SettleClosed(PoolPaths.Normalize(path));
    using var namespaceHold = this._EnterNamespaceShared(); // before any lease: a folder rename must not move the path mid-operation
    var normalized = PoolPaths.Normalize(path);
    _RefuseWriteToSnapshotTree(normalized);

    // exclusive for the whole delete: a background flush/heal must not be mid-way through
    // rewriting copies we are about to remove, and a reader must not observe a half-deleted set
    using var lease = this._handles.AcquireWrite(normalized);
    this._writeWatch.Changed(normalized); // under the lease: a copy committing after this sees it
    this._CloseWriteSession(normalized); // nothing left to reconcile once the file is gone
    var recordedAs = this._asideNames.TryRemove(normalized, out var original) ? original : null; // taken on every path out, binned or not

    // A file its writer has CLOSED but whose publish is still pending (the performance policy
    // publishes striped files in the background) was saved as far as anybody could tell. With the
    // recycle bin on it is published first, so the delete below bins it like any other file; it used
    // to take the branch that follows, which drops it as a file that never existed.
    var effective = ConfigResolver.ResolveForFolder(this._config, PoolPaths.GetParent(normalized));
    var binned = effective.Trash?.Enabled == true;
    if (binned && this._staging.ContainsKey(normalized) && !this._handles.IsOpen(normalized))
      this._PublishStagedLocked(normalized);

    // deleting a file that never finished writing: drop its temps — it never existed (FR-STAGED-WRITE).
    // An overwrite's replacement is dropped the same way, but the file it was replacing DID exist, and
    // the delete goes on to remove that.
    var replacing = this._overwrites.ContainsKey(normalized);
    if (this._DiscardStagedLocked(normalized) && !replacing) {
      this._shadow.Remove(normalized);
      this._handles.DetachDeleted(normalized); // handles still open on the deleted file must never reach a new one at this name
      return;
    }

    this._SettleMissedLocked(normalized); // a stale copy left under the name would bring the file back
    var copies = this._placement.ResolveCopies(normalized);
    if (copies.Count == 0)
      throw new PoolFsException(PoolFsError.NotFound, $"File not found: {path}");

    // one that could not be set aside goes with the file: the bin, and a file kept for its open
    // handles, only take the current copies
    foreach (var stale in this._StaleCopiesLeft(normalized, copies))
      try {
        stale.Volume.Delete(normalized, stale.Shadow);
      } catch (PoolFsException e) {
        this._tombstones.Record(JournalOp.Delete, normalized, null, [stale.Volume.MemberId]);
        DriveBender.Logger($"[Warning]The stale copy of '{normalized}' on '{stale.Volume.DisplayName}' could not be removed — recorded for replay: {e.Message}");
      }

    // a snapshot that named this path keeps the content: the live file is renamed into the store
    // before the delete takes the rest (docs/Snapshots.md). With the bin on and a single copy, that
    // rename would take the only copy and leave the bin nothing, so the file then lives only as long
    // as the snapshot — and a pruned snapshot took a deleted file the bin promised to keep for days.
    // The snapshot gets its own copy instead, and the file itself goes on to the bin.
    this._PreserveIfPinned(normalized, wholeFileReplaced: !(binned && copies.Count == 1));
    copies = this._placement.ResolveCopies(normalized);
    if (copies.Count == 0) {
      // the only copy was the one just preserved — the delete has nothing left to do
      this._shadow.Remove(normalized);
      this._handles.DetachDeleted(normalized); // handles still open on the deleted file must never reach a new one at this name
      return;
    }

    // too large for the bin, or the disk too short of room for it: the delete is final (logged)
    if (binned && this._BinRefuses(normalized, copies, replaced: false) is { } why) {
      this._NoteSkippedBin(normalized, why, replaced: false);
      binned = false;
    }

    // The bin keeps ONE copy (dropDuplicatesInTrash), and a copy can be behind an acknowledged write
    // for the length of the write-back window. The owed bytes are applied before a copy is binned —
    // discarded with the delete instead, the file restored later was one the pool never held.
    if (binned)
      this._FlushBeforeKeeping(normalized);

    // pending buffered mutations are moot once the file dies; their intents complete with the delete
    var discarded = this._writeBuffer.Drain(normalized);

    // offline members keep their stale copies — record what they missed so no ghost resurrects
    this._RecordTombstoneForOffline(JournalOp.Delete, normalized);

    // POSIX: a delete removes the NAME. A handle the application still holds keeps the file, and goes
    // on reading and writing it until it closes; on Linux that is what replacing a file someone is
    // reading does all the time. Refusing those handles reached the application as "access denied"
    // in the middle of an ordinary replace. They follow the file instead: into the bin, or to a hidden
    // name beside it that their last close removes. Either way the name is free for a new file that
    // the old handles never reach.
    var stillOpen = this._handles.IsOpen(normalized);

    if (binned) {
      // recoverable delete: all copies move to the hidden pool trash instead of dying (FR-TRASH)
      var kept = this._trash.MoveToTrash(normalized, copies, effective.Trash.DropDuplicatesInTrash ?? true,
        recordedAs);
      this._InvalidateChecksums(normalized);
      if (discarded != null)
        foreach (var staleSequence in discarded.Value.journalSequences)
          this._journal.Complete(staleSequence, JournalOp.Write);

      this._Invalidate(normalized);
      this._shadow.Remove(normalized);
      if (stillOpen && kept != null) {
        this._handles.RenamePath(normalized, kept); // the open handles read on from the bin entry
        this._Invalidate(kept);
      } else
        this._handles.DetachDeleted(normalized); // handles still open on the deleted file must never reach a new one at this name
      return;
    }

    if (stillOpen) {
      this._RemoveNameKeepingOpenFile(normalized, copies, discarded?.journalSequences);
      return;
    }

    var sequence = this._journal.LogIntent(JournalOp.Delete, normalized);

    // Every primary and shadow copy goes — no orphans remain (FR-DELETE). A member that fails
    // DURING the delete is tombstoned rather than skipped: _RecordTombstoneForOffline above only
    // covers members already offline when the delete started, so a member that dropped out a
    // moment later would keep its copy and resurrect the file on its return (SAFE-OFFLINE).
    var missed = new List<Guid>();
    var deletedSomewhere = false;
    var attempted = 0;
    foreach (var member in this._Online.ToArray()) {
      ++attempted;
      try {
        foreach (var shadow in new[] { false, true })
          if (member.FileExists(normalized, shadow)) {
            member.Delete(normalized, shadow);
            deletedSomewhere = true;
          }
      } catch (PoolFsException) {
        missed.Add(member.MemberId);
      }
    }

    // nothing at all could be removed: this is a failed delete, not a degraded one
    if (attempted > 0 && !deletedSomewhere && missed.Count == attempted)
      throw new PoolFsException(PoolFsError.IoError, $"No member could delete '{normalized}'");

    if (missed.Count > 0) {
      this._tombstones.Record(JournalOp.Delete, normalized, null, [.. missed]);
      DriveBender.Logger($"[Warning]'{normalized}' could not be removed on {missed.Count} member(s) — recorded for replay when they return, so it cannot resurrect");
    }

    this._journal.Complete(sequence, JournalOp.Delete);
    this._InvalidateChecksums(normalized);
    if (discarded != null)
      foreach (var staleSequence in discarded.Value.journalSequences)
        this._journal.Complete(staleSequence, JournalOp.Write);

    this._Invalidate(normalized);
    this._shadow.Remove(normalized);
    this._handles.DetachDeleted(normalized); // handles still open on the deleted file must never reach a new one at this name
  }

  /// <summary>
  /// Drops a file that never finished writing — its temps, its stripe helpers, its buffered blocks and
  /// its open intents — as though it had never existed; false when the path is not being written.
  /// Deleting such a file, and renaming another over it, both end it this way. The caller holds the
  /// path's write lease.
  /// </summary>
  private bool _DiscardStagedLocked(string normalized) {
    if (!this._staging.TryRemove(normalized, out var createSequence))
      return false;

    this._overwrites.TryRemove(normalized, out _);
    this._failedRanges.TryRemove(normalized, out _);
    this._completedStripes.TryRemove(normalized, out _);
    if (this._stripes.TryRemove(normalized, out var stripe))
      foreach (var helper in stripe.CreatedHelpers())
        try {
          helper.Volume.Delete(helper.Path, helper.Shadow);
        } catch (PoolFsException) {
          // swept on the next mount
        }

    var stagedName = _StagedNameOf(normalized);
    var discardedStaged = this._writeBuffer.Drain(normalized); // buffered blocks are moot
    foreach (var member in this._Online)
    foreach (var shadow in new[] { false, true })
      if (member.FileExists(stagedName, shadow))
        member.Delete(stagedName, shadow);

    // complete the Create intent AND every owed-write intent the buffer held — otherwise they
    // linger open forever and are replayed (noisily) at every subsequent mount
    this._journal.Complete(createSequence, JournalOp.Create);
    if (discardedStaged != null)
      foreach (var staleSequence in discardedStaged.Value.journalSequences)
        this._journal.Complete(staleSequence, JournalOp.Write);

    this._InvalidateChecksums(stagedName);
    this._Invalidate(stagedName);
    this._Invalidate(normalized);
    return true;
  }

  public void MakeDir(string path) {
    this._RequireWritable();
    using var namespaceHold = this._EnterNamespaceShared(); // before any lease: a folder rename must not move the path mid-operation
    var normalized = PoolPaths.Normalize(path);
    _RefuseWriteToSnapshotTree(normalized);
    _RefuseReservedName(normalized);
    if (normalized.Length == 0)
      throw new PoolFsException(PoolFsError.Exists, "The pool root always exists");

    if (!this._ParentExists(normalized))
      throw new PoolFsException(PoolFsError.NotFound, $"Parent folder not found: {path}");

    if (this._Online.Any(m => m.FolderExists(normalized, false)) || this._placement.ResolveCopies(normalized).Count > 0)
      throw new PoolFsException(PoolFsError.Exists, $"Path already exists: {path}");

    var target = this._placement.ChoosePrimaryTarget(0)
                 ?? throw new PoolFsException(PoolFsError.NoSpace, "No pool member can take the new folder");

    var sequence = this._journal.LogIntent(JournalOp.MakeDir, normalized, memberId: target.MemberId);
    target.EnsureFolder(normalized, false);
    if (this._placement.DuplicationLevelFor(normalized) >= 2)
      target.EnsureFolder(normalized, true); // enable the duplication container

    this._journal.Complete(sequence, JournalOp.MakeDir);
    this._Invalidate(normalized);
    this._shadow.Record(normalized, new(NodeKind.Directory, 0, this._clock()));
  }

  public void RemoveDir(string path) {
    this._RequireWritable();
    using var namespaceHold = this._EnterNamespaceShared(); // before any lease: a folder rename must not move the path mid-operation
    var normalized = PoolPaths.Normalize(path);
    _RefuseWriteToSnapshotTree(normalized);
    if (normalized.Length == 0)
      throw new PoolFsException(PoolFsError.AccessDenied, "The pool root cannot be removed");

    if (this.ReadDirectory(normalized).Count > 0)
      throw new PoolFsException(PoolFsError.NotEmpty, $"Folder is not empty: {path}");

    this._RecordTombstoneForOffline(JournalOp.RemoveDir, normalized);
    var sequence = this._journal.LogIntent(JournalOp.RemoveDir, normalized);
    foreach (var member in this._Online) {
      if (member.FolderExists(normalized, true))
        member.DeleteFolder(normalized, true);
      if (member.FolderExists(normalized, false))
        member.DeleteFolder(normalized, false);
    }

    this._journal.Complete(sequence, JournalOp.RemoveDir);
    this._Invalidate(normalized);
    this._shadow.Remove(normalized);
  }

  private void _Invalidate(string normalized) {
    this._placement.Invalidate(normalized);
    this._cache.InvalidatePath(this._poolId, normalized);
    this._readVerifier.Forget(normalized);
  }

  /// <summary>Opens the edit-session intent for a file if none is open — durably, before the write it covers.</summary>
  private void _OpenWriteSession(string dataPath) {
    if (this._writeSessions.ContainsKey(dataPath))
      return;

    // callers hold the path's write lease, so two writers cannot both open one for the same file
    this._writeSessions[dataPath] = this._journal.LogIntent(JournalOp.Write, dataPath);
  }

  /// <summary>Completes a file's edit session: every write it covered is on every copy by now.</summary>
  private void _CloseWriteSession(string dataPath) {
    if (this._writeSessions.TryRemove(dataPath, out var sequence))
      this._journal.Complete(sequence, JournalOp.Write);
  }

  /// <summary>A write changed a file: its checksums are stale, and so is anything a read check concluded.</summary>
  private void _InvalidateChecksums(string normalized) {
    this._integrity.InvalidateFile(normalized);
    this._blocks.Changed(normalized);
    this._readVerifier.Forget(normalized);
  }

  /// <summary>
  /// Repairs a file a read check found damaged, exactly as a scrub would — under the file's write
  /// lease, so it cannot rewrite a copy under a writer's feet. A file the write buffer owns right now
  /// is left alone: its recorded checksums are stale anyway, and the scrub will see it later.
  /// </summary>
  private void _RepairAfterReadCheck(string normalized) {
    using var namespaceHold = this._EnterNamespaceShared(); // it rewrites copies under the path, as the healer does
    using var lease = this._handles.AcquireWrite(normalized);
    if (this._writeBuffer.IsDirty(normalized))
      return;

    var issues = this._integrity.ScrubFile(normalized, this._Invalidate);
    foreach (var issue in issues)
      this._activity.Publish(ActivityKind.Scrub, issue.Path, reason: $"{issue.Kind}: {issue.Message}");
    this._NoticeIssues(issues);
  }

  /// <summary>
  /// What a repairing scrub holds while it works on one file: the namespace gate and the file's
  /// write lease, as the read-check repair above and the healer take them. Null — skip the file this
  /// pass — while an application has it open for writing, it is still a staged temp, or a copy is
  /// still owed bytes: its copies differ for a reason the scrub cannot see, and "repairing" them
  /// would put one copy's state over the other's.
  /// </summary>
  private IDisposable? _HoldForScrub(string normalized) {
    var gate = this._EnterNamespaceShared();
    IDisposable? lease = null;
    try {
      lease = this._handles.AcquireWrite(normalized);
      if (this._staging.ContainsKey(normalized) || this._writeBuffer.IsDirty(normalized) || this._handles.IsOpenForWrite(normalized)) {
        lease.Dispose();
        gate.Dispose();
        return null;
      }

      // a copy known to have missed a write is no candidate for "newest wins", however new it looks
      if (!this._SettleMissedLocked(normalized, replace: true)) {
        lease.Dispose();
        gate.Dispose();
        return null;
      }

      // whatever the pass rewrote is dropped from the caches before the file is let go, whichever
      // caller ran the scrub — the health service's pass hands no invalidation callback of its own
      var held = new _ScrubHold(lease, gate, () => this._Invalidate(normalized));
      lease = null;
      return held;
    } catch {
      lease?.Dispose();
      gate.Dispose();
      throw;
    }
  }

  private sealed class _ScrubHold(IDisposable lease, IDisposable gate, Action invalidate) : IDisposable {
    public void Dispose() {
      try {
        invalidate();
      } finally {
        lease.Dispose();
        gate.Dispose();
      }
    }
  }

  /// <summary>
  /// Repairs damaged shards found by a read, in the background, under the path's write lease. The
  /// damage is checked again there — a read can race a write, and only damage that is still there
  /// once nothing can change the file is repaired. The correct bytes come from a copy whose own
  /// index vouches for them at that range, or from parity; nothing the index does not vouch for is
  /// ever written.
  /// </summary>
  private void _QueueShardRepair(string path, List<(PhysicalCopy Copy, IReadOnlyList<(int Stripe, int Shard)> Shards)> damaged) {
    var found = damaged.Select(d => d.Copy).ToArray();
    Interlocked.Increment(ref this._repairsInFlight);
    ThreadPool.QueueUserWorkItem(_ => {
      try {
        this._Notice(Changes.ChangeKind.Repaired, path, this.RepairBlocks(path, found) > 0 ? 1 : 0);
      } catch (Exception e) {
        DriveBender.Logger($"[Warning]Repairing damaged shards of '{path}' did not complete: {e.Message}; the scrub will retry it");
      } finally {
        Interlocked.Decrement(ref this._repairsInFlight);
      }
    });
  }

  /// <summary>
  /// Checks every shard of a file's copies (or of <paramref name="only"/> those) against their block
  /// indexes and repairs what is damaged, under the path's write lease. Returns how many shards were
  /// repaired. A file without indexes, or one in motion, is left alone.
  /// </summary>
  public int RepairBlocks(string path, IReadOnlyCollection<PhysicalCopy>? only = null) {
    var normalized = PoolPaths.Normalize(path);
    using var namespaceHold = this._EnterNamespaceShared();
    using var lease = this._handles.AcquireWrite(normalized);
    if (this._staging.ContainsKey(normalized) || this._writeBuffer.IsDirty(normalized))
      return 0; // in motion: the write path owns it now

    var copies = this._placement.ResolveCopies(normalized);
    var total = 0;
    foreach (var copy in copies) {
      // every stripe again, from this copy, now that nothing can change it
      if (only != null && !only.Contains(copy) || this._DamagedShards(copy, normalized) is not { Count: > 0 } stillBad)
        continue;

      if (!this.IsMounted)
        return total; // an unmounted engine no longer owns the members

      var repaired = this._blocks.RepairShards(copy, normalized, stillBad, (offset, count) => this._CorrectBytes(normalized, copies, copy, offset, count));
      if (repaired > 0) {
        this._writeWatch.Bump(normalized); // a job that read the copy before this repair must not commit what it read
        this._Invalidate(normalized);
        DriveBender.Logger($" - Repaired {repaired} damaged shard(s) of '{normalized}' on '{copy.Volume.DisplayName}'");
        this._activity.Publish(ActivityKind.Recovery, normalized, toMember: copy.Volume.DisplayName, reason: $"{repaired} damaged shard(s) repaired");
      }

      total += repaired;
    }

    return total;
  }

  /// <summary>Reads a whole copy and compares it with its block index; null when it has none.</summary>
  private List<(int Stripe, int Shard)>? _DamagedShards(PhysicalCopy copy, string normalized) {
    if (copy.Volume.Stat(normalized, copy.Shadow) is not { } meta || this._blocks.IndexFor(copy, normalized, meta) is not { } index)
      return null;

    var damaged = new List<(int Stripe, int Shard)>();
    using var stream = copy.Volume.OpenRead(normalized, copy.Shadow);
    for (var stripe = 0; stripe < index.StripeCount; ++stripe) {
      var length = BlockIndex.StripeLength(index.Length, stripe);
      var bytes = new byte[length];
      stream.Seek(BlockIndex.StripeStart(stripe), SeekOrigin.Begin);
      var read = 0;
      while (read < length && stream.Read(bytes, read, length - read) is var got and > 0)
        read += got;
      damaged.AddRange(this._blocks.Check(copy, normalized, BlockIndex.StripeStart(stripe), bytes.AsSpan(0, read)));
    }

    return damaged;
  }

  /// <summary>The correct bytes of a range: from another copy that its own index vouches for there, else from parity.</summary>
  private byte[]? _CorrectBytes(string path, IReadOnlyList<PhysicalCopy> copies, PhysicalCopy damagedCopy, long offset, int count) {
    foreach (var other in copies) {
      if (other == damagedCopy)
        continue;

      try {
        using var stream = other.Volume.OpenRead(path, other.Shadow);
        stream.Seek(offset, SeekOrigin.Begin);
        var bytes = new byte[count];
        var read = 0;
        while (read < count && stream.Read(bytes, read, count - read) is var got and > 0)
          read += got;
        if (read == count && this._blocks.Check(other, path, offset, bytes).Count == 0
            && other.Volume.Stat(path, other.Shadow) is { } meta && this._blocks.IndexFor(other, path, meta) != null)
          return bytes;
      } catch (PoolFsException) {
        // try the next one
      }
    }

    return this._blocks.Rebuild(copies, path, offset, count);
  }

  /// <summary>Counters for the block layer: shards checked on read, shards repaired, files waiting for an index.</summary>
  public (long Checked, long Repaired, int Queued) BlockIntegrityStats => (this._blocks.ShardsChecked, this._blocks.ShardsRepaired, this._blocks.Queued);

  /// <summary>Queues every file of a useful size that has no current index (the scrub calls this).</summary>
  public void IndexAllFiles() {
    foreach (var path in this._AllLogicalFiles())
      this._blocks.Enqueue(path);
  }

  /// <summary>Waits until no file is waiting for an index; false on timeout.</summary>
  public bool WaitForIndexing(TimeSpan timeout) {
    var deadline = DateTime.UtcNow + timeout;
    while (this._blocks.Queued > 0 || Volatile.Read(ref this._indexing) > 0) {
      if (DateTime.UtcNow >= deadline)
        return false;
      Thread.Sleep(10);
    }

    return true;
  }

  private int _indexing;

  /// <summary>Repairs queued by reads and not finished yet; the unmount waits for them.</summary>
  private int _repairsInFlight;

  private void _StartIndexer() {
    if (this._indexer != null || this.IsReadOnly || this._blocks.MinFileBytes == long.MaxValue)
      return;

    this._indexerStopping = false;
    this._indexer = new Thread(this._RunIndexer) { IsBackground = true, Name = "pool-index", Priority = ThreadPriority.BelowNormal };
    this._indexer.Start();
  }

  private void _StopIndexer() {
    var worker = this._indexer;
    if (worker == null)
      return;

    this._indexerStopping = true;
    this._indexSignal.Release();
    worker.Join();
    this._indexer = null;
  }

  private void _RunIndexer() {
    // files not settled yet when their turn came — written to, owed bytes, still staged — go round
    // again a few seconds later rather than waiting for the next read or scrub to notice them
    var later = new List<string>();
    var retryAt = DateTime.UtcNow;
    while (!this._indexerStopping) {
      if (later.Count > 0 && DateTime.UtcNow >= retryAt) {
        foreach (var waiting in later)
          this._blocks.Enqueue(waiting);
        later.Clear();
      }

      if (!this._blocks.TryDequeue(out var path)) {
        this._indexSignal.Wait(later.Count > 0 ? TimeSpan.FromSeconds(2) : TimeSpan.FromSeconds(5));
        continue;
      }

      Interlocked.Increment(ref this._indexing);
      try {
        if (!this.IndexFile(path)) {
          if (later.Count == 0)
            retryAt = DateTime.UtcNow + TimeSpan.FromSeconds(3);
          later.Add(path);
        }
      } catch (OperationCanceledException) {
        // shutting down: the file is indexed on a later mount
      } catch (Exception e) {
        DriveBender.Logger($"[Warning]Could not index '{path}': {e.Message}");
      } finally {
        Interlocked.Decrement(ref this._indexing);
      }
    }
  }

  /// <summary>
  /// Indexes one file: every copy is read without holding the file — watched instead, like the
  /// healer — and the indexes are committed under its write lease only if nothing changed meanwhile.
  /// </summary>
  /// <returns>False when the file is not settled yet (still written, staged, or owed bytes) and should be tried again later.</returns>
  public bool IndexFile(string path) {
    var normalized = PoolPaths.Normalize(path);
    if (this._staging.ContainsKey(normalized) || this._writeBuffer.IsDirty(normalized) || this._handles.IsOpenForWrite(normalized))
      return false;

    var copies = this._placement.ResolveCopies(normalized);
    if (copies.Count == 0)
      return true; // gone

    // The pool's own copying comes first. A file the healer or the drainer is copying, or one still
    // short of its copies, is about to get a copy the index would not cover — and reading it now
    // would take the throttled member's bandwidth from the very copy that restores its protection.
    // Measured: a heal under a member limit ran past the time its abandoned temp should have been
    // cleaned up, because the indexer was reading the same file through the same limit.
    var wanted = Math.Min(this._placement.DuplicationLevelFor(PoolPaths.GetParent(normalized)), this._Online.Count());
    if (this._writeWatch.IsWatched(normalized) || copies.Count < wanted)
      return false;

    var watch = this._writeWatch.Begin(normalized);
    try {
      // a heal or a drain that starts on this file while it is read takes precedence: the build stops
      // at its next chunk, and the file is indexed again once that copy is done (the watch beyond ours)
      List<(PhysicalCopy Copy, BlockIndex Index)>? built;
      try {
        built = this._blocks.Build(normalized, copies,
          (copy, meta) => this._integrity.TrustedBaseline(copy.Volume, normalized, copy.Shadow, meta)?.Hash,
          () => this._writeWatch.Watchers(normalized) > 1);
      } catch (OperationCanceledException) when (!this._indexerStopping) {
        return false;
      }
      if (built == null)
        return true; // copies that disagree, or too small: the scrub settles the first

      using var namespaceHold = this._EnterNamespaceShared();
      using var lease = this._handles.AcquireWrite(normalized);
      if (this._writeWatch.Changed(normalized, watch) || this._staging.ContainsKey(normalized) || this._writeBuffer.IsDirty(normalized))
        return false; // it changed while it was read

      // A copy that already has a current index keeps it. Its content contradicting that index means
      // the copy changed while its size and time did not — rot — and an index rebuilt now would take
      // the rot for the content and throw away the parity that can still repair it.
      var fresh = new List<(PhysicalCopy Copy, BlockIndex Index)>();
      foreach (var (copy, index) in built) {
        var current = copy.Volume.Stat(normalized, copy.Shadow) is { } meta ? this._blocks.IndexFor(copy, normalized, meta) : null;
        if (current == null)
          fresh.Add((copy, index));
        else if (!current.SameContentAs(index)) {
          lease.Dispose();
          namespaceHold.Dispose();
          this.RepairBlocks(normalized);
          return true;
        }
      }

      if (fresh.Count > 0)
        this._blocks.Commit(normalized, fresh);
      return true;
    } finally {
      this._writeWatch.End(normalized);
    }
  }

  /// <summary>How many copies read checks have hashed so far — their whole added cost.</summary>
  public long ReadVerificationHashes => this._readVerifier.Hashes;

  /// <summary>Waits for queued read checks and the repairs they triggered; false on timeout.</summary>
  public bool WaitForReadVerifications(TimeSpan timeout) => this._readVerifier.WaitIdle(timeout);

  /// <summary>
  /// <see cref="ReadVerification.Before"/>: the copies this handle may read from, checked once per
  /// handle. Re-checked if none of them still holds the file (a heal or rebalance moved it).
  /// </summary>
  private IReadOnlyList<PhysicalCopy> _CheckedCopies(FileState file, NodeHandle handle, string path, IReadOnlyList<PhysicalCopy> copies) {
    if (file.ReadChecks.TryGetValue(handle.Value, out var allowed) && allowed != null) {
      var serving = copies.Where(c => allowed.Contains((c.Volume.MemberId, c.Shadow))).ToArray();
      if (serving.Length > 0)
        return serving;
    }

    var selected = this._readVerifier.SelectForRead(path, copies);
    file.ReadChecks[handle.Value] = [.. selected.Select(c => (c.Volume.MemberId, c.Shadow))];
    return selected;
  }

  /// <summary>
  /// Records a namespace change for every member that is offline right now (SAFE-OFFLINE):
  /// without it, a returning member would resurrect deleted/renamed files into the pool.
  /// Called BEFORE the mutation so a crash in between merely replays a no-op.
  /// </summary>
  private void _RecordTombstoneForOffline(JournalOp op, string path, string? targetPath = null) {
    var offline = this._members.Where(m => !m.Io.IsOnline).Select(m => m.Io.MemberId).ToArray();
    if (offline.Length > 0)
      this._tombstones.Record(op, path, targetPath, offline);
  }

  #endregion

  #region data

  public NodeHandle Open(string path, AccessMode mode, ShareMode share) {
    this._RequireMounted();
    if ((mode & AccessMode.Write) != 0)
      this._RequireWritable();

    var normalized = PoolPaths.Normalize(path);
    if (_IsSnapshotTree(normalized)) {
      if ((mode & AccessMode.Write) != 0)
        _RefuseWriteToSnapshotTree(normalized);

      return this._OpenSnapshotTreeFile(normalized);
    }

    this._SettleClosed(normalized);

    // A publish takes the file off the staging list before it renames the temp on each member, so
    // for that instant neither name resolves. Asked again under the path's lease — which waits for
    // the publish holding it — before "not found" is believed: with closes published in the
    // background, a file the application has just written was otherwise reported missing.
    if (this._placement.ResolveCopies(this._DataName(normalized)).Count == 0)
      using (this._handles.AcquireRead(normalized))
        if (this._placement.ResolveCopies(this._DataName(normalized)).Count == 0)
          throw new PoolFsException(PoolFsError.NotFound, $"File not found: {path}");

    // Opened for writing with no promise about how much of it will be rewritten, so the content is
    // preserved by copy. A caller that goes on to truncate has already been given the cheap path by
    // SetLength; this is the conservative case, and being conservative here is the difference
    // between a snapshot and a suggestion.
    //
    // Under the path's write lease, like every other preserve: the version is a copy of the file, and
    // a writer on another handle must not change it half-way through the copy.
    if ((mode & AccessMode.Write) != 0 && this._pinned.ContainsKey(normalized)) {
      using var namespaceHold = this._EnterNamespaceShared();
      using var lease = this._handles.AcquireWrite(normalized);
      this._PreserveIfPinned(normalized, wholeFileReplaced: false);
    }

    // The handle is registered under the path's read lease, after looking once more: a delete holds
    // the write lease, so an open lands either before it (and the file lives on for the handle, as
    // POSIX keeps a deleted file for whoever has it open) or after it (and finds nothing). Checked
    // and registered without the lease, an open slipped in between the delete's "is anyone holding
    // it" and the copies going, and held a handle on a file that no longer existed anywhere.
    using (this._handles.AcquireRead(normalized)) {
      if (this._placement.ResolveCopies(this._DataName(normalized)).Count == 0)
        throw new PoolFsException(PoolFsError.NotFound, $"File not found: {path}");

      return this._handles.Open(normalized, mode).Handle;
    }
  }

  public int Read(NodeHandle handle, Span<byte> buffer, long offset) {
    this._RequireMounted();
    if (handle.Value < 0)
      return this._ReadSnapshotHandle(handle, buffer, offset);

    var open = this._handles.Get(handle);
    _RefuseDeleted(open);
    if (offset < 0)
      throw new PoolFsException(PoolFsError.InvalidArgument, "Negative offset");

    // Locked BY PATH, not by the state captured when the handle was opened: a replacing rename
    // repoints a path at a different state, and a handle that kept locking its original one would
    // exclude nobody — two writers on one path through two locks, which reads back as a torn file.
    // The lease resolves whichever state the path means right now (SAFE-COHERE).
    using var lease = this._handles.AcquireRead(open.File.Path);
    try {
      var path = lease.File.Path;
      if (this._stripes.TryGetValue(path, out var stripe)) {
        // being written through a stripe session: each block from a disk that holds it
        var read = stripe.Read(offset, buffer);
        this._activity.Publish(ActivityKind.Read, path, read, reason: "user I/O (striped, still being written)");
        return read;
      }

      var dataPath = this._DataName(path); // a staging file reads from its temp physical
      var copies = this._placement.ResolveCopies(dataPath);
      if (copies.Count == 0)
        throw new PoolFsException(PoolFsError.NotFound, $"File vanished: {path}");

      // the SAME resolved length GetAttributes reports — cross-checked across copies and served
      // from the metadata cache, so a sequential read no longer pays a stat syscall per call.
      // Safe to use the locked form: this handle's read lock IS the lock a path lease takes.
      var length = this._GetAttributesLocked(path, path).Length;
      if (offset >= length)
        return 0; // reads past EOF return 0 bytes (FR-READ)

      var count = (int)Math.Min(buffer.Length, length - offset);

      // A block shorter than the file's length says the copy that served it is BEHIND — unless
      // the write buffer is legitimately holding the rest, in which case a short disk block is
      // exactly right and the overlay supplies the tail. IsDirty is stable here: a flush takes
      // this path's write lease and we hold its read lock.
      var durableExpected = !this._writeBuffer.IsDirty(path);

      // Only a settled file can be checked: one the write buffer holds, or one still being staged,
      // has checksums that are stale by definition, and its content is legitimately in motion.
      var checkable = durableExpected && dataPath == path;
      var verification = this._readVerifier.Mode;
      if (checkable && (verification == ReadVerification.Before || verification == ReadVerification.Blocks && length < this._blocks.MinFileBytes))
        copies = this._CheckedCopies(lease.File, handle, path, copies);

      this._ReadRange(path, dataPath, copies, buffer[..count], offset, count >= this._mirrorSplitThreshold,
        durableExpected ? length : 0);

      // after the bytes are out: one background check per handle, never one per read
      if (checkable && verification == ReadVerification.After && lease.File.ReadChecks.TryAdd(handle.Value, null))
        this._readVerifier.CheckAfterRead(path, copies);
      this._activity.Publish(ActivityKind.Read, path, count, fromMember: copies[0].Volume.DisplayName, reason: "user I/O");

      if (this._readAheadEnabled) {
        // No lock: the map is shared by every handle on this file, so taking one here serialised
        // all of its readers behind a single monitor on the hottest path there is. The state itself
        // is per HANDLE, so the lock below contends only with the same caller's own reads.
        var state = lease.File.ReadAhead.GetOrAdd(handle.Value,
          static (_, fs) => new ReadAheadState(fs._readAheadMin, fs._readAheadMax, fs._readAheadAdaptive), this);

        long prefetchBytes;
        lock (state)
          prefetchBytes = state.OnRead(offset, count);

        if (prefetchBytes > 0 && this._TryBeginPrefetch(path))
          this._StartPrefetch(path, dataPath, copies, offset + count, prefetchBytes, length, durableExpected ? length : 0);
      }

      return count;
    } finally {
      // the lease's own dispose releases the lock
    }
  }

  /// <summary>
  /// Background prefetch (FR-RA): the window loads on the thread pool so the foreground read
  /// returns at once. Up to _MAX_PREFETCH_CHAINS run at a time, so window N+1 is already on its way
  /// while N is being consumed; a second chain that overlaps the first costs nothing extra because
  /// _LoadBlock single-flights and _Prefetch skips blocks already in flight.
  ///
  /// A method of its own for the sake of the READ, not the prefetch: a lambda inside Read captures
  /// Read's locals, and C# allocates that closure where those locals are declared — at the top of
  /// the method, on every read, whether a prefetch is started or not.
  /// </summary>
  private void _StartPrefetch(string path, string dataPath, IReadOnlyList<PhysicalCopy> copies, long from, long prefetchBytes, long length, long fileLength)
    => ThreadPool.QueueUserWorkItem(_ => {
      try {
        this._Prefetch(dataPath, copies, from, prefetchBytes, length, fileLength);
      } catch (Exception) {
        // prefetch is strictly best-effort — the foreground read surfaces real errors
      } finally {
        this._EndPrefetch(path);
      }
    });

  /// <summary>
  /// The order in which a block's copies are tried (FR-MIRROR, FR-STRIPE-READY): readiest first,
  /// rotation as the tiebreak. Run once PER BLOCK — a 1 GiB sequential read is thousands of calls
  /// — so the LINQ pipeline this replaces (Range → OrderBy → ThenBy → ToArray, an enumerator
  /// chain plus a sort buffer plus an array, every time) is now: nothing at all when there is one
  /// copy or no split, and a stable insertion sort over a handful of indices when there is.
  /// </summary>
  /// <summary>A duplication level is small; beyond this the scores go on the heap with the order.</summary>
  private const int _MAX_STACK_COPIES = 8;

  private int[] _OrderCopiesForBlock(IReadOnlyList<PhysicalCopy> copies, long blockIndex, bool mirrorSplit) {
    var count = copies.Count;
    if (count <= 1)
      return _IdentityOrder(count);

    // Without a split the rotation is skipped — mirrorReadSplitThreshold governs whether reads are
    // SPREAD across copies, and this is not the place to overrule it. Which copy is tried FIRST is a
    // different question, and the answer has to be "the readiest one" even when there is no split.
    //
    // It used to be "copies[0], always". A member that had just FAILED was sunk to the back, because
    // a dying disk tried first for every block of a large read costs a driver timeout every time.
    // But a member does not have to fail to be ruinous: one that merely got SLOW — a controller
    // retrying internally, a link renegotiated down, a rate limit the pool was asked to respect —
    // answers every request correctly and eventually, so it never errors, never cools down, and was
    // therefore tried first for every block forever. Measured through a real mount: a 48 MiB read of
    // a duplicated file took 0.15s with both members healthy and 8.02s with the primary's member
    // held to 1 MiB/s, against 0.15s available from the untouched copy sitting beside it. That is
    // duplication making the pool slower, which is precisely backwards.
    //
    // The scores are computed either way now; what the fast path avoids is the ALLOCATION, and it
    // still avoids it whenever the copies are already in the right order — which is every read on a
    // healthy pool, because equal scores compare as ordered.
    if (!mirrorSplit && count <= _MAX_STACK_COPIES) {
      Span<double> quick = stackalloc double[count];
      var ordered = true;
      for (var i = 0; i < count; ++i) {
        quick[i] = this._LoadScore(copies[i].Volume);
        if (i > 0 && quick[i] < quick[i - 1])
          ordered = false;
      }

      if (ordered)
        return _IdentityOrder(count);
    }

    var order = new int[count];
    var scores = new double[count];
    var rotation = mirrorSplit ? (int)(blockIndex % count) : 0;
    for (var i = 0; i < count; ++i) {
      order[i] = (rotation + i) % count; // rotation order first, so a stable sort keeps it as the tiebreak
      scores[i] = this._LoadScore(copies[order[i]].Volume);
    }

    // insertion sort: stable by construction, and optimal at the sizes involved (a duplication level)
    for (var i = 1; i < count; ++i) {
      var index = order[i];
      var score = scores[i];
      var j = i - 1;
      while (j >= 0 && scores[j] > score) {
        order[j + 1] = order[j];
        scores[j + 1] = scores[j];
        --j;
      }

      order[j + 1] = index;
      scores[j + 1] = score;
    }

    return order;
  }

  /// <summary>True when any of these copies is inside its post-failure cooldown; checked before paying for a sort.</summary>
  private bool _AnyCoolingDown(IReadOnlyList<PhysicalCopy> copies) {
    if (this._memberFaultedTicks.IsEmpty)
      return false; // the overwhelmingly common case: nothing has ever failed

    for (var index = 0; index < copies.Count; ++index)
      if (this._IsCoolingDown(copies[index].Volume.MemberId))
        return true;

    return false;
  }

  /// <summary>Shared 0,1,2… index arrays for the no-split case, so the common read allocates nothing to order one copy.</summary>
  private static readonly int[][] _identityOrders = [.. Enumerable.Range(0, 9).Select(n => Enumerable.Range(0, n).ToArray())];

  private static int[] _IdentityOrder(int count)
    => count < _identityOrders.Length ? _identityOrders[count] : [.. Enumerable.Range(0, count)];

  /// <summary>
  /// Parallel options for work spread across <paramref name="copies"/>. When any copy parks its
  /// caller for a network round trip the work is routed onto the engine's own bounded threads, so
  /// a slow remote can never drain the shared thread pool and stall the rest of the process.
  /// </summary>
  private static ParallelOptions _ParallelOver(IReadOnlyList<PhysicalCopy> copies, int maxParallel) {
    var options = new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, maxParallel) };
    for (var index = 0; index < copies.Count; ++index)
      if (copies[index].Volume.BlocksCallingThread) {
        options.TaskScheduler = BlockingIoScheduler.Shared;
        break;
      }

    return options;
  }

  /// <summary>
  /// Runs <paramref name="body"/> over [0, count) — INLINE when there is nothing to parallelise.
  /// Parallel.For pays for a partitioner, task scheduling and a join even for a single item, and
  /// the write path lands here on every write: with the common minCopiesBeforeAck of 1 the ack
  /// set is exactly one copy, so that whole apparatus was set up to schedule one call.
  /// </summary>
  /// <summary>
  /// Runs <paramref name="body"/> for every copy in parallel and rethrows the first failure AS IT WAS
  /// thrown. Parallel.For wraps failures in an AggregateException, which every engine caller and the
  /// driver adapters read as "unexpected" — so a full disk or a dropped member would surface as a
  /// generic I/O error instead of the specific one the application should see.
  /// </summary>
  private static void _ForEachCopy(IReadOnlyList<PhysicalCopy> copies, Action<int> body) {
    var failures = new Exception?[copies.Count];
    _ForEachIndex(copies.Count, _ParallelOver(copies, copies.Count), i => {
      try {
        body(i);
      } catch (Exception e) {
        failures[i] = e;
      }
    });

    if (failures.FirstOrDefault(f => f != null) is { } first)
      System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(first);
  }

  private static void _ForEachIndex(int count, ParallelOptions options, Action<int> body) {
    if (count <= 0)
      return;

    if (count == 1 || options.MaxDegreeOfParallelism == 1) {
      for (var index = 0; index < count; ++index)
        body(index);

      return;
    }

    Parallel.For(0, count, options, body);
  }

  /// <summary>Bytes block <paramref name="blockIndex"/> must contain for a file of <paramref name="fileLength"/> bytes; 0 means "unknown, accept anything".</summary>
  private static int _ExpectedBlockLength(long fileLength, long blockIndex, int blockSize)
    => fileLength <= 0 ? 0 : (int)Math.Clamp(fileLength - blockIndex * blockSize, 0, blockSize);

  private void _ReadRange(string path, string dataPath, IReadOnlyList<PhysicalCopy> copies, Span<byte> buffer, long offset, bool mirrorSplit, long fileLength) {
    var blockSize = this._cache.Pages.BlockSize;
    var firstBlock = offset / blockSize;
    var lastBlock = (offset + buffer.Length - 1) / blockSize;

    // FR-PAR / FR-MIRROR: every block this request still needs is loaded CONCURRENTLY — across
    // the copies when the file is duplicated, and across the device's own queue when it is not.
    //
    // This used to require BOTH a duplicated file AND a read over the mirror-split threshold,
    // which meant the ordinary case ran a storage at queue depth ONE: block, wait, block, wait.
    // A device that can serve a dozen requests at once was being asked for one, and the tier's
    // other storages sat idle while it did. The width comes from the queue depths of the DISTINCT
    // devices the copies live on, so several storages in one tier add up instead of taking turns,
    // and a spindle is still only asked for the two concurrent requests it actually wants.
    if (lastBlock > firstBlock) {
      List<long>? missing = null;
      for (var blockIndex = firstBlock; blockIndex <= lastBlock; ++blockIndex)
        if (!this._cache.Pages.TryGet(new(this._poolId, dataPath, blockIndex), out _))
          (missing ??= []).Add(blockIndex);

      if (missing is { Count: > 1 }) {
        // Only a SPLIT read is served by more than one storage, so only a split read gets the
        // summed width — otherwise the extra workers would just park on the one device's own cap.
        var width = mirrorSplit ? this._queues.FanOutFor(copies) : this._queues.FanOutFor(copies[0].Volume);
        var fanOut = Math.Min(missing.Count, width);
        if (fanOut > 1)
          try {
            Parallel.ForEach(missing, _ParallelOver(copies, fanOut),
              blockIndex => this._LoadBlock(dataPath, copies, blockIndex, mirrorSplit,
                expectedLength: _ExpectedBlockLength(fileLength, blockIndex, blockSize)));
          } catch (Exception) {
            // Warm-up, not the read itself. The assembly loop below re-runs _LoadBlock for every
            // block in order, so a genuine failure surfaces there — at the FIRST bad block, with
            // its own message, rather than at whichever of them happened to lose the race here.
          }
      }
    }

    var written = 0;
    while (written < buffer.Length) {
      var absolute = offset + written;
      var blockIndex = absolute / blockSize;
      var blockOffset = (int)(absolute % blockSize);
      // the overlay (dirty write buffer) is keyed by the LOGICAL name; disk blocks by the physical one
      var loaded = this._LoadBlock(dataPath, copies, blockIndex, mirrorSplit,
        expectedLength: _ExpectedBlockLength(fileLength, blockIndex, blockSize));
      var block = this._writeBuffer.OverlayBlock(path, blockIndex, blockSize, loaded);
      var available = Math.Min(buffer.Length - written, block.Length - blockOffset);
      if (available <= 0)
        throw new PoolFsException(PoolFsError.IoError, $"Short read at block {blockIndex} of '{path}'");

      block.AsSpan(blockOffset, available).CopyTo(buffer[written..]);
      written += available;
    }
  }

  /// <summary>
  /// One block load already under way, so that N callers wanting the same block cost ONE trip to
  /// the storage instead of N. Without this a reader that outran its own read-ahead re-read the
  /// very block the prefetch chain had in flight, and two read-ahead chains on one path
  /// duplicated wherever their windows overlapped — the same bytes fetched twice, which is exactly
  /// the overhead a read-ahead exists to remove.
  /// </summary>
  private sealed class BlockLoad(int expectedLength, long epoch) {
    public readonly int ExpectedLength = expectedLength;

    /// <summary>The page-cache epoch captured BEFORE the read began — see <see cref="_TryAdoptLoad"/>.</summary>
    public readonly long Epoch = epoch;

    public readonly TaskCompletionSource<byte[]> Completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
  }

  /// <summary>
  /// Block loads under way right now. A read-ahead consults it to SKIP blocks somebody is already
  /// fetching, and <see cref="_LoadBlock"/> to join one instead of starting a second.
  /// </summary>
  private readonly System.Collections.Concurrent.ConcurrentDictionary<PageKey, BlockLoad> _loadsInFlight = new();

  /// <summary>
  /// Waits for a load someone else started and decides whether its bytes are usable here.
  ///
  /// Two things make that a decision rather than a hand-over. A background read-ahead runs
  /// WITHOUT the path lease, so its bytes may predate a write that has since landed — the same
  /// hazard <see cref="PageCache.PutIfCurrent"/> exists for. The pool's invalidation epoch only
  /// moves forward, so finding it still equal to the value captured before the read began proves
  /// nothing invalidated anything in the whole interval, which is the one condition under which
  /// a lease-holding reader may take those bytes. It is a POOL-wide epoch, so an unrelated write
  /// costs us an adoption we could in principle have kept; being conservative in that direction
  /// is free, and being wrong in the other is a stale read.
  ///
  /// And a failure is never inherited: the leader may have been asked to validate the block
  /// against a different length, or simply have been unlucky in which copy it tried, so a caller
  /// whose own attempt might succeed must make it.
  /// </summary>
  private bool _TryAdoptLoad(BlockLoad running, out byte[] block) {
    block = [];
    byte[] result;
    try {
      result = running.Completion.Task.GetAwaiter().GetResult();
    } catch (Exception) {
      return false;
    }

    if (this._cache.Pages.EpochOf(this._poolId) != running.Epoch)
      return false;

    block = result;
    return true;
  }

  private byte[] _LoadBlock(string path, IReadOnlyList<PhysicalCopy> copies, long blockIndex, bool mirrorSplit, long? guardEpoch = null, int expectedLength = 0) {
    var key = new PageKey(this._poolId, path, blockIndex);

    // There are three ways to come by this block — it is cached, it is already in flight, or it is
    // ours to fetch — and they race with one another. Losing that race between two of the checks
    // is a reason to LOOK AGAIN, not a reason to fetch the block a second time, which is why this
    // is a short loop rather than a fall-through: a fall-through turns every lost race into
    // exactly the duplicate device read the whole mechanism exists to remove.
    for (var attempt = 0; attempt < 3; ++attempt) {
      if (this._cache.Pages.TryGet(key, out var cached))
        return cached;

      if (this._loadsInFlight.TryGetValue(key, out var running)) {
        // "Equivalent" is exact: the same expected length means the same validation, so the answer
        // means the same thing to both callers. Two callers with different expectations of how long
        // this block should be are asking different questions, and each has to ask its own.
        if (running.ExpectedLength != expectedLength)
          break;

        if (this._TryAdoptLoad(running, out var shared))
          return shared;

        break; // the leader failed, or its bytes are no longer current — fetch it properly
      }

      var load = new BlockLoad(expectedLength, guardEpoch ?? this._cache.Pages.EpochOf(this._poolId));
      if (!this._loadsInFlight.TryAdd(key, load))
        continue; // somebody registered between the two calls — look again

      try {
        var block = this._ReadBlockThroughCopies(path, copies, blockIndex, mirrorSplit, guardEpoch, expectedLength);
        load.Completion.TrySetResult(block);
        return block;
      } catch (Exception e) {
        load.Completion.TrySetException(e);

        // Observed HERE, because nobody else may ever look: a failed load with no follower leaves
        // a task holding an exception no one read, and those surface later as unobserved-exception
        // noise from the finalizer rather than where they happened. The caller below still gets it.
        _ = load.Completion.Task.Exception;
        throw;
      } finally {
        // AFTER the completion is set, never before: a caller that took the entry a moment ago is
        // waiting on it and must be handed the result rather than left on a task nobody completes
        this._loadsInFlight.TryRemove(key, out _);
      }
    }

    return this._ReadBlockThroughCopies(path, copies, blockIndex, mirrorSplit, guardEpoch, expectedLength);
  }

  private byte[] _ReadBlockThroughCopies(string path, IReadOnlyList<PhysicalCopy> copies, long blockIndex, bool mirrorSplit, long? guardEpoch, int expectedLength, bool reResolved = false) {
    var key = new PageKey(this._poolId, path, blockIndex);

    // readiness block routing (FR-MIRROR, FR-STRIPE-READY): a split read sends each block to the
    // copy that is READY — least outstanding I/O, then measured latency, plain alternation when
    // idle — so a fast storage serves more blocks than a slow one; when the routed copy fails
    // mid-read (dying disk, vanished member) every other copy is tried before the read may fail
    var order = this._OrderCopiesForBlock(copies, blockIndex, mirrorSplit);
    PoolFsException? lastError = null;
    byte[]? bestShort = null;
    string? bestShortMember = null;
    var verify = this._readVerifier.Mode is ReadVerification.Blocks or ReadVerification.Before && !_IsStagedName(path);
    List<(PhysicalCopy Copy, IReadOnlyList<(int Stripe, int Shard)> Shards)>? damaged = null;
    var blockOffset = blockIndex * this._cache.Pages.BlockSize;
    foreach (var index in order) {
      var copy = copies[index];
      byte[] block;
      this._BeginIo(copy.Volume.MemberId);
      try {
        // admission on the DEVICE, not the member: the fan-out above may have several blocks of
        // this same request in flight, and other requests theirs, and a disk has one queue
        using var admission = this._queues.Enter(copy.Volume, IoKind.Read, this._cache.Pages.BlockSize);
        block = _ReadBlockFrom(copy, path, blockIndex, this._cache.Pages.BlockSize);
      } catch (PoolFsException e) {
        lastError = e;
        this._NoteMemberFault(copy.Volume.MemberId); // the rest of this read routes around it
        continue;
      } finally {
        this._EndIo(copy.Volume.MemberId);
      }

      // A copy that hits EOF where the file's length says there is more data is BEHIND — it
      // missed a write while it was away, or a heal has not reached it yet. Serving that block
      // produces a short read; CACHING it hides the lag behind a cache hit for the whole TTL.
      // Fail over to another copy instead, and only fall back to the longest short answer when
      // no copy can do better (SAFE-COHERE).
      if (expectedLength > 0 && block.Length < expectedLength) {
        if (bestShort == null || block.Length > bestShort.Length) {
          bestShort = block;
          bestShortMember = copy.Volume.DisplayName;
        }

        lastError = new(PoolFsError.IoError,
          $"Copy of '{path}' on '{copy.Volume.DisplayName}' ends at block {blockIndex} byte {block.Length}, but the file is {expectedLength} bytes there");
        continue;
      }

      // Checked against the copy's block index before a byte of it is served or cached: a damaged
      // shard sends the read on to the next copy, exactly as an unreadable one does.
      if (verify && block.Length > 0 && this._blocks.Check(copy, path, blockOffset, block) is { Count: > 0 } bad) {
        (damaged ??= []).Add((copy, bad));
        lastError = new(PoolFsError.IoError,
          $"Copy of '{path}' on '{copy.Volume.DisplayName}' does not match its block index at {bad.Count} shard(s) of block {blockIndex}");
        DriveBender.Logger($"[Warning]{lastError.Message} — trying another copy");
        continue;
      }

      if (damaged != null)
        this._QueueShardRepair(path, damaged);

      if (lastError != null)
        this._activity.Publish(ActivityKind.Recovery, path, block.Length, fromMember: copy.Volume.DisplayName,
          reason: damaged != null ? "a copy was damaged here; an intact one served the block" : "read failover — a copy was unreadable or behind, another one served the block");

      // a lock-free prefetch guards its Put with the epoch it captured before reading, so a write
      // that invalidated the path in the meantime rejects this now-stale block (SAFE-COHERE)
      if (guardEpoch is { } epoch)
        this._cache.Pages.PutIfCurrent(key, block, epoch);
      else
        this._cache.Pages.Put(key, block);
      return block;
    }

    // Damaged on every copy that could be read: each copy's own parity may still rebuild it. What
    // comes back is checked against that copy's shard hashes, so it is the recorded content or
    // nothing — a read that cannot be repaired fails rather than hand over damaged bytes.
    if (damaged != null) {
      var length = expectedLength > 0 ? expectedLength : this._cache.Pages.BlockSize;
      if (this._blocks.Rebuild(copies, path, blockOffset, length) is { } rebuilt && (expectedLength == 0 || rebuilt.Length == expectedLength)) {
        DriveBender.Logger($"[Warning]'{path}' was damaged on every copy at block {blockIndex}; rebuilt from parity and served");
        this._activity.Publish(ActivityKind.Recovery, path, rebuilt.Length, reason: "damaged on every copy; rebuilt from parity");
        this._QueueShardRepair(path, damaged);
        return rebuilt; // not cached: the next read goes to the repaired copies
      }

      if (this.Damaged.Add(path, this._LookOf(path)))
        this._Notice(Changes.ChangeKind.RepairFailed, path, 1);

      throw new PoolFsException(PoolFsError.IoError,
        $"'{path}' is damaged at block {blockIndex} on every copy, beyond what its parity can repair — refusing to serve damaged data");
    }

    // every copy fell short: the shortfall is real (or every holder is lagging identically).
    // Hand back the longest answer UNCACHED so the next read re-checks rather than inheriting it.
    if (bestShort != null) {
      DriveBender.Logger($"[Warning]Every copy of '{path}' is short at block {blockIndex} — serving the longest ({bestShort.Length} bytes) from '{bestShortMember}' without caching it");
      this._activity.Publish(ActivityKind.Recovery, path, bestShort.Length, fromMember: bestShortMember,
        reason: "every copy is behind at this block");
      return bestShort;
    }

    // Every copy in the list failed, which is as likely to mean the LIST is wrong as that the data
    // is gone. A read resolves its copies once and then works through the file; the pool is free to
    // rearrange those copies while it does — a promote turns a shadow into a primary, a drain frees
    // the tier it came from, a media move relocates it — and a reader holding the previous list then
    // asks every member for a file none of them has under that name any more. Re-resolve once and
    // try again; the bytes are usually still there, just somewhere else.
    if (!reResolved) {
      this._placement.Invalidate(path);
      var fresh = this._placement.ResolveCopies(path);
      if (fresh.Count > 0 && !fresh.SequenceEqual(copies))
        return this._ReadBlockThroughCopies(path, fresh, blockIndex, mirrorSplit, guardEpoch, expectedLength, reResolved: true);
    }

    throw lastError ?? new PoolFsException(PoolFsError.IoError, $"No copy of '{path}' could be read");
  }

  /// <summary>
  /// The authoritative metadata across a file's copies. Taking <c>copies[0]</c> meant the file's
  /// LENGTH was whatever the first-resolved member happened to hold: a copy that missed a write
  /// reported the file short, and since every read clamps to that length, the tail was
  /// unreachable — a silent truncation with no error anywhere. The NEWEST copy by last-write
  /// time wins, the same rule crash-recovery resync converges every copy on; a tie is broken by
  /// length so a stat can never hide bytes that demonstrably exist. Unreadable copies are
  /// skipped, so one dying storage cannot fail a stat the others can answer.
  /// </summary>
  private static FileMeta? _StatAnyCopy(IReadOnlyList<PhysicalCopy> copies, string path) {
    PoolFsException? lastError = null;
    FileMeta? best = null;
    var answered = false;
    foreach (var copy in copies)
      try {
        var meta = copy.Volume.Stat(path, copy.Shadow);
        answered = true;
        if (meta is not { } candidate)
          continue;

        if (best is not { } current
            || candidate.LastWriteTimeUtc > current.LastWriteTimeUtc
            || (candidate.LastWriteTimeUtc == current.LastWriteTimeUtc && candidate.Length > current.Length))
          best = candidate;
      } catch (PoolFsException e) {
        lastError = e;
      }

    if (answered)
      return best;

    throw lastError ?? new PoolFsException(PoolFsError.NotFound, $"File not found: {path}");
  }

  private static byte[] _ReadBlockFrom(PhysicalCopy copy, string path, long blockIndex, int blockSize) {
    using var stream = copy.Volume.OpenRead(path, copy.Shadow);
    stream.Seek(blockIndex * blockSize, SeekOrigin.Begin);
    var block = new byte[blockSize];
    var total = 0;
    while (total < blockSize) {
      var read = stream.Read(block, total, blockSize - total);
      if (read == 0)
        break;

      total += read;
    }

    if (total < blockSize)
      Array.Resize(ref block, total);

    return block;
  }

  /// <param name="expectedFileLength">The DURABLE length used to spot a lagging copy, or 0 when the write buffer holds bytes the disk legitimately lacks.</param>
  private void _Prefetch(string path, IReadOnlyList<PhysicalCopy> copies, long fromOffset, long windowBytes, long fileLength, long expectedFileLength) {
    var blockSize = this._cache.Pages.BlockSize;
    var lastByte = Math.Min(fileLength, fromOffset + windowBytes) - 1; // never past EOF (FR-RA)
    // Blocks already IN FLIGHT are skipped as well as blocks already cached. With two read-ahead
    // chains running, their windows overlap wherever the second was triggered before the first
    // finished; joining the first chain's loads would be correct but would only park a thread
    // waiting for bytes that are already on their way. A read-ahead's job is the bytes NOBODY is
    // fetching yet.
    var missing = new List<long>();
    for (var blockIndex = fromOffset / blockSize; blockIndex <= lastByte / blockSize; ++blockIndex) {
      var key = new PageKey(this._poolId, path, blockIndex); // built once and asked twice
      if (!this._cache.Pages.TryGet(key, out _) && !this._loadsInFlight.ContainsKey(key))
        missing.Add(blockIndex);
    }

    if (missing.Count == 0)
      return;

    // capture the invalidation epoch up front: any write that lands while this prefetch is in
    // flight bumps it, so the guarded Put below drops the pre-write block instead of poisoning
    var epoch = this._cache.Pages.EpochOf(this._poolId);

    // the whole window loads CONCURRENTLY across the copies (readiness-routed): fast storages keep
    // filling the cache while a slow one finishes its block, so once the slow block arrives a burst
    // of already-ready blocks hands over at once.
    //
    // The width used to be the COPY COUNT, which on the ordinary unduplicated file is one — so the
    // read-ahead window, the one thing on the read path that exists purely to keep the device busy,
    // was itself issued one block at a time. It is now the summed queue depth of the devices behind
    // the copies, which is what actually keeps them all working (§6.4).
    try {
      Parallel.ForEach(missing, _ParallelOver(copies, Math.Min(missing.Count, this._queues.FanOutFor(copies))),
        blockIndex => this._LoadBlock(path, copies, blockIndex, mirrorSplit: copies.Count > 1, guardEpoch: epoch,
          expectedLength: _ExpectedBlockLength(expectedFileLength, blockIndex, blockSize)));
    } catch (Exception) {
      // prefetch is best-effort; the foreground read will surface real errors
    }
  }

  public int Write(NodeHandle handle, ReadOnlySpan<byte> data, long offset, WriteMode mode) {
    var staged = this._handles.TryGetPath(handle) is { } path && this._staging.ContainsKey(path) ? path : null;
    var start = staged != null && mode == WriteMode.Append ? this._LogicalLength(staged) : offset;
    try {
      var written = this._Write(handle, data, offset, mode);
      if (staged != null)
        this._WrittenAgain(staged, start, start + written);

      return written;
    } catch (PoolFsException) {
      if (staged != null)
        this._WriteFailed(staged, start, start + data.Length);

      throw;
    }
  }

  /// <summary>The length a file has to its writers right now, or 0 when that cannot be told.</summary>
  private long _LogicalLength(string path) {
    try {
      return this.GetAttributes(path).Length;
    } catch (PoolFsException) {
      return 0;
    }
  }

  private void _WriteFailed(string path, long start, long end) {
    if (end <= start)
      return;

    var ranges = this._failedRanges.GetOrAdd(path, static _ => []);
    lock (ranges)
      ranges.Add((start, end));
  }

  /// <summary>A range written successfully is no longer missing, whatever failed there before.</summary>
  private void _WrittenAgain(string path, long start, long end) {
    if (end <= start || !this._failedRanges.TryGetValue(path, out var ranges))
      return;

    lock (ranges) {
      var left = new List<(long, long)>();
      foreach (var (from, to) in ranges) {
        if (to <= start || from >= end) {
          left.Add((from, to));
          continue;
        }

        if (from < start)
          left.Add((from, start));
        if (to > end)
          left.Add((end, to));
      }

      ranges.Clear();
      ranges.AddRange(left);
    }
  }

  /// <summary>A truncate that succeeded cuts away whatever failed beyond the new end: those bytes were given up, not lost.</summary>
  private void _TruncatedTo(string path, long length) {
    if (!this._failedRanges.TryGetValue(path, out var ranges))
      return;

    lock (ranges) {
      var left = ranges.Where(r => r.Start < length).Select(r => (r.Start, Math.Min(r.End, length))).ToList();
      ranges.Clear();
      ranges.AddRange(left);
    }
  }

  /// <summary>
  /// Whether bytes a writer meant to write are still missing: a failed range never written again
  /// nor cut away by a later truncate. Even beyond the current end, because a write that failed
  /// before it landed anything left the file SHORT of what was meant, not complete.
  /// </summary>
  private bool _HasMissingBytes(string path) {
    if (!this._failedRanges.TryGetValue(path, out var ranges))
      return false;

    lock (ranges)
      return ranges.Any(r => r.End > r.Start);
  }

  private int _Write(NodeHandle handle, ReadOnlySpan<byte> data, long offset, WriteMode mode) {
    _RefuseWriteToSnapshotHandle(handle);
    this._RequireWritable();
    var open = this._handles.Get(handle);
    _RefuseDeleted(open);
    if ((open.Access & AccessMode.Write) == 0)
      throw new PoolFsException(PoolFsError.AccessDenied, "Handle is not open for writing");
    if (offset < 0)
      throw new PoolFsException(PoolFsError.InvalidArgument, "Negative offset");

    // The driver's span is copied ONCE, into one of two kinds of array. Where the pool may KEEP the
    // bytes — the RAM ack, a copy that can be owed — it is a private array the write buffer takes
    // over as it is. Where every copy (or, striped, every disk of the block) takes the write before
    // it returns, nothing keeps it, so it is a pooled buffer given back on the way out: this used to
    // be a fresh array on every write, and an 8 MiB write put 8 MiB of garbage on the large object
    // heap. The disks are written from a SPAN of it, so no stream can hold on to the pooled array.
    var length = data.Length;
    byte[]? owned = null;
    byte[]? rented = null;
    using var gate = this._EnterNamespaceShared(); // before the lease: a folder rename must not move the file mid-write
    using var lease = this._handles.AcquireWrite(open.File.Path); // by PATH — see Read
    try {
      var path = lease.File.Path;
      var dataPath = this._DataName(path); // a staging file writes into its temp physical
      if (this._stripes.TryGetValue(path, out var stripe)) {
        // a stripe session: each block to the disks of the group that can take it first
        if (mode == WriteMode.Append)
          offset = stripe.Length;

        var stripeEnd = offset + length;
        this._RefuseIntoReserve(path, stripe.Finals.Select(f => f.Volume), () => stripeEnd - stripe.Length);
        this._RehomeIfOutgrown(path, stripe, stripeEnd);
        rented = System.Buffers.ArrayPool<byte>.Shared.Rent(length);
        data.CopyTo(rented);
        stripe.Write(offset, rented, length); // on every disk it needs before this returns; the session keeps none of it
        this._InvalidateChecksums(dataPath);
        this._cache.Pages.InvalidatePath(this._poolId, dataPath);
        this._cache.Metadata.InvalidatePath(this._poolId, path);
        this._activity.Publish(ActivityKind.Write, path, length, reason: "striped");
        this._writeWatch.Changed(path);
        return length;
      }

      // A handle opened BEFORE a snapshot was taken never passed the preserve in Open, so the first
      // write through it after the snapshot keeps the content first. One lookup on an empty set in a
      // pool without snapshots; once per file and snapshot otherwise, as the path then leaves the set.
      this._PreserveIfPinned(path, wholeFileReplaced: false);

      if (!_IsStagedName(dataPath))
        this._NoteMissedWrite(path);

      IReadOnlyList<PhysicalCopy> copies = this._placement.ResolveCopies(dataPath);
      if (copies.Count == 0)
        throw new PoolFsException(PoolFsError.NotFound, $"File vanished: {path}");

      // copy-on-write: a copy sharing its data with another file (a hard link the optimizer made)
      // gets data of its own before it is written in place — checked once per open file
      if (!lease.File.LinksSeparated && !_IsStagedName(dataPath)) {
        foreach (var copy in copies)
          if (WholeFilePublisher.SeparateIfLinked(copy.Volume, dataPath, copy.Shadow))
            this._activity.Publish(ActivityKind.Write, path, reason: $"separated from a shared (hard-linked) file on {copy.Volume.DisplayName} before writing");

        lease.File.LinksSeparated = true;
      }

      if (mode == WriteMode.Append)
        offset = this._writeBuffer.OverlayLength(path, copies[0].Volume.Stat(dataPath, copies[0].Shadow)?.Length ?? 0);

      var end = offset + length;
      this._RefuseIntoReserve(path, copies.Select(c => c.Volume),
        () => end - this._writeBuffer.OverlayLength(path, copies[0].Volume.Stat(dataPath, copies[0].Shadow)?.Length ?? 0));

      var effective = ConfigResolver.ResolveForFolder(this._config, PoolPaths.GetParent(path));
      var policy = effective.Write?.Policy ?? WritePolicy.WriteBack;
      var volatileAck = policy == WritePolicy.Performance && (effective.Write?.AcceptVolatileAck ?? false);

      // performance + acceptVolatileAck: the ack may come from RAM alone — an explicit,
      // per-folder opt-in (SAFE-RAM); fsync still forces durability (SAFE-FSYNC)
      if (volatileAck && this._writeBuffer.StageWrite(path, offset, owned = data.ToArray(), 0, 0)) {
        this._cache.Pages.InvalidatePath(this._poolId, path);
        this._cache.Metadata.InvalidatePath(this._poolId, path);
        this._writeWatch.Changed(path);
        return length;
      }

      // copies on members without a durable flush can never satisfy the ack quorum and
      // are always completed asynchronously (SAFE-REMOTE); order them behind the rest
      var orderedCopies = copies.OrderByDescending(c => WholeFilePublisher.CanSatisfyAckQuorum(c.Volume)).ToArray();
      var eligibleCount = orderedCopies.Count(c => WholeFilePublisher.CanSatisfyAckQuorum(c.Volume));
      copies = orderedCopies;

      var requiredCopies = policy == WritePolicy.WriteThrough
        ? eligibleCount
        : Math.Min(eligibleCount, ConfigValidator.EffectiveMinCopiesBeforeAck(effective.Write, effective.Duplication));

      this._RequireAckQuorum(path, eligibleCount);

      // FR-STRIPE-READY: when the ack needs fewer copies than exist, each block goes to the
      // storage that is READY — least outstanding I/O first, measured latency as the tiebreak,
      // plain rotation only when everything is idle and unmeasured. A fast SSD drains its queue
      // quicker and naturally takes more blocks than a slow/busy HDD; the owed-sync job copies
      // the missing blocks between storages in the background until all share the full file
      if (eligibleCount > 1 && requiredCopies < eligibleCount) {
        var block = offset / Math.Max(1, this._cache.Pages.BlockSize);
        var eligible = orderedCopies.Take(eligibleCount).ToArray();
        var rotation = (int)(block % eligible.Length);
        copies = [
          .. eligible
            .Select((copy, index) => (copy, index))
            .OrderBy(t => this._LoadScore(t.copy.Volume))
            .ThenBy(t => (t.index - rotation + eligible.Length) % eligible.Length)
            .Select(t => t.copy),
          .. orderedCopies.Skip(eligibleCount),
        ];
      }

      // intent → mutate the ack set durably → (write-through: complete now; write-back /
      // deferred: the intent stays open until the owed copies are applied, so a crash
      // in the gap reconciles from the durable primary) (SAFE-ORDER, FR-WT, FR-WB)
      //
      // EXCEPT into a not-yet-published staging temp, which needs no intent of its own. That temp
      // is invisible in the namespace, and the Create intent that opened the staging is still open
      // — that open intent is precisely what tells recovery to sweep it. Replaying a write into a
      // file recovery discards wholesale cannot fix anything, so the barrier buys nothing at all.
      // Measured: a small file paid FOUR durability barriers and two of them were this pair.
      //
      // The intent is opened LAZILY below if a copy ends up owed, because the owed-copy machinery
      // keys off the sequence. Logging it after the mutation is sound HERE and only here: the
      // fsync-before-mutate ordering exists so an interrupted mutation of LIVE data is
      // recoverable, and nothing about this temp survives a crash to need recovering.
      var staged = this._staging.ContainsKey(path);

      // When fewer copies are required than exist, the acknowledgement lands on ONE copy — chosen
      // by readiness and rotated by block — and the others are owed. Two acknowledged writes can
      // then sit on DIFFERENT copies, so after a power cut no single copy holds both, and recovery
      // that crowns one copy the winner throws an acknowledged write away. It did, before this: a
      // crash scenario lost the first of two writes. So the intent names the copy that takes the
      // write, and recovery replays each open write's byte range FROM that copy, in order.
      var mayOwe = requiredCopies < copies.Count;
      var ackCopy = copies[0];

      // Where no copy can be owed, the ack quorum IS every copy: the write either lands on all of
      // them or throws, so the buffer never outlives this call and a pooled one will do.
      byte[] bytes;
      if (owned != null || mayOwe)
        bytes = owned ??= data.ToArray();
      else {
        bytes = rented = System.Buffers.ArrayPool<byte>.Shared.Rent(length);
        data.CopyTo(rented);
      }

      // the array the write buffer may keep — the one above, unless that is the pooled one (which a
      // quorum of every copy means is never needed; this is the guard, not a path taken)
      byte[] Kept() => owned ??= bytes.AsSpan(0, length).ToArray();

      // Where every copy takes every write before it returns (the default: as many required copies as
      // there are copies), the per-write intent only guards the moment copies could disagree — a
      // power cut DURING a write. One intent can guard a whole edit session just as well: logged,
      // durably, before the first write of the session, left open while the file is written, and
      // completed at the next flush, the last writer's close, a delete or the unmount. Recovery of an
      // open session is the whole-file reconcile it always was, and every acknowledged write is on
      // every copy, so it has nothing acknowledged to lose. Measured: the intent and its completion
      // were two thirds of an in-place write, paid on every one of them. Where copies can be OWED,
      // each write keeps its own intent naming its copy — recovery needs exactly that (see above).
      if (!staged && !mayOwe)
        this._OpenWriteSession(dataPath);

      var sequence = staged || !mayOwe
        ? 0L
        : this._journal.LogIntent(JournalOp.Write, dataPath, offset: offset, length: length,
          memberId: ackCopy.Volume.MemberId, shadow: ackCopy.Shadow);

      // Nor does a copy OWED into a staging temp: the same reasoning, one step later. The temp is
      // swept after any crash, so an intent recording that one of its copies lags recovers nothing,
      // and the publish makes every copy durable before the rename anyway. Measured through the
      // driver, these intents and their completions were a fifth of what a small file cost.
      long OwedIntent() => staged ? 0
        : sequence != 0
          ? sequence
          : sequence = this._journal.LogIntent(JournalOp.Write, dataPath, offset: offset, length: length,
            memberId: ackCopy.Volume.MemberId, shadow: ackCopy.Shadow);

      void CompleteIfLogged() {
        if (sequence != 0)
          this._journal.Complete(sequence, JournalOp.Write);
      }

      var mirroredNow = requiredCopies > 1;

      // ack quorum with mid-write failover (SAFE-NOLOSS): a storage vanishing DURING the write
      // does not fail the driver — the block redirects to the next ready storage, and the failed
      // member's copy stays owed, served later from the write-back cache, never re-read from the
      // broken storage
      var appliedFlags = new bool[copies.Count];
      this._WriteAckQuorum(copies, requiredCopies, dataPath, bytes, length, offset, appliedFlags);
      var appliedCount = appliedFlags.Count(f => f);

      // The named copy failed and another took the write (mid-write failover): name the copy that
      // really holds it before acknowledging. Logged before the original is completed, so a crash in
      // between leaves both open — and replayed in order, the corrected one runs last and wins.
      if (!appliedFlags[0] && Array.IndexOf(appliedFlags, true) is var holder and >= 0) {
        ackCopy = copies[holder]; // any intent logged from here on names the copy that really has it
        if (mayOwe && sequence != 0) {
          var corrected = this._journal.LogIntent(JournalOp.Write, dataPath, offset: offset, length: length,
            memberId: ackCopy.Volume.MemberId, shadow: ackCopy.Shadow);
          this._journal.Complete(sequence, JournalOp.Write);
          sequence = corrected;
        }
      }

      if (appliedCount >= copies.Count) {
        // every copy now durably holds these bytes: any older buffered write of this range is
        // obsolete and must not later flush over them (SAFE-NOLOSS)
        this._writeBuffer.Supersede(path, offset, length);
        CompleteIfLogged();
      }
      else if (policy == WritePolicy.WriteThrough) {
        // write-through: apply the remaining copies now (best effort); a copy that fails stays
        // owed under the open intent so recovery reconciles it (SAFE-REMOTE)
        mirroredNow = true;
        if (this._TryWriteRemaining(copies, appliedFlags, dataPath, bytes, length, offset)) {
          this._writeBuffer.Supersede(path, offset, length);
          CompleteIfLogged();
        } else
          this._StageWithThrottle(path, offset, Kept(), OwedIntent(), appliedCount); // hold the block for the lagging copy
      }
      else if (!this._StageWithThrottle(path, offset, Kept(), OwedIntent(), appliedCount)) {
        // buffer full even after throttling: degrade to synchronous catch-up (FR-BACKP)
        mirroredNow = true;
        if (this._TryWriteRemaining(copies, appliedFlags, dataPath, bytes, length, offset)) {
          this._writeBuffer.Supersede(path, offset, length);
          CompleteIfLogged(); // OwedIntent ran in the condition above, so there is always one here
        }
        // else: the intent stays open — recovery reconciles the copies that never took the block
      }

      this._activity.Publish(ActivityKind.Write, path, length, toMember: copies.Count > 0 ? copies[0].Volume.DisplayName : null, reason: policy.ToString());
      // the mirrored copy is its own visible movement (FR-UI-MAP: the duplicate leg to the second member)
      if (mirroredNow && copies.Count > 1)
        this._activity.Publish(ActivityKind.Duplicate, path, length, fromMember: copies[0].Volume.DisplayName, toMember: copies[1].Volume.DisplayName, reason: "mirrored write");

      // coherency: a read after this write must return the new bytes (SAFE-COHERE)
      this._InvalidateChecksums(dataPath);
      this._cache.Pages.InvalidatePath(this._poolId, dataPath);
      this._cache.Metadata.InvalidatePath(this._poolId, path);
      if (!_IsStagedName(dataPath))
        this._NoteMissedWrite(path);

      this._writeWatch.Changed(path); // after the bytes landed: a copy racing this write sees it at its commit
      return length;
    } finally {
      // the lease's own dispose releases the lock; every copy has finished with the pooled buffer —
      // the quorum and catch-up writes are joined before they return
      if (rented != null)
        System.Buffers.ArrayPool<byte>.Shared.Return(rented);
    }
  }

  /// <param name="length">How many of <paramref name="bytes"/> to write — a pooled array is longer than its content.</param>
  private void _WriteOneCopy(PhysicalCopy copy, string path, byte[] bytes, int length, long offset) {
    this._BeginIo(copy.Volume.MemberId); // visible to the readiness selector while queued
    try {
      using var admission = this._queues.Enter(copy.Volume, IoKind.Write, length); // the device's queue, not the member's
      using var stream = copy.Volume.OpenWrite(path, copy.Shadow, false);
      stream.Seek(offset, SeekOrigin.Begin);
      stream.Write(bytes.AsSpan(0, length)); // a span: a stream that keeps what it is given has to copy it

      // Durability barrier per copy (SAFE-FSYNC) — except into a staging temp. A barrier there
      // makes nothing durable that a crash could keep: recovery deletes unpublished temps outright.
      // What must be durable is the content BEFORE the rename that makes it visible, and the
      // publish does exactly that, once per copy, however many writes the file took.
      if (!_IsStagedName(path))
        stream.Flush();
    } catch (Exception) {
      this._NoteMemberFault(copy.Volume.MemberId); // the next block prefers a storage that still works
      throw;
    } finally {
      this._EndIo(copy.Volume.MemberId);
    }
  }

  /// <summary>
  /// Lands the block on enough storages to satisfy the ack quorum: the preferred (ready-first)
  /// set writes in parallel; a member failing mid-write is substituted by the next copy holder
  /// so the driver's write still succeeds — its owed copy converges from the write cache later.
  /// Throws only when the quorum itself is unreachable.
  /// </summary>
  private void _WriteAckQuorum(IReadOnlyList<PhysicalCopy> copies, int requiredCopies, string path, byte[] bytes, int length, long offset, bool[] appliedFlags) {
    var target = Math.Min(requiredCopies, copies.Count);
    var errors = new Exception?[copies.Count];
    _ForEachIndex(target, _ParallelOver(copies, target), i => {
      try {
        this._WriteOneCopy(copies[i], path, bytes, length, offset);
        appliedFlags[i] = true;
      } catch (Exception e) {
        errors[i] = e;
      }
    });

    PoolFsException? lastError = null;
    foreach (var error in errors.Where(e => e != null))
      if (error is PoolFsException poolError)
        lastError = poolError;
      else
        throw error!;

    var succeeded = appliedFlags.Count(f => f);
    for (var i = target; i < copies.Count && succeeded < target; ++i)
      try {
        this._WriteOneCopy(copies[i], path, bytes, length, offset);
        appliedFlags[i] = true;
        ++succeeded;
        this._activity.Publish(ActivityKind.Recovery, path, length, toMember: copies[i].Volume.DisplayName,
          reason: "block redirected — a storage failed mid-write; its copy stays owed from the write cache");
      } catch (PoolFsException e) {
        lastError = e;
      }

    if (succeeded < target)
      throw lastError ?? new PoolFsException(PoolFsError.IoError, $"No storage accepted the block of '{path}'");
  }

  /// <summary>Best-effort application to every copy not yet holding the block; true = all copies have it now.</summary>
  private bool _TryWriteRemaining(IReadOnlyList<PhysicalCopy> copies, bool[] appliedFlags, string path, byte[] bytes, int length, long offset) {
    // count the copies that actually still owe the block: parallelising over the whole copy list
    // scheduled a task per copy even when all but one were already applied
    var pending = 0;
    for (var i = 0; i < copies.Count; ++i)
      if (!appliedFlags[i])
        ++pending;

    _ForEachIndex(copies.Count, _ParallelOver(copies, pending), i => {
      if (appliedFlags[i])
        return;

      try {
        this._WriteOneCopy(copies[i], path, bytes, length, offset);
        appliedFlags[i] = true;
      } catch (Exception) {
        // stays owed — the open journal intent covers it
      }
    });

    return appliedFlags.All(f => f);
  }

  /// <summary>
  /// FR-BACKP as a THROTTLE: the write cache must never drop a block that has not reached all
  /// available storages. When the budget is exhausted, THIS writer blocks while the oldest dirty
  /// files flush down to their storages, then retries — new blocks are only accepted once the
  /// evicted ones are safely written.
  /// </summary>
  private bool _StageWithThrottle(string path, long offset, byte[] bytes, long sequence, int durableCopies) {
    if (this._writeBuffer.StageWrite(path, offset, bytes, sequence, durableCopies))
      return true;

    foreach (var dirty in this._writeBuffer.DirtyPaths) {
      if (string.Equals(dirty, path, PoolPaths.PathComparison))
        continue;

      // the caller already holds THIS path's write lock; a second writer throttling in the
      // opposite direction would deadlock on a blocking acquire, so a path we cannot take
      // immediately is simply skipped — the next candidate frees budget just as well
      using (var lease = this._handles.TryAcquireWrite(dirty, TimeSpan.FromMilliseconds(50))) {
        if (lease == null)
          continue;

        this._FlushPathLocked(dirty); // blocking the writer IS the throttle
      }

      if (this._writeBuffer.StageWrite(path, offset, bytes, sequence, durableCopies))
        return true;
    }

    return this._writeBuffer.StageWrite(path, offset, bytes, sequence, durableCopies);
  }

  /// <summary>
  /// Refuses an ack when fewer copies are reachable than the folder's effective
  /// minCopiesBeforeAck (SAFE-LZ) — UNLESS degraded writes are accepted (the default,
  /// §10 SAFE-DEGRADE): one lost drive must not turn into a write outage while at least one
  /// durable copy is reachable. The shortfall stays owed and heals when the member returns.
  /// </summary>
  private void _RequireAckQuorum(string path, int reachableCopies) {
    var effective = ConfigResolver.ResolveForFolder(this._config, PoolPaths.GetParent(path));
    var required = ConfigValidator.EffectiveMinCopiesBeforeAck(effective.Write, effective.Duplication);
    if (reachableCopies >= required)
      return;

    // degrade ONLY for a transient shortfall (a member is actually missing) — a structural one
    // (e.g. an undurable remote backend that can never satisfy the quorum, SAFE-REMOTE) keeps
    // refusing: it would otherwise silently weaken durability forever
    // (a member back with a copy that missed a write is missing for this file until that is replaced)
    var memberMissing = this._members.Any(m => !m.Io.IsOnline) || this._missed.Of(path).Count > 0;
    if (memberMissing && reachableCopies >= 1 && (this._config.Resilience?.AcceptDegradedWrites ?? true)) {
      if (this._degradedAckWarned.TryAdd(path, 0)) {
        DriveBender.Logger($"[Warning]Degraded write on '{path}': only {reachableCopies} of the required {required} copies are reachable — proceeding; the owed copies heal automatically");
        this._activity.Publish(ActivityKind.Recovery, path, reason: $"degraded write — {reachableCopies}/{required} copies reachable");
      }

      return;
    }

    throw new PoolFsException(PoolFsError.Offline, $"Only {reachableCopies} of the required {required} copies of '{path}' are reachable — refusing to acknowledge (minCopiesBeforeAck)");
  }

  public void SetLength(NodeHandle handle, long length) {
    var staged = this._handles.TryGetPath(handle) is { } path && this._staging.ContainsKey(path) ? path : null;
    var before = staged != null ? this._LogicalLength(staged) : 0;
    try {
      this._SetLength(handle, length);
      if (staged != null)
        this._TruncatedTo(staged, length);
    } catch (PoolFsException) {
      if (staged != null)
        this._WriteFailed(staged, before, length); // the room it was to have did not arrive

      throw;
    }
  }

  /// <summary>
  /// Not through <see cref="SetLength"/>: a refusal there counts the range as bytes that failed to
  /// arrive, while a program that is refused room goes on and writes them.
  /// </summary>
  public void ReserveRoom(NodeHandle handle, long offset, long length) {
    if (offset < 0 || length <= 0 || offset > long.MaxValue - length)
      throw new PoolFsException(PoolFsError.InvalidArgument, "Not a range of a file");

    this._SetLength(handle, offset + length, (offset, length));
  }

  /// <summary>
  /// The room on every reachable copy, or on none. A disk that fails is left out as in a write, as long
  /// as one copy has the room; the healer makes its copy new. The times stay, as the content does: disks
  /// stamp a file they reserve room for, and a later stamp would pass for an edit.
  /// </summary>
  private void _ReserveOnCopies(string path, string dataPath, IReadOnlyList<PhysicalCopy> copies, (long Offset, long Length) room) {
    var wanted = new List<(PhysicalCopy Copy, FileMeta? Before, IReadOnlyList<(long Offset, long Length)> Missing)>();
    var touched = new List<(PhysicalCopy Copy, FileMeta? Before, IReadOnlyList<(long Offset, long Length)> Missing)>();
    var reserved = 0;
    PoolFsException? failure = null;

    foreach (var copy in copies.Where(c => c.Volume.IsOnline))
      _UnlessItFails(copy, () => {
        var before = copy.Volume.Stat(dataPath, copy.Shadow);
        wanted.Add((copy, before, _MissingRoom(copy, before?.Length ?? 0)));
      });

    // asked first: a disk told to find room it has not got may write out everything it holds before it says so,
    // and it knows nothing of the room its members keep free
    foreach (var disk in wanted.GroupBy(w => w.Copy.Volume.PhysicalVolumeId, StringComparer.OrdinalIgnoreCase)) {
      var volume = disk.First().Copy.Volume;
      var missing = disk.Sum(w => w.Missing.Sum(m => (decimal)m.Length)); // a program may ask for more than a long can add up
      if (volume.BytesTotal > 0 && missing > 0 && missing > volume.BytesFree - disk.Select(w => w.Copy.Volume.MemberId).Distinct().Sum(this._ReserveOf))
        throw new PoolFsException(PoolFsError.NoSpace, $"{volume.DisplayName} has no room for {missing:N0} more bytes of '{path}'");
    }

    try {
      foreach (var want in wanted)
        _UnlessItFails(want.Copy, () => {
          touched.Add(want);
          if (!want.Copy.Volume.TryReserveRoom(dataPath, want.Copy.Shadow, room.Offset, room.Length))
            throw _CannotReserve(want.Copy);

          _KeepWriteTime(want.Copy, want.Before);
          ++reserved;
        });

      if (reserved == 0)
        throw failure ?? new PoolFsException(PoolFsError.Offline, $"No copy of '{path}' is reachable");
    } catch (PoolFsException) {
      foreach (var (copy, before, missing) in touched)
        try {
          if (before is not { } meta)
            continue;

          foreach (var (offset, length) in missing.Where(m => m.Offset < meta.Length))
            copy.Volume.TryPunchHole(dataPath, copy.Shadow, offset, length); // was a hole, and this file is still ours alone
          copy.Volume.Truncate(dataPath, copy.Shadow, meta.Length); // frees what lies past the end
          _KeepWriteTime(copy, before);
        } catch (PoolFsException) {
          // given back when the file is next cut or removed
        }

      throw;
    }

    void _UnlessItFails(PhysicalCopy copy, Action action) {
      try {
        action();
      } catch (PoolFsException e) when (e.Error is PoolFsError.IoError or PoolFsError.Offline) {
        this._NoteMemberFault(copy.Volume.MemberId);
        failure = e;
      }
    }

    // What lies past the end is given back with a cut. A hole inside has to be known to be made again, and a
    // disk that cannot do that is not asked to fill it.
    IReadOnlyList<(long Offset, long Length)> _MissingRoom(PhysicalCopy copy, long size) {
      var (volume, shadow) = (copy.Volume, copy.Shadow);
      var missing = volume.MissingRoom(dataPath, shadow, room.Offset, room.Length);
      var mayHaveHoles = room.Offset < size && (missing is null ? volume.AllocatedBytes(dataPath, shadow) < size
        : (volume.Caps & BackendCaps.Sparse) == 0 && missing.Any(m => m.Offset < size));
      if (mayHaveHoles)
        throw _CannotReserve(copy);

      var pastEnd = Math.Max(room.Offset, size);
      return missing ?? (room.Offset + room.Length > pastEnd ? [(pastEnd, room.Offset + room.Length - pastEnd)] : []);
    }

    PoolFsException _CannotReserve(PhysicalCopy copy) => new(PoolFsError.NotSupported, $"{copy.Volume.DisplayName} cannot reserve room for '{path}'");

    void _KeepWriteTime(PhysicalCopy copy, FileMeta? before) {
      if (before is { } meta && (copy.Volume.Caps & BackendCaps.Timestamps) != 0)
        copy.Volume.SetTimestamps(dataPath, copy.Shadow, null, meta.LastWriteTimeUtc);
    }
  }

  private void _SetLength(NodeHandle handle, long length, (long Offset, long Length)? room = null) {
    this._RequireWritable();
    _RefuseWriteToSnapshotHandle(handle);
    var open = this._handles.Get(handle);
    _RefuseDeleted(open);
    if ((open.Access & AccessMode.Write) == 0)
      throw new PoolFsException(PoolFsError.AccessDenied, "Handle is not open for writing");
    if (length < 0)
      throw new PoolFsException(PoolFsError.InvalidArgument, "Negative length");

    using var gate = this._EnterNamespaceShared(); // before the lease, as in Write
    using var lease = this._handles.AcquireWrite(open.File.Path); // by PATH — see Read
    try {
      var path = lease.File.Path;
      if (this._stripes.TryGetValue(path, out var stripe)) {
        // copy tools announce the size before the first block: a stripe session only moves its end —
        // after moving to the storage group first, if the landing zone cannot hold that much
        this._RefuseIntoReserve(path, stripe.Finals.Select(f => f.Volume), () => length - stripe.Length);
        this._RehomeIfOutgrown(path, stripe, length);
        if (room is { } stripeRoom) {
          this._ReserveOnCopies(path, _StagedNameOf(path), [.. stripe.Finals.Select(f => new PhysicalCopy(f.Volume, f.Shadow))], stripeRoom);
          length = Math.Max(length, stripe.Length); // reserving inside the file never cuts it

          // the temps grow over their room now, or a later step that is refused would give this one back too
          foreach (var final in stripe.Finals.Where(f => f.Volume.IsOnline))
            try {
              if (final.Volume.Stat(final.Path, final.Shadow) is { } temp && temp.Length < length)
                _TruncateMember(final, length);
            } catch (PoolFsException) {
              this._NoteMemberFault(final.Volume.MemberId); // as above: the session goes on without this disk
            }
        }

        stripe.SetLength(length, _TruncateMember);
        this._cache.Pages.InvalidatePath(this._poolId, this._DataName(path));
        this._cache.Metadata.InvalidatePath(this._poolId, path);
        this._writeWatch.Changed(path);
        return;
      }

      // Truncating an existing file to nothing is how an overwrite begins, on every platform: the
      // replacement is written beside the old file, which stays until the publish replaces it
      if (length == 0 && this._TryBeginOverwriteLocked(path)) {
        this._cache.Pages.InvalidatePath(this._poolId, path);
        this._cache.Metadata.InvalidatePath(this._poolId, path);
        this._writeWatch.Changed(path);
        return;
      }

      this._PreserveIfPinned(path, wholeFileReplaced: false); // a handle opened before the snapshot, as in Write

      // already holding this file's lock through the handle — the locked core, never the
      // lease-taking shell, which would recurse on a NoRecursion lock
      this._FlushPathLocked(path); // pending buffered writes apply before the truncate so ordering stays linear
      var dataPath = this._DataName(path);
      if (!_IsStagedName(dataPath))
        this._NoteMissedWrite(path);

      var copies = this._placement.ResolveCopies(dataPath);
      if (copies.Count == 0)
        throw new PoolFsException(PoolFsError.NotFound, $"File vanished: {path}");

      this._RefuseIntoReserve(path, copies.Select(c => c.Volume), () => length - (copies[0].Volume.Stat(dataPath, copies[0].Shadow)?.Length ?? 0));
      if (room is { } wanted) {
        foreach (var copy in copies)
          WholeFilePublisher.SeparateIfLinked(copy.Volume, dataPath, copy.Shadow); // the room is for this file, not for the one it shares data with
        this._ReserveOnCopies(path, dataPath, copies, wanted);
        if (length <= (copies[0].Volume.Stat(dataPath, copies[0].Shadow)?.Length ?? 0))
          return; // inside the file: nothing it holds has changed
      }

      // Copy engines size a file before filling it, so every copied file passes through here once
      // while still a staging temp — where an intent recovers nothing (the temp is swept after a
      // crash) and the publish's flush commits the size along with the content.
      var staged = _IsStagedName(dataPath);
      var sequence = staged ? 0 : this._journal.LogIntent(JournalOp.Truncate, dataPath, length: length);
      foreach (var copy in copies) {
        WholeFilePublisher.SeparateIfLinked(copy.Volume, dataPath, copy.Shadow, keepBytes: length); // copy-on-write, of what survives the cut
        copy.Volume.Truncate(dataPath, copy.Shadow, length); // grows zero-filled or shrinks on all copies (FR-TRUNC)
      }

      // The new length reaches the disk before the intent is completed. A truncate owes the write
      // buffer nothing, so a later fsync found nothing to flush and returned at once: an application
      // that truncated, fsynced and lost power got the old length back on some copies and the new
      // one on others, with no open intent left to reconcile them. A staging temp needs none of this;
      // its publish makes every copy durable before the name appears.
      if (!staged)
        _ForEachCopy(copies, i => {
          var copy = copies[i];
          if ((copy.Volume.Caps & BackendCaps.DurableFlush) != 0)
            using (var stream = copy.Volume.OpenWrite(dataPath, copy.Shadow, false))
              stream.Flush();
        });

      this._journal.Complete(sequence, JournalOp.Truncate);
      if (!staged)
        this._NoteMissedWrite(path);

      this._InvalidateChecksums(dataPath);
      this._cache.Pages.InvalidatePath(this._poolId, dataPath);
      this._cache.Metadata.InvalidatePath(this._poolId, path);
      this._writeWatch.Changed(path);
    } finally {
      // the lease's own dispose releases the lock
    }
  }

  public void Flush(NodeHandle handle) {
    this._RequireMounted();
    if (handle.Value < 0)
      return; // nothing was ever owed on a read-only view of the past
    var open = this._handles.Get(handle);
    _RefuseDeleted(open);

    // one lease covers both steps: a publish that raced the flush could otherwise rename the
    // temp away between them and strand the just-flushed blocks
    using var namespaceHold = this._EnterNamespaceShared();
    using var lease = this._handles.AcquireWrite(open.File.Path);
    var path = lease.File.Path;
    this._FlushPathLocked(path); // fsync is an absolute durability barrier in every mode (SAFE-FSYNC)

    // fsync promises the data survives a crash — a staged file publishes NOW (temp → final);
    // without it the temp would be swept on recovery and the promised data lost
    if (this._staging.ContainsKey(path))
      this._PublishStagedLocked(path);
  }

  /// <summary>
  /// Applies every buffered mutation of a path durably to all its copies and completes
  /// the open journal intents. Idempotent; no-op for clean files.
  /// </summary>
  public void FlushPath(string path) {
    var normalized = PoolPaths.Normalize(path);
    // the owed-copy drain+apply must be ATOMIC against the read/write path: without this lease
    // the buffer could be drained (so the overlay stops covering the owed bytes) while a
    // concurrent read is routed to the copy that has not received them yet — serving pre-write
    // content — or an older op could land after a newer foreground write (SAFE-NOLOSS)
    using var namespaceHold = this._EnterNamespaceShared();
    using var lease = this._handles.AcquireWrite(normalized);
    this._FlushPathLocked(normalized);
  }

  /// <summary>The flush itself; the caller holds this path's write lease (or its handle lock).</summary>
  private void _FlushPathLocked(string normalized) {
    var drained = this._writeBuffer.Drain(normalized);
    if (drained == null) {
      this._CloseWriteSession(this._DataName(normalized)); // nothing owed: the session is already whole
      return;
    }

    var (ops, journalSequences, durableCopies, firstStagedUtc) = drained.Value;
    var dataName = this._DataName(normalized); // a staging file's owed blocks land in its temp physical

    // into a staging temp: no intent and no barrier — see the write path. The publish that makes the
    // temp visible makes every copy durable first, and a crash before it sweeps the temp regardless.
    var intoStaging = _IsStagedName(dataName);
    if (ops.Count > 0) {
      if (!intoStaging)
        this._NoteMissedWrite(normalized);

      var copies = this._placement.ResolveCopies(dataName);
      var volatileSequence = journalSequences.Count == 0 && copies.Count > 0 && !intoStaging
        ? this._journal.LogIntent(JournalOp.Write, dataName)
        : 0;

      try {
        foreach (var copy in copies) {
          if (!intoStaging)
            WholeFilePublisher.SeparateIfLinked(copy.Volume, dataName, copy.Shadow); // copy-on-write: a copy that was away may still share
          using var stream = copy.Volume.OpenWrite(dataName, copy.Shadow, false);
          foreach (var op in ops) {
            if (op.TruncateLength is { } truncateLength) {
              stream.SetLength(truncateLength);
              continue;
            }

            stream.Seek(op.Offset, SeekOrigin.Begin);
            stream.Write(op.Data!, 0, op.Data!.Length);
          }

          if (!intoStaging)
            stream.Flush(); // durability barrier per copy (SAFE-FSYNC)
        }
      } catch {
        // The drain above is destructive, and this buffer is the only record of what these copies
        // still need. One unwritable member — a full disk, a bad sector, one that dropped between
        // the resolve and the open — must not take the owed writes with it: put them back so the
        // owed-sync tries again.
        //
        // The intent opened for this attempt goes back WITH them rather than being completed. It
        // has to stay open, because the write did not reach every copy and that is precisely what
        // it records — but handing it to the restored buffer is what gets it closed later. Left
        // behind instead, each failed attempt would strand one more intent that nothing ever
        // completes: the journal grows without bound and every future mount replays them.
        this._writeBuffer.Restore(normalized, ops,
          volatileSequence != 0 ? [.. journalSequences, volatileSequence] : journalSequences,
          durableCopies, firstStagedUtc);
        throw;
      }

      if (!intoStaging)
        this._NoteMissedWrite(normalized);
      if (volatileSequence != 0)
        this._journal.Complete(volatileSequence, JournalOp.Write);
    }

    foreach (var sequence in journalSequences)
      this._journal.Complete(sequence, JournalOp.Write);

    this._InvalidateChecksums(dataName);
    this._cache.Pages.InvalidatePath(this._poolId, dataName);
    this._cache.Metadata.InvalidatePath(this._poolId, normalized);
    if (ops.Count > 0)
      this._writeWatch.Changed(normalized); // the owed copies changed only now: a job that read them before must hear it
    // a flush is a durability point: everything written in the session is on every copy
    this._CloseWriteSession(dataName);
  }

  /// <summary>
  /// Drains one clean, closed file from a fast-tier member down to capacity (FR-LZ-DRAIN):
  /// whole-file copy via temp + atomic rename under a journalled Drain intent, duplication
  /// re-established, then the fast-tier original is freed. Returns false when nothing is
  /// drainable right now.
  /// </summary>
  /// <summary>
  /// How long the drainer waits for the exclusive window in which it re-validates and frees the
  /// landing original. Short: losing the race costs one wasted copy and the file drains on a later
  /// pump, whereas waiting long would put the pump back behind foreground work.
  /// </summary>
  private static readonly TimeSpan _DRAIN_SWAP_WAIT = TimeSpan.FromSeconds(5);

  public bool DrainOneLandingFile() {
    if (this._mountOptions == null)
      return false;

    foreach (var landing in this._members.Where(m => m is { Role: MemberRole.Landing, Io.IsOnline: true }).Select(m => m.Io))
      foreach (var path in this._WalkFiles(landing)) {
        // claimed for the length of the move: concurrent drainers take different files
        if (!this._drainingPaths.TryAdd(path, 0))
          continue;

        try {
          if (this._DrainFile(landing, path))
            return true;
        } finally {
          this._drainingPaths.TryRemove(path, out _);
        }
      }

    return false;
  }

  /// <summary>Files being moved off the landing zone right now, and the storage disks they are going to.</summary>
  private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _drainingPaths = new(PoolPaths.PathComparer);
  private readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, byte> _drainTargets = new();

  /// <summary>
  /// Drains up to the fast tier's <c>drainConcurrency</c> files at once (default 2), each to a
  /// different storage disk: the configured value existed, was validated, and was never used — the
  /// drainer moved one file at a time whatever it said. Returns whether anything moved.
  /// </summary>
  public bool DrainLandingFiles() {
    var concurrency = Math.Max(1, this._config.Tiers?.GetValueOrDefault("fast")?.DrainConcurrency ?? 2);
    if (concurrency == 1)
      return this.DrainOneLandingFile();

    var moved = 0;
    Parallel.For(0, concurrency, _ => {
      if (this.DrainOneLandingFile())
        Interlocked.Increment(ref moved);
    });

    return moved > 0;
  }

  /// <summary>Moves one landing-zone file to storage; false when it was skipped (busy, gone, or nowhere to go).</summary>
  private bool _DrainFile(IVolumeIO landing, string path) {
    if (this._missed.Contains(path, landing.MemberId))
      return false; // an older version of the file: replaced by the healer, never moved down

    if (this._writeBuffer.IsDirty(path) || this._handles.IsOpen(path))
      return false; // only clean, closed files move (the balancer rule of §6.10 applies here too)

    // The pre-image is taken under the lease; the COPY is not.
    //
    // Holding the path exclusively across the whole copy-and-free sequence is the obvious
    // reading of SAFE-NOLOSS, and it was what this did — but a read lease is what serves a
    // foreground read, so every read of a file blocked for as long as the pool took to relocate
    // it. That is invisible while a drain is milliseconds and ruinous the moment it is not: a
    // member held to 64 KiB/s made an eight-megabyte file unreadable through the mount for over
    // two minutes, and a large file onto a slow disk does the same with no limit in sight.
    // Tiering is supposed to be transparent, and a file that cannot be read while the pool
    // moves it is not transparent, it is an outage on a timer.
    //
    // Safety does not rest on that lease and never did — it rests on the TOCTOU guard below,
    // which re-validates under a FRESH lease and throws the copy away if anything moved. The
    // lease across the copy only made that guard look like belt-and-braces. What must stay
    // exclusive is the window between re-validating and deleting the landing original, which
    // is now exactly what is held.
    //
    // A file a foreground op owns right now is skipped rather than waited on: the drainer must
    // never stall the pump.
    //
    // The whole move holds the namespace gate SHARED, so a folder rename cannot move this file's
    // folder mid-copy. It did, and the copy then recreated the OLD folder on the target — the
    // re-validation below threw the stale copy away but left the folder, so a renamed folder's
    // old name came back, empty, beside the new one. Cleaning such a folder up afterwards is not
    // safe: a user who renames "New folder" and makes another "New folder" gets exactly that
    // shape on purpose. A waiting rename abandons the copy at its next chunk instead.
    using var namespaceHold = this._EnterNamespaceShared();
    IVolumeIO? target;
    FileMeta? before;
    long size;
    long watch;
    using (var probe = this._handles.TryAcquireWrite(path, TimeSpan.Zero)) {
      if (probe == null)
        return false;

      if (this._writeBuffer.IsDirty(path) || this._handles.IsOpen(path))
        return false; // re-checked under the lease

      var copies = this._placement.ResolveCopies(path);
      var holders = copies.Select(c => c.Volume).ToArray();
      before = landing.Stat(path, false);
      if (before == null)
        return false; // moved or deleted since the walk listed it: nothing to drain, and nothing to create
      size = before.Value.Length;
      watch = this._writeWatch.Begin(path); // under the probe lease: no write is in flight as it starts
      // the storage disks other drains are writing to right now count as taken: concurrent moves go
      // to different disks, which is the point of running them concurrently
      var busy = this._members.Where(m => this._drainTargets.ContainsKey(m.Io.MemberId)).Select(m => m.Io);
      target = this._placement.ChooseDrainTarget(size, holders.Where(h => h.MemberId != landing.MemberId).Concat(busy));
    }

    try {
      if (target == null)
        return false;

      if (!this._drainTargets.TryAdd(target.MemberId, 0))
        return false; // another drain took that disk a moment ago: this file waits for the next pass

      try {
        return this._DrainTo(landing, path, target, before, size, watch);
      } finally {
        this._drainTargets.TryRemove(target.MemberId, out _);
      }
    } finally {
      this._writeWatch.End(path);
    }
  }

  /// <summary>The move itself, to a target this drain has claimed; the caller holds the namespace gate.</summary>
  private bool _DrainTo(IVolumeIO landing, string path, IVolumeIO target, FileMeta? before, long size, long watch) {
    var sequence = this._journal.LogIntent(JournalOp.Drain, path, memberId: target.MemberId);

    var parent = PoolPaths.GetParent(path);
    if (parent.Length > 0)
      target.EnsureFolder(parent, false);

    // Streamed through a fixed buffer, never held in RAM (SAFE-BIGFILE), and with no lease held,
    // so reads of the file are served throughout. The copy lands in a TEMP and only becomes the
    // storage copy through the commit below.
    //
    // It used to be published under the real name first and checked afterwards: if the file had
    // been opened or changed meanwhile, the drainer deleted the copy it had just published — without
    // the file's lease, and without dropping the cached copy list. An application that opened the
    // file in between had already been told about that copy, and its next write went to a file that
    // no longer existed: "file not found", mid-write, on a file nobody had deleted. Seen on CI while
    // the mover relocated files under a writer.
    //
    // Now the check comes FIRST, under the lease, and the rename and the freeing of the landing copy
    // happen under that same lease: a copy that must not be kept is only ever a temp, and nothing
    // can see the storage copy until the landing copy is gone and the copy list is fresh.
    HandleTable.PathLease? held = null;
    try {
      bool published;
      try {
        published = WholeFilePublisher.CopyBetween(landing, path, false, target, path, false,
          admit: this._AbandonForFolderRename(this._AdmitBulkBetween(landing, target)),
          commit: () => {
            held = this._CommitDrainedCopy(landing, path, before, watch);
            return held == null ? null : _NoRelease; // kept past the rename: the landing copy goes under it too
          });
      } catch (OperationCanceledException) {
        try {
          target.Delete(WholeFilePublisher.CopyTempOf(path), false);
        } catch (PoolFsException) {
          // an orphaned temp is swept on the next mount
        }

        this._journal.Complete(sequence, JournalOp.Drain);
        return true; // the pump comes straight back, after the rename, and finds the file by its new name
      }

      if (!published) {
        this._journal.Complete(sequence, JournalOp.Drain);
        return false; // opened, written or busy: try again on a later pump once the file settles
      }

      landing.Delete(path, false); // free the fast tier only after the durable capacity copy exists
      this._journal.Complete(sequence, JournalOp.Drain);
      this._InvalidateChecksums(path);
      this._Invalidate(path);
    } finally {
      held?.Dispose();
    }

    this._activity.Publish(ActivityKind.Drain, path, size, landing.DisplayName, target.DisplayName, "landing-zone drain");

    this._EnsureShadows(path, this._placement.ResolveCopies(path));
    this._Invalidate(path);
    DriveBender.Logger($" - Drained '{path}' from '{landing.DisplayName}' to '{target.DisplayName}' ({size} bytes)");
    return true;
  }

  /// <summary>All primary files on one member, walked raw (shadow containers and sidecars skipped).</summary>
  private IEnumerable<string> _WalkFiles(IVolumeIO member) {
    var stack = new Stack<string>();
    stack.Push("");
    while (stack.Count > 0) {
      var folder = stack.Pop();
      VolumeEntry[] entries;
      try {
        entries = [.. member.List(folder, false)];
      } catch (PoolFsException) {
        continue;
      }

      foreach (var entry in entries) {
        if (PoolPaths.IsHiddenName(entry.Name))
          continue;

        var childPath = folder.Length == 0 ? entry.Name : $"{folder}/{entry.Name}";
        if (entry.IsDirectory)
          stack.Push(childPath);
        else
          yield return childPath;
      }
    }
  }

  /// <summary>
  /// Requests a full duplication heal (FR-HEAL): the background HealJob enumerates every
  /// logical file and restores missing primaries/shadows incrementally. Triggered on mount,
  /// on member return, and by explicit repair operations; cheap to request repeatedly.
  /// </summary>
  public void RequestHeal() => Interlocked.Exchange(ref this._healScanRequested, 1);

  /// <summary>True while a heal scan or queued heal work is outstanding (test/observability hook).</summary>
  public bool HealPending => this._healScanRequested != 0 || this._healScan != null || !this._healQueue.IsEmpty;

  /// <summary>
  /// One bounded unit of heal work, driven by the scheduler: drains one queued path, or
  /// advances the enumeration a chunk. Never runs concurrently with itself (single pump).
  /// </summary>
  public bool HealStep() {
    if (this._mountOptions == null || this.IsReadOnly)
      return false; // a read-only mount must not mutate members — an explicit repair op can

    // something was left owed by an earlier pass: look again, but on a timer rather than at once,
    // because placement can be impossible for a long while (one disk and SAFE-PHYS) and a tight
    // retry would spend the pump on a file that cannot move
    if (this._healScan == null && this._healQueue.IsEmpty && this._clock() >= this._healRetryAtUtc) {
      this._healRetryAtUtc = DateTime.MaxValue;
      Interlocked.Exchange(ref this._healScanRequested, 1);
    }

    if (this._healQueue.TryDequeue(out var path))
      // Whether the QUEUE ADVANCED, which is not the same as whether a copy was made. Deciding a
      // file needs nothing is progress — it leaves the queue one shorter — and reporting that as
      // idle would let Quiesce stop with the rest of the batch still waiting. Only a path that was
      // PUT BACK reports false: nothing moved, and saying otherwise would make Quiesce, which pumps
      // until every job runs dry, spin on a file that is simply busy.
      return this._HealOne(path);

    var scan = this._healScan;
    if (scan == null) {
      if (Interlocked.Exchange(ref this._healScanRequested, 0) == 0)
        return false;

      this._healScan = scan = this._AllLogicalFiles().GetEnumerator();
    }

    // Defensive, and deliberately so: I could not make this throw. Walking the members catches
    // PoolFsException per folder and LocalVolumeIO materialises its listing inside its own guard,
    // so a drive yanked mid-enumeration already surfaces as the handled kind. A remote backend is
    // the plausible gap, and that is exactly the sort of thing this should not have to be right
    // about — because the failure mode is disproportionate. The enumerator is the only record of
    // where the scan had got to, and leaving a broken one in place would make every later call
    // throw on the same object: the healer stops for the life of the mount, one warning per pump
    // tick, with HealPending stuck true. Dropping it instead costs a rescan, and re-arming the
    // request is what makes that rescan happen.
    try {
      for (var enqueued = 0; enqueued < 64; ++enqueued) {
        if (!scan.MoveNext()) {
          this._healScan = null;
          scan.Dispose();
          return true;
        }

        this._healQueue.Enqueue(scan.Current);
      }
    } catch {
      this._healScan = null;
      scan.Dispose();
      Interlocked.Exchange(ref this._healScanRequested, 1); // start again rather than stop for good
      throw;
    }

    return true;
  }

  /// <summary>
  /// Restores one file to its duplication level: promotes a surviving shadow when the primary
  /// is gone, then creates missing copies via temp + atomic rename under a journalled intent
  /// (SAFE-DUP). Active files are skipped — they converge through the write path.
  /// </summary>
  private bool _HealOne(string normalized) {
    using var namespaceHold = this._EnterNamespaceShared(); // as the drainer: its target folders must not outlive a rename
    if (this._staging.ContainsKey(normalized) || this._writeBuffer.IsDirty(normalized) || this._handles.IsOpen(normalized)) {
      // Busy right now — but PUT IT BACK. Dropping it here means a file that merely happened to be
      // open when the healer reached it is never healed at all, because nothing enumerates it again
      // until the next full scan (a mount, or a member changing state). A file being written is
      // exactly the kind that most wants its copies restored. The re-queue cannot grow without
      // bound: one entry goes out and one comes back, and the guard above is a few dictionary
      // lookups, so a permanently open file costs one cheap check per pump tick.
      this._healQueue.Enqueue(normalized);
      return false;
    }

    // The guards above are a TOCTOU check, so the pre-image is taken under the lease: without it a
    // file that goes active right after them would be republished from a stale source over
    // acknowledged data (SAFE-NOLOSS). Never wait — a busy file heals later.
    //
    // What the lease does NOT cover any more is the copying. It used to, and that made every read
    // of a file wait for the pool to finish duplicating it: a read takes a read lease on the same
    // path, so it queued behind the healer for the whole transfer — 17.4 seconds on a 24 MiB file
    // to a member held to 1 MiB/s, with a complete untouched copy on another member the entire
    // time. The promise the lease exists to keep is that no stale image is ever PUBLISHED, and that
    // is kept where it belongs, at the publish: the copy streams into a staging file unlocked and
    // the rename happens under a fresh lease that re-validates first (see the commit gate below).
    IReadOnlyList<PhysicalCopy> copies;
    PhysicalCopy? source;
    int duplication;
    List<IVolumeIO> holders;
    bool hasPrimary;
    long size;
    using (var lease = this._handles.TryAcquireWrite(normalized, TimeSpan.Zero)) {
      if (lease == null) {
        this._healQueue.Enqueue(normalized); // somebody else holds it; still owed
        return false;
      }

      if (this._staging.ContainsKey(normalized) || this._writeBuffer.IsDirty(normalized) || this._handles.IsOpen(normalized)) {
        this._healQueue.Enqueue(normalized); // re-checked under the lease, and it went active
        return false;
      }

      // a copy that missed a write exists, but it is not one of the copies the file is owed
      if (!this._SettleMissedLocked(normalized)) {
        this._healRetryAtUtc = this._clock() + _HEAL_RETRY_DELAY;
        return true;
      }

      copies = this._placement.ResolveCopies(normalized);
      if (copies.Count == 0)
        return true; // gone (deleted while queued) — nothing owed, and the queue is one shorter

      duplication = this._placement.DuplicationLevelFor(PoolPaths.GetParent(normalized));
      holders = copies.Select(c => c.Volume).Distinct().ToList();
      hasPrimary = copies.Any(c => !c.Shadow);
      if (hasPrimary && holders.Count >= duplication)
        return true; // already whole — deciding that IS the work

      // a readable source copy, chosen by failover — never materialised in RAM (SAFE-BIGFILE)
      source = copies.FirstOrDefault(c => _CanRead(c.Volume, normalized, c.Shadow));
      if (source == null)
        return true; // no readable source right now; a member coming back re-scans anyway

      size = _StatAnyCopy(copies, normalized)?.Length ?? 0;
    }

    if (!hasPrimary) {
      // Promote: the shadow's member gets a primary so the file survives shadow-container loss.
      //
      // This one keeps the lease across the whole sequence, on purpose. It is not a copy followed
      // by a publish but a copy followed by a DELETE of the source shadow, and the two have to look
      // atomic to anything else touching the path — a gate around the rename alone would leave the
      // delete outside it. It is also the rare case (no primary survives at all) and the cheap one
      // (both ends are the same member), so what it can block is bounded in a way the cross-member
      // duplication below is not.
      var survivor = copies[0];
      using var promoteLease = this._handles.TryAcquireWrite(normalized, TimeSpan.Zero);
      if (promoteLease == null) {
        this._healQueue.Enqueue(normalized); // went active; still owed, so put it back
        return false;
      }


      var sequence = this._journal.LogIntent(JournalOp.ShadowCreate, normalized, memberId: survivor.Volume.MemberId);
      WholeFilePublisher.CopyBetween(survivor.Volume, normalized, true, survivor.Volume, normalized, false,
        admit: this._AdmitBulkBetween(survivor.Volume, survivor.Volume));
      survivor.Volume.Delete(normalized, true);
      this._journal.Complete(sequence, JournalOp.ShadowCreate);

      // AT ONCE, not at the end of the heal. The promote has just moved this file's only copy from
      // the shadow container to the primary, and the placement cache still describes the copy that
      // was deleted a line ago. Anything reading in the meantime resolves to a file that is no
      // longer there and fails — with the real, complete copy sitting beside it. The rest of this
      // method can be a cross-member copy of many gigabytes at whatever rate the member allows, so
      // "the end of the heal" is not a moment, it is minutes.
      this._Invalidate(normalized);
      this._activity.Publish(ActivityKind.Recovery, normalized, size, toMember: survivor.Volume.DisplayName, reason: "primary restored from surviving shadow");
      source = survivor with { Shadow = false };
    }

    while (holders.Count < duplication) {
      var target = this._placement.ChooseShadowTarget(size, holders);
      if (target == null) {
        // Nowhere to put it THIS INSTANT — a member still reading as offline, a watermark, or one
        // disk and SAFE-PHYS. Ask for another look later instead of dropping the file: the queue
        // is not re-walked on its own, so a break alone left this copy owed for the life of the
        // mount. Scheduling rather than re-queueing keeps a genuinely unplaceable file from
        // spinning the pump.
        this._healRetryAtUtc = this._clock() + _HEAL_RETRY_DELAY;
        break;
      }

      var sequence = this._journal.LogIntent(JournalOp.ShadowCreate, normalized, memberId: target.MemberId);
      target.EnsureFolder(PoolPaths.GetParent(normalized), true);
      var from = source!;
      var watch = this._writeWatch.Begin(normalized); // before the source is read: any write from here on is seen
      var before = from.Volume.Stat(normalized, from.Shadow);
      bool published;
      try {
        published = WholeFilePublisher.CopyBetween(from.Volume, normalized, from.Shadow, target, normalized, true,
          admit: this._AbandonForFolderRename(this._AdmitBulkBetween(from.Volume, target)),
          commit: () => this._CommitHealedCopy(normalized, from, before, watch));
      } catch (OperationCanceledException) {
        // a folder rename is waiting: give way at once. The file is about to live under another
        // name, so re-queueing THIS path would find nothing — ask for a rescan instead.
        try {
          target.Delete(WholeFilePublisher.CopyTempOf(normalized), true);
        } catch (PoolFsException) {
          // an orphaned temp is swept on the next mount
        }

        this._journal.Complete(sequence, JournalOp.ShadowCreate);
        Interlocked.Exchange(ref this._healScanRequested, 1);
        return true;
      } finally {
        this._writeWatch.End(normalized);
      }

      this._journal.Complete(sequence, JournalOp.ShadowCreate);
      if (!published) {
        // The file moved on under us and the staged copy was dropped, so this file is STILL under
        // its duplication level. Losing the race is not a reason to stop owing the copy: without
        // re-queueing, an overwrite that happens to land mid-heal leaves the pool permanently
        // short one copy while believing it converged.
        this._healQueue.Enqueue(normalized);
        break;
      }

      this._activity.Publish(ActivityKind.Duplicate, normalized, size,
        fromMember: from.Volume.DisplayName, toMember: target.DisplayName,
        reason: $"healed to duplication level {duplication}");
      Interlocked.Increment(ref this._copiesHealed);
      holders.Add(target);
    }

    this._Invalidate(normalized);
    return true;
  }

  /// <summary>
  /// Decides whether a staged heal copy may be published, and holds the path exclusive while it is.
  ///
  /// Returns the lease to publish under, or null to discard the staged copy. Null on any sign that
  /// the image is no longer current: the path went active (staged, dirty, or open — the write path
  /// owns it and will duplicate it itself), the lease cannot be taken at once, or the source copy
  /// changed size or mtime while it was being read. The last is the one that matters: a copy taken
  /// from a file that has since been rewritten is exactly the "stale image published over
  /// acknowledged data" the healer must never produce.
  ///
  /// Declining costs one wasted copy and nothing else — the file is still at its old duplication
  /// level, and the next heal pass picks it up.
  /// </summary>
  private IDisposable? _CommitHealedCopy(string normalized, PhysicalCopy source, FileMeta? before, long watch) {
    if (this._staging.ContainsKey(normalized) || this._writeBuffer.IsDirty(normalized) || this._handles.IsOpen(normalized))
      return null;

    var lease = this._handles.TryAcquireWrite(normalized, TimeSpan.Zero);
    if (lease == null)
      return null;

    // re-checked under the lease, then the source itself — and whether anything wrote to the file
    // while it was copied, which its size and time cannot be trusted to show
    var after = source.Volume.Stat(normalized, source.Shadow);
    if (this._staging.ContainsKey(normalized) || this._writeBuffer.IsDirty(normalized) || this._handles.IsOpen(normalized)
        || this._writeWatch.Changed(normalized, watch)
        || after is not { } now || before is not { } was
        || now.Length != was.Length || now.LastWriteTimeUtc != was.LastWriteTimeUtc) {
      lease.Dispose();
      return null;
    }

    // The copy list is refreshed BEFORE the lease goes. Released first, a write landing in between
    // still went by the cached list — the old copies only — and never reached the copy just made,
    // which then read back its old bytes: an acknowledged write, rolled back on every read served
    // from the new copy. Found by healing a missing copy while the file was rewritten.
    return new _InvalidateThenRelease(this, normalized, lease);
  }

  private sealed class _InvalidateThenRelease(PoolFileSystem fs, string path, IDisposable lease) : IDisposable {
    public void Dispose() {
      try {
        fs._Invalidate(path);
      } finally {
        lease.Dispose();
      }
    }
  }

  /// <summary>
  /// Decides whether a drained copy may be published, and takes the path's lease for it — held by
  /// the drainer across the rename AND the freeing of the landing copy. Null, and no lease, when the
  /// file is open, dirty or no longer what was copied: the temp is then discarded.
  /// </summary>
  private HandleTable.PathLease? _CommitDrainedCopy(IVolumeIO landing, string path, FileMeta? before, long watch) {
    var lease = this._handles.TryAcquireWrite(path, _DRAIN_SWAP_WAIT);
    if (lease == null)
      return null;

    var after = landing.Stat(path, false);
    if (this._writeBuffer.IsDirty(path) || this._handles.IsOpen(path) || this._writeWatch.Changed(path, watch)
        || after is not { } now || before is not { } was
        || now.Length != was.Length || now.LastWriteTimeUtc != was.LastWriteTimeUtc) {
      lease.Dispose();
      return null;
    }

    return lease;
  }

  /// <summary>Handed to the publisher in place of a lease the caller keeps for longer.</summary>
  private static readonly IDisposable _NoRelease = new NoRelease();

  private sealed class NoRelease : IDisposable {
    public void Dispose() { }
  }

  /// <summary>True when a copy is currently readable (member online and the file present) — a cheap failover probe.</summary>
  private static bool _CanRead(IVolumeIO volume, string normalized, bool shadow) {
    try {
      return volume.IsOnline && volume.FileExists(normalized, shadow);
    } catch (PoolFsException) {
      return false;
    }
  }

  /// <summary>Every logical file across all online members — primaries and shadow-only survivors alike.</summary>
  private IEnumerable<string> _AllLogicalFiles() {
    var seen = new HashSet<string>(PoolPaths.PathComparer);
    foreach (var member in this._Online.ToArray()) {
      var stack = new Stack<string>();
      stack.Push("");
      while (stack.Count > 0) {
        var folder = stack.Pop();
        VolumeEntry[] entries;
        try {
          entries = [.. member.List(folder, false)];
        } catch (PoolFsException) {
          continue;
        }

        foreach (var entry in entries) {
          if (PoolPaths.IsHiddenName(entry.Name))
            continue;

          var childPath = folder.Length == 0 ? entry.Name : $"{folder}/{entry.Name}";
          if (entry.IsDirectory) {
            stack.Push(childPath);
            continue;
          }

          if (seen.Add(childPath))
            yield return childPath;
        }

        VolumeEntry[] shadows;
        try {
          shadows = member.FolderExists(folder, true) ? [.. member.List(folder, true)] : [];
        } catch (PoolFsException) {
          shadows = [];
        }

        foreach (var entry in shadows) {
          if (entry.IsDirectory || PoolPaths.IsHiddenName(entry.Name))
            continue;

          var childPath = folder.Length == 0 ? entry.Name : $"{folder}/{entry.Name}";
          if (seen.Add(childPath))
            yield return childPath;
        }
      }
    }
  }

  /// <summary>
  /// The application has closed its last handle on this file, even though the host filesystem
  /// driver may keep the handle alive for a while yet (SAFE-DUP).
  ///
  /// WinFsp sends CLEANUP at this moment and CLOSE only when the kernel releases the file object,
  /// which it defers — often until unmount. Until this is recorded, the file still counts as open,
  /// and the drainer and the healer both skip open files, so a file written by a long-running
  /// application would never be drained to capacity nor healed back to its duplication level. That
  /// is a durability loss rather than a delay: the owed second copy is never made while the
  /// application that wrote the file keeps running.
  /// </summary>
  public void MarkApplicationClosed(NodeHandle handle) {
    // As Close: this can publish, and a publish takes the file off the staging list before it renames
    // the temp on each member. A folder rename landing in between would see no staged child, carry the
    // temp away with the folder, and leave it a temp for good — which recovery deletes.
    using var namespaceHold = this._EnterNamespaceShared();
    var wrote = this._handles.TryGet(handle) is { } open && (open.Access & AccessMode.Write) != 0;
    this._handles.MarkApplicationClosed(handle);
    if (this._handles.TryGet(handle) is { File.Deleted: true })
      return; // the file is gone

    // publication hangs off "no application still has it open", which is exactly what just changed
    var path = this._handles.TryGetPath(handle);
    if (path == null)
      return;

    if (this._staging.ContainsKey(path) && !this._handles.IsOpen(path) && !this._DefersPublish(path) && !this._QueuesPublish(path))
      this._PublishStaged(path);

    if (wrote)
      this._RememberSettledSize(path);
  }

  public void Close(NodeHandle handle) {
    if (handle.Value < 0) {
      this._snapshotHandles.TryRemove(handle.Value, out _);
      return;
    }

    using var namespaceHold = this._EnterNamespaceShared(); // a close can publish, and publishing writes under the path

    var open = this._handles.Get(handle);
    if (open.File.Deleted) {
      this._handles.Close(handle); // the file is gone: nothing to publish, nothing to settle
      return;
    }

    var path = open.File.Path;
    var wrote = (open.Access & AccessMode.Write) != 0;
    this._handles.Close(handle);

    // a file deleted while open: its last handle takes it along
    if (open.File.RemoveAtLastClose) {
      if (HandleTable.IsLastHandleGone(open.File))
        this._RemoveDeletedOpenFile(path);
      return;
    }

    // the last writer is done: complete the file's edit session. Under the file's write lease, so a
    // write still in flight on another handle finishes first and cannot end up outside any intent.
    if (wrote && this._writeSessions.ContainsKey(this._DataName(path)))
      using (this._handles.AcquireWrite(path))
        if (!this._handles.IsOpenForWrite(path))
          this._CloseWriteSession(this._DataName(path));

    // last handle gone: publish the staged temp to its final name — the atomic rename is the
    // LAST action before the Create journal intent completes (FR-STAGED-WRITE)
    if (this._staging.ContainsKey(path) && !this._handles.IsOpen(path) && !this._DefersPublish(path) && !this._QueuesPublish(path))
      this._PublishStaged(path);

    if (wrote) {
      this._RememberSettledSize(path);
      if (!this._handles.IsOpenForWrite(path))
        this._blocks.Enqueue(path); // indexed once its publish and owed copies have settled
    }
  }

  /// <summary>
  /// Brings the shadow namespace's remembered size for a path up to what the file actually became.
  ///
  /// The shadow entry is recorded when a file is CREATED, and at that moment its length is zero.
  /// Only a stat that MISSES the metadata cache ever refreshes it, so a file that is written, closed
  /// and never looked at again keeps a remembered length of zero for its whole life. That number is
  /// invisible until it is the only one left — and then it is the one `retain-metadata` answers
  /// with, so losing the disk under such a file reports it as EXISTING AND EMPTY. A whole-file read
  /// then returns no bytes and SUCCEEDS, which is the worst shape a storage pool can fail in: the
  /// application is not told anything went wrong and writes the emptiness onward.
  ///
  /// Doing this once per write handle rather than once per write is what keeps it off the hot path —
  /// a close already flushes and may publish, so one stat beside that is noise.
  /// </summary>
  private void _RememberSettledSize(string normalized) {
    try {
      using var lease = this._handles.AcquireRead(normalized);
      if (this._StatUncached(normalized) is not { } settled)
        return; // deleted, or its member left before we got here — the old entry is no worse

      var logical = this._OverlayMeta(normalized, settled);
      this._shadow.Record(normalized,
        new(logical.IsDirectory ? NodeKind.Directory : NodeKind.File, logical.Length, logical.LastWriteTimeUtc));
    } catch (PoolFsException) {
      // remembering a size is best effort; it must never turn a successful close into a failure
    }
  }

  /// <summary>
  /// Publishes a staged file: flushes its buffered blocks into the temp physical, atomically
  /// renames temp → final on every copy, and only then completes the Create intent. Until this
  /// ran, the file never looked fully written on any physical disk.
  /// </summary>
  private void _PublishStaged(string normalized) {
    using var lease = this._handles.AcquireWrite(normalized);
    this._PublishStagedLocked(normalized);
  }

  /// <summary>The publication itself; the caller holds this path's write lease.</summary>
  private void _PublishStagedLocked(string normalized) {
    if (!this._staging.ContainsKey(normalized))
      return;

    // a file that could not be written whole is not published: a new one never appears half-written,
    // and an overwrite's replacement leaves the old file where it was
    if (this._HasMissingBytes(normalized)) {
      var replacing = this._overwrites.ContainsKey(normalized);
      this._DiscardStagedLocked(normalized);
      this._Invalidate(normalized);
      if (!replacing)
        this._shadow.Remove(normalized);

      var outcome = replacing ? "the previous version is kept" : "it is not published";
      DriveBender.Logger($"[Warning]'{normalized}' could not be written whole; {outcome}");
      this._activity.Publish(ActivityKind.Write, normalized, reason: $"a write failed and was never repeated: {outcome}");
      return;
    }

    // a striped file's finals are filled before anything is made durable or renamed, and only
    // those it vouches for are published
    IReadOnlyList<PhysicalCopy>? striped = null;
    var healAfter = false;
    if (this._stripes.TryRemove(normalized, out var stripe)) {
      (striped, healAfter) = this._CompleteStripe(normalized, stripe);
      this._completedStripes[normalized] = (striped, healAfter); // until the publish succeeds
    } else if (this._completedStripes.TryGetValue(normalized, out var completed)) {
      // a retry: only the finals that were whole, and of those only the ones still waiting for the
      // rename (an earlier attempt may have renamed some before it failed)
      var stagedTemp = _StagedNameOf(normalized);
      (striped, healAfter) = ([.. completed.Whole.Where(c => c.Volume.IsOnline && c.Volume.FileExists(stagedTemp, c.Shadow))], completed.HealAfter);
    }

    this._FlushPathLocked(normalized); // owed blocks land in the temp physical first (mapping still active)
    if (!this._staging.TryRemove(normalized, out var createSequence)) {
      this._completedStripes.TryRemove(normalized, out _);
      return; // another thread published concurrently
    }

    var stagedName = _StagedNameOf(normalized);

    // A staged create is not journaled, because nothing existed at the final name to be torn. If
    // something does NOW — another client created and published the same name in between — this
    // publish replaces a visible file copy by copy, and a crash between two of those renames would
    // leave copies that disagree. That is exactly what the intent is for, so it is logged, durably,
    // before the first rename: the same guarantee every staged create used to pay for up front.
    //
    // Both of these sit inside the try, with the renames: the entry taken off the staging list above
    // is the only record that a temp waits to be published, and a journal append or a bin copy that
    // throws used to take it along. The application was told its save had failed, or on Windows was
    // told nothing at all, and the next mount swept the temp as an abandoned write.
    try {
      // Under the FINAL name: that is where a crash between two renames leaves copies that disagree
      // (some renamed, some still the old file), and what recovery has to reconcile. Logged under the
      // temp name, recovery looked at the temps it was about to sweep anyway and left the real copies
      // divergent for good wherever no checksum database was there to notice.
      var replaced = this._placement.ResolveCopies(normalized);
      if (createSequence == 0 && replaced.Count > 0)
        createSequence = this._journal.LogIntent(JournalOp.Create, normalized);

      // the version this publish replaces (an overwrite's original, or a file another client
      // published at the name meanwhile) goes to the recycle bin first, where the bin is on
      this._KeepReplacedInBin(normalized, replaced);

      // the name's block indexes describe what is about to be replaced: gone before the first rename
      this._blocks.Changed(normalized);

      var copies = striped ?? this._placement.ResolveCopies(stagedName);

      // Content first, name second: writes into the temp skipped their barriers, so each copy is
      // made durable here, BEFORE the rename can make it visible. Renaming first would let a power
      // cut publish a name whose bytes never reached the disk — the textbook way to lose a file
      // that an application was told had been saved.
      // in parallel: each copy's barrier is a wait on its own disk queue, and there is no ordering
      // between copies to preserve — only between every copy's content and any rename
      _ForEachCopy(copies, i => {
        var copy = copies[i];
        if ((copy.Volume.Caps & BackendCaps.DurableFlush) != 0)
          using (var stream = copy.Volume.OpenWrite(stagedName, copy.Shadow, false))
            stream.Flush();
      });

      // One after another, deliberately: renaming the copies in parallel was measured and bought
      // nothing (the members shared a disk, and the renames queued there either way).
      foreach (var copy in copies)
        copy.Volume.AtomicReplace(stagedName, normalized, copy.Shadow);

      // A member that came back while the replacement was being written holds the version before it,
      // and no temp to rename over that. Nor has one that is still away. Neither is a copy now.
      if (copies.Count > 0 && (replaced.Count > 0 || this._missed.Of(normalized).Count > 0)) {
        this._NoteMissedWrite(normalized);
        foreach (var old in replaced)
          if (!copies.Any(c => c.Volume.MemberId == old.Volume.MemberId && c.Shadow == old.Shadow))
            this._missed.Add(normalized, old.Volume.MemberId);

        foreach (var copy in copies)
          if (!this._missed.IsAway(copy.Volume.MemberId) && !_CanRead(copy.Volume, normalized, !copy.Shadow))
            this._missed.Remove(normalized, copy.Volume.MemberId);

        healAfter |= this._missed.Of(normalized).Count > 0;
      }
    } catch {
      // The entry removed above is the only record that this path has a temp waiting to become
      // real, and the rename is done once per copy — so one that throws (a member that dropped, a
      // full disk, a bad sector) used to take that record with it. Some copies could already carry
      // the final name and some still the temp, the create's intent stayed open, and nothing in the
      // running pool would ever finish the job: a clean unmount published nothing, because the
      // publish list no longer mentioned it.
      //
      // Put it back so the next Close, or the unmount, tries again. The retry is safe and needs no
      // bookkeeping of its own: ResolveCopies lists the copies that still HAVE the staged name, so
      // the ones already renamed are simply not in it — which is exactly why the cache has to be
      // dropped here, the copy set having changed part-way through.
      this._Invalidate(stagedName);
      this._staging[normalized] = createSequence;
      this._RequeueClosed(normalized); // whoever ran this publish, the file must not wait for a later touch
      throw;
    }

    this._completedStripes.TryRemove(normalized, out _);
    this._overwrites.TryRemove(normalized, out _);
    this._failedRanges.TryRemove(normalized, out _);
    this._integrity.RenameFile(stagedName, normalized);
    this._journal.Complete(createSequence, JournalOp.Create);
    this._Invalidate(stagedName);
    this._Invalidate(normalized);
    this._cache.Pages.InvalidatePath(this._poolId, stagedName);
    this._activity.Publish(ActivityKind.Write, normalized, 0, reason: "staged file published (temp → final)");
    this._writeWatch.Changed(normalized);
    if (healAfter)
      this._healQueue.Enqueue(normalized); // the copies beyond the ack count, made from the published file
  }

  #endregion

  /// <summary>
  /// Aggregate statistics: shared physical volumes counted once, reserves subtracted
  /// (FR-STAT, FR-SPACE-SHARED). Members whose backend cannot report capacity signal it
  /// with BytesTotal == 0 and are excluded from the aggregate — never counted as zero or
  /// infinite (documented FR-STAT convention).
  /// </summary>
  public FsStatistics StatFs() {
    this._RequireMounted();
    long free = 0, total = 0;
    foreach (var group in this._members.Where(m => m.Io.IsOnline).GroupBy(m => m.Io.PhysicalVolumeId, StringComparer.OrdinalIgnoreCase)) {
      var io = group.First().Io;
      if (io.BytesTotal == 0)
        continue; // capacity unknown (remote service) — excluded from the aggregate

      var reserved = group.Sum(m => this._ReserveOf(m.Io.MemberId));
      free += Math.Max(0, io.BytesFree - reserved);
      total += io.BytesTotal;
    }

    return new(total, free, this._cache.Pages.BlockSize);
  }

}
