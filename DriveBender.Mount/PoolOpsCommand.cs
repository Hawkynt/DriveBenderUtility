using DivisonM.Backends;
using DivisonM.Vfs;
using DivisonM.Vfs.Changes;
using DivisonM.Vfs.Engine;

namespace DivisonM.Mount;

/// <summary>
/// Administrative pool operations that work on the member set directly (no mount needed):
/// health check/correct (G16) and media lifecycle — restore, remove-media, replace-media
/// (§1.1). Builds the engine members the same way the mount host does.
/// </summary>
internal static class PoolOpsCommand {

  /// <summary>Refused: the operation was not attempted and nothing was changed.</summary>
  private const int ExitError = 1;


  /// <summary>
  /// Charges a member for a chunk of copying against the limits its manifest entry carries.
  ///
  /// These verbs run against an UNMOUNTED pool, so there is no engine to borrow a limiter from and
  /// one is built here from the same manifest the mount would read. Skipping it would mean the very
  /// operations an operator most wants held down — a replace copies a whole disk — are the only
  /// ones that ignore the limit, and only when run from the CLI, which is where they usually are.
  /// </summary>
  private static Action<IVolumeIO, long> _Limiter(PoolConfig config, IReadOnlyList<(PoolMemberDefinition def, IVolumeIO io)> online) {
    var queues = new VolumeQueues(config, online.ToDictionary(m => m.def.MemberId, m => m.def.Role));
    queues.SetThrottles(online.Select(m => (m.def.MemberId, m.def.EffectiveLimits)));
    return (member, bytes) => queues.Enter(member, IoKind.Background, bytes).Dispose();
  }

  private static (PoolRef pool, IReadOnlyList<(PoolMemberDefinition def, IVolumeIO io)> online, int duplication, bool allowSamePhysical, Action<IVolumeIO, long> admit) _Open(
    IHostEnvironment host, IPoolProvider provider, BackendMemberResolver remoteResolver, string poolNameOrId) {
    var pools = provider.Discover();
    var pool = Guid.TryParse(poolNameOrId, out var id)
      ? pools.FirstOrDefault(p => p.PoolId == id)
      : pools.FirstOrDefault(p => p.Name.Equals(poolNameOrId, StringComparison.OrdinalIgnoreCase));
    if (pool == null)
      throw new ManifestException($"No pool '{poolNameOrId}'");

    var health = provider.Inspect(pool);
    var online = health.OnlineMembers.Select(m => {
      var def = pool.Manifest.FindMember(m.MemberId)!;
      IVolumeIO io = MemberSchemes.IsRemoteMember(def)
        ? remoteResolver.OpenVolume(def)
        : new LocalVolumeIO(m.MemberId, m.Label ?? m.ResolvedPath, m.ResolvedPath, m.PhysicalVolumeId);
      return (def, io);
    }).ToArray();

    var config = ConfigResolver.ResolveEffective(
      host.FileExists(Path.Combine(host.ConfigRoot, "config.json")) ? host.ReadAllText(Path.Combine(host.ConfigRoot, "config.json")) : null,
      pool.Manifest.Defaults?.GetRawText());
    return (pool, online, Math.Max(1, config.Duplication ?? 1), config.Placement?.ShadowNeverSamePhysical == false, _Limiter(config, online));
  }

  /// <summary>The duplication level of each folder: folders may ask for more or fewer copies than the pool.</summary>
  private static Func<string, int> _LevelsOf(IHostEnvironment host, PoolRef pool) {
    var globalPath = Path.Combine(host.ConfigRoot, "config.json");
    var config = ConfigResolver.ResolveEffective(host.FileExists(globalPath) ? host.ReadAllText(globalPath) : null, pool.Manifest.Defaults?.GetRawText());
    return folder => Math.Max(1, ConfigResolver.ResolveForFolder(config, folder).Duplication ?? 1);
  }

  /// <summary>Logs what is done to a pool that is not mounted; of a mounted one its own process keeps the log.</summary>
  private static ChangeRecorder _Recorder(IHostEnvironment host, MountRegistry registry) => new(host.ConfigRoot, registry.Actor);

  /// <summary>Each online member's role, so the moving service knows which members are idle (fill first) and read-only (never).</summary>
  private static IReadOnlyDictionary<Guid, MemberRole> _RolesOf(IReadOnlyList<(PoolMemberDefinition def, IVolumeIO io)> online)
    => online.ToDictionary(m => m.io.MemberId, m => m.def.Role);

  /// <summary>Runs the health scan (optionally deep / correcting) and returns the structured report — shared by the CLI verb and the daemon's API.</summary>
  public static HealthReport RunHealth(IHostEnvironment host, IPoolProvider provider, BackendMemberResolver remoteResolver, string poolNameOrId, bool fix, bool deep = false) {
    var (pool, online, duplication, allowSamePhysical, admit) = _Open(host, provider, remoteResolver, poolNameOrId);
    var ios = online.Select(m => m.io).ToArray();
    var journal = new Journal(new MemberJournalStore(ios));

    // Saving space changes files, so it runs only with --fix, which holds the pool's exclusive engine
    // lock: nothing can mount the pool meanwhile. A program writing to a member's disk directly still
    // can, so the pass watches the disks themselves and leaves any file that changed alone.
    SpaceOptimizer? space = null;
    if (fix) {
      var config = ConfigResolver.ResolveEffective(
        host.FileExists(Path.Combine(host.ConfigRoot, "config.json")) ? host.ReadAllText(Path.Combine(host.ConfigRoot, "config.json")) : null,
        pool.Manifest.Defaults?.GetRawText());
      var deduplicate = config.Space?.Deduplicate ?? true;
      var sparsify = config.Space?.Sparsify ?? true;
      if (deduplicate || sparsify)
        space = new(ios, () => new MemberChangeFeed(ios), deduplicate, sparsify, admit);
    }

    var service = new HealthService(ios, new SmartctlMonitor(), new IntegrityService(ios, admit: admit),
      new MediaLifecycle(ios, journal, duplication, allowSamePhysical, admit, _RolesOf(online), levelOf: _LevelsOf(host, pool)), space: space);
    return fix ? service.CheckAndCorrect() : service.Check(deep);
  }

  /// <summary>The wire shape shared by the daemon relay, the pool process and the transient worker.</summary>
  public static string HealthReportJson(HealthReport report) => System.Text.Json.JsonSerializer.Serialize(new {
    ok = true,
    healthy = report.Healthy,
    corrected = report.Corrected,
    deep = report.DeepScan,
    underDuplicatedFiles = report.UnderDuplicatedFiles,
    copiesRepaired = report.CopiesRepaired,
    spaceSaved = report.Space == null ? null : new {
      filesDeduplicated = report.Space.FilesDeduplicated,
      bytesDeduplicated = report.Space.BytesDeduplicated,
      filesSparsified = report.Space.FilesSparsified,
      bytesReleased = report.Space.BytesReleased,
    },
    issues = report.IntegrityIssues.Select(i => new { kind = i.Kind.ToString(), path = i.Path, message = i.Message }),
    members = report.Members.Select(m => new {
      name = m.Member,
      health = m.Smart.Health.ToString(),
      temperatureC = m.Smart.TemperatureCelsius,
      reallocatedSectors = m.Smart.ReallocatedSectors,
      model = m.Smart.Model,
      detail = m.Smart.Detail,
    }),
  });

  /// <summary>
  /// Takes the pool's cross-process engine lock, or explains why the operation is refused.
  ///
  /// Mounting takes this same lock because "two engines over one member set race and corrupt each
  /// other" — and every administrative verb below opens those members and rewrites those files
  /// while never going near it. Running `pool-restore` against a mounted pool started a second
  /// engine relocating copies, journalling to the same log and invalidating caches the first one
  /// could not see. It reported success.
  ///
  /// Held for the whole operation rather than merely checked, so a mount cannot start half way
  /// through either. Read-only verbs do not take it: reading a member while the mount serves from
  /// it is what the mount already does for itself.
  /// </summary>
  private static IDisposable? _TakeEngineLock(MountRegistry registry, PoolRef pool) {
    var held = registry.TryAcquireMountLock(pool.PoolId);
    if (held == null)
      Console.Error.WriteLine(
        $"Pool '{pool.Name}' is mounted, so this would be a second engine writing the same members — refusing. "
        + $"Unmount it first (dbmount unmount {pool.Name}), or run the operation from the manager, "
        + $"which files it through the process that already owns the pool.");

    return held;
  }

  /// <summary>
  /// Hands an operation to the process that already owns a mounted pool, and waits for its answer.
  ///
  /// Refusing when the pool is mounted is correct and, on its own, a dead end: repairing bit rot or
  /// restoring duplication is most wanted on a pool that is up and serving, and "unmount your backup
  /// target first" is not an answer. The mount process already runs exactly these operations for the
  /// manager, over a channel built for it — so the verb routes there instead of doing the work in a
  /// second engine. Same command, same output, executed where it is safe.
  ///
  /// Returns null when nothing is mounted, which is the caller's signal to do the work itself.
  /// </summary>
  private static string? _RelayToMount(MountRegistry registry, PoolRef pool, string op, TimeSpan timeout) {
    if (registry.Find(pool.Name) == null && registry.Find(pool.PoolId.ToString()) == null)
      return null;

    var id = Guid.NewGuid().ToString("N");
    registry.RequestOp(pool.PoolId, id, op);
    Console.WriteLine($"Pool '{pool.Name}' is mounted — running '{op}' inside the process that owns it.");

    var deadline = DateTime.UtcNow + timeout;
    while (DateTime.UtcNow < deadline) {
      if (registry.TryTakeOpResult(pool.PoolId, id) is { } json)
        return json;

      Thread.Sleep(250);
    }

    registry.ClearOp(pool.PoolId, id);
    throw new PoolFsException(PoolFsError.IoError,
      $"The mounted pool '{pool.Name}' did not answer '{op}' within {timeout.TotalMinutes:F0} minutes.");
  }

  public static int Health(IHostEnvironment host, IPoolProvider provider, BackendMemberResolver remoteResolver, MountRegistry registry, PoolHealthOptions options) {
    // Only --fix writes; a plain check reads the members, which is what the mount is doing anyway.
    IDisposable? exclusive = null;
    Guid? repaired = null;
    if (options.Fix) {
      var pools = provider.Discover();
      var target = Guid.TryParse(options.Pool, out var id)
        ? pools.FirstOrDefault(p => p.PoolId == id)
        : pools.FirstOrDefault(p => p.Name.Equals(options.Pool, StringComparison.OrdinalIgnoreCase));

      if (target != null) {
        // always "fix": CheckAndCorrect already scrubs everything and reports DeepScan, whereas
        // "health-deep" is the READ-ONLY deep check. Relaying --fix --deep to that one would have
        // reported the rot in detail and repaired none of it.
        if (_RelayToMount(registry, target, "fix", TimeSpan.FromHours(12)) is { } relayed) {
          Console.WriteLine(relayed);
          return _RelayedVerdict(relayed);
        }

        if ((exclusive = _TakeEngineLock(registry, target)) == null)
          return ExitError;

        repaired = target.PoolId;
      }
    }

    using var held = exclusive;
    var report = RunHealth(host, provider, remoteResolver, options.Pool, options.Fix, options.Deep);
    if (options.Fix && repaired is { } poolId) {
      var lost = report.IntegrityIssues.Where(i => i.Kind == IntegrityIssueKind.BitRotUnrecoverable).Select(i => i.Path).Distinct(PoolPaths.PathComparer).Count();
      _Recorder(host, registry).Record(poolId, new ChangeNote(ChangeKind.Repaired, New: PoolWatch.Repairs(report.CopiesRepaired, report.FilesRepaired, lost)));
    }

    if (options.Json) {
      Console.WriteLine(HealthReportJson(report));
      return report.Healthy ? 0 : 1;
    }

    Console.WriteLine($"Pool '{options.Pool}' — {(report.Healthy ? "healthy" : "attention needed")}{(report.DeepScan ? " (deep scan)" : "")}");
    Console.WriteLine($"  Under-duplicated files: {report.UnderDuplicatedFiles}");
    if (report.Corrected)
      Console.WriteLine($"  Copies repaired/created: {report.CopiesRepaired}");
    if (report.Space is { } space)
      Console.WriteLine($"  Space saved: {space.FilesDeduplicated} file(s) deduplicated ({space.BytesDeduplicated:N0} bytes), "
                        + $"{space.FilesSparsified} sparsified ({space.BytesReleased:N0} bytes)");

    foreach (var issue in report.IntegrityIssues)
      Console.WriteLine($"  [{issue.Kind}] {issue.Path}: {issue.Message}");

    foreach (var member in report.Members)
      Console.WriteLine($"  {member.Member}: {member.Smart.Health}" +
        (member.Smart.TemperatureCelsius is { } t ? $", {t}°C" : "") +
        (member.Smart.ReallocatedSectors is { } r and > 0 ? $", {r} reallocated sectors" : ""));

    return report.Healthy ? 0 : 1;
  }

  /// <summary>
  /// The exit code for a health run that was relayed into the mount that owns the pool.
  ///
  /// The relayed answer is the same report the local path produces, and the local path ends with
  /// `report.Healthy ? 0 : 1`. Returning a flat 0 here meant that `pool-health --fix` on a MOUNTED
  /// pool — the ordinary case, since a pool in use is mounted — always reported success, while
  /// printing "healthy": false and an unrecoverable-bit-rot issue in the very same breath. Anything
  /// script-driven (a cron check, a monitor, a pre-backup gate) read that as a clean bill of health
  /// and said nothing, which is worse than the damage it was failing to mention.
  ///
  /// A report that cannot be parsed is NOT treated as healthy. Something answered in a shape this
  /// build does not understand, and calling that "fine" is the same mistake in a smaller hat.
  /// </summary>
  private static int _RelayedVerdict(string relayed) {
    try {
      using var document = System.Text.Json.JsonDocument.Parse(relayed);
      return document.RootElement.TryGetProperty("healthy", out var healthy) && healthy.ValueKind == System.Text.Json.JsonValueKind.True
        ? 0
        : 1;
    } catch (System.Text.Json.JsonException) {
      return 1;
    }
  }

  public static int Restore(IHostEnvironment host, IPoolProvider provider, BackendMemberResolver remoteResolver, MountRegistry registry, PoolRestoreOptions options) {
    var (pool, online, duplication, allowSamePhysical, admit) = _Open(host, provider, remoteResolver, options.Pool);
    if (_RelayToMount(registry, pool, "restore", TimeSpan.FromHours(12)) is { } relayed) {
      Console.WriteLine(relayed);
      return 0;
    }

    using var exclusive = _TakeEngineLock(registry, pool);
    if (exclusive == null)
      return ExitError;

    var ios = online.Select(m => m.io).ToArray();
    var journal = new Journal(new MemberJournalStore(ios));
    var report = new MediaLifecycle(ios, journal, duplication, allowSamePhysical, admit, _RolesOf(online), levelOf: _LevelsOf(host, pool)).RestorePool();
    _Recorder(host, registry).Record(pool.PoolId, new ChangeNote(ChangeKind.Repaired, New: PoolWatch.Repairs(report.CopiesCreated, 0)));
    if (options.Json) {
      Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(new { ok = true, copiesCreated = report.CopiesCreated }));
      return 0;
    }

    Console.WriteLine($"Restored pool '{pool.Name}': {report.CopiesCreated} copy(ies) created/promoted to duplication level {duplication}.");
    return 0;
  }

  /// <summary>
  /// The recycle bin's three verbs (§6.14).
  ///
  /// The engine has held a trash since deletes were first journalled — it moves a deleted file
  /// aside instead of unlinking it, keeps a sidecar saying where it came from, and applies a
  /// retention and size policy in the background. None of it was reachable: no verb, no endpoint,
  /// no screen. A recycle bin nobody can open is a disk-space cost with no benefit, and for a pool
  /// used as a backup target it is the single most likely thing an operator needs in a hurry.
  /// </summary>
  /// <summary>
  /// The snapshot verbs (docs/Snapshots.md).
  ///
  /// Every one of them REQUIRES the pool to be mounted, and that is not an accident of the plumbing.
  /// The engine keeps the set of pinned paths in memory and consults it before every write; a second
  /// process taking a snapshot of an unmounted pool would write an index that the running engine
  /// never learns about, and the versions it names would be destroyed by the next write to them. So
  /// these relay into the process that owns the pool, or say plainly that there is not one.
  /// </summary>
  private static int _SnapshotOp(IPoolProvider provider, MountRegistry registry, string poolRef, string op, Func<string, int> onAnswer) {
    var pools = provider.Discover();
    var pool = (Guid.TryParse(poolRef, out var id)
                 ? pools.FirstOrDefault(p => p.PoolId == id)
                 : pools.FirstOrDefault(p => p.Name.Equals(poolRef, StringComparison.OrdinalIgnoreCase)))
               ?? throw new ManifestException($"No pool '{poolRef}'");

    if (_RelayToMount(registry, pool, op, TimeSpan.FromHours(2)) is not { } json) {
      Console.Error.WriteLine(
        $"Pool '{pool.Name}' is not mounted. Snapshots are kept by the running engine — it tracks "
        + $"which files a snapshot still needs before every write — so mount the pool first "
        + $"(dbmount mount {pool.Name} <target>).");
      return ExitError;
    }

    return onAnswer(json);
  }

  public static int SnapshotTake(IPoolProvider provider, MountRegistry registry, PoolSnapshotTakeOptions options)
    => _SnapshotOp(provider, registry, options.Pool, $"snapshot-take:{options.Name}", json => {
      using var document = System.Text.Json.JsonDocument.Parse(json);
      var root = document.RootElement;
      Console.WriteLine($"Snapshot '{options.Name}' taken over {root.GetProperty("files").GetInt32()} path(s): {root.GetProperty("id").GetGuid():D}");
      Console.WriteLine("  No data was copied. It starts costing only when a file it names is changed or deleted.");
      return 0;
    });

  public static int SnapshotList(IPoolProvider provider, MountRegistry registry, PoolSnapshotListOptions options)
    => _SnapshotOp(provider, registry, options.Pool, "snapshot-list", json => {
      if (options.Json) {
        Console.WriteLine(json);
        return 0;
      }

      using var document = System.Text.Json.JsonDocument.Parse(json);
      var root = document.RootElement;
      var snapshots = root.GetProperty("snapshots").EnumerateArray().ToArray();
      if (snapshots.Length == 0) {
        Console.WriteLine($"Pool '{options.Pool}': no snapshots.");
        return 0;
      }

      Console.WriteLine($"Pool '{options.Pool}': {snapshots.Length} snapshot(s), store holding {root.GetProperty("storeBytes").GetInt64():N0} bytes.");
      foreach (var snapshot in snapshots)
        Console.WriteLine($"  {snapshot.GetProperty("createdUtc").GetDateTime():yyyy-MM-dd HH:mm:ss}  "
                          + $"{snapshot.GetProperty("bytesHeld").GetInt64(),12:N0}  "
                          + $"{snapshot.GetProperty("files").GetInt32(),8} paths  "
                          + $"{snapshot.GetProperty("id").GetGuid():D}  {snapshot.GetProperty("name").GetString()}");

      // Worth one line every time it is listed, because it is the recovery route that does not need
      // this tool at all — and nothing else will say so, since the folder does not show up in a listing.
      Console.WriteLine();
      Console.WriteLine($"  Each is also browsable inside the pool at '{PoolFileSystem.SnapshotTreeName}/<name>/…' — "
                        + "read-only, and hidden from a directory walk so backup tools skip it.");

      return 0;
    });

  public static int SnapshotDelete(IPoolProvider provider, MountRegistry registry, PoolSnapshotDeleteOptions options)
    => _SnapshotOp(provider, registry, options.Pool, $"snapshot-delete:{options.Id}", json => {
      using var document = System.Text.Json.JsonDocument.Parse(json);
      Console.WriteLine($"Snapshot {options.Id} forgotten; {document.RootElement.GetProperty("released").GetInt32()} version(s) released.");
      return 0;
    });

  public static int SnapshotRestore(IPoolProvider provider, MountRegistry registry, PoolSnapshotRestoreOptions options)
    => _SnapshotOp(provider, registry, options.Pool, $"snapshot-restore:{options.Id}:{options.Path}", _ => {
      Console.WriteLine($"Restored '{options.Path}' from snapshot {options.Id}.");
      return 0;
    });

  public static int TrashList(IHostEnvironment host, IPoolProvider provider, BackendMemberResolver remoteResolver, PoolTrashListOptions options) {
    var (pool, online, _, _, _) = _Open(host, provider, remoteResolver, options.Pool);
    var ios = online.Select(m => m.io).ToArray();
    var entries = new PoolTrash(ios, new Journal(new MemberJournalStore(ios)), () => DateTime.UtcNow).List();

    if (options.Json) {
      Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(new {
        ok = true,
        entries = entries.Select(e => new { path = e.OriginalPath, deletedUtc = e.DeletedUtc, length = e.Length }),
      }));
      return 0;
    }

    if (entries.Count == 0) {
      Console.WriteLine($"Pool '{pool.Name}': the recycle bin is empty.");
      return 0;
    }

    Console.WriteLine($"Pool '{pool.Name}': {entries.Count} item(s) in the recycle bin.");
    foreach (var entry in entries.OrderByDescending(e => e.DeletedUtc))
      Console.WriteLine($"  {entry.DeletedUtc:yyyy-MM-dd HH:mm:ss}  {entry.Length,12:N0}  {entry.OriginalPath}");

    return 0;
  }

  public static int TrashRestore(IHostEnvironment host, IPoolProvider provider, BackendMemberResolver remoteResolver, MountRegistry registry, PoolTrashRestoreOptions options) {
    var (pool, online, _, _, _) = _Open(host, provider, remoteResolver, options.Pool);

    // A mounted pool is the one people actually restore from — somebody deleted the wrong file on a
    // share that is up and serving, and "unmount your backup target first" is not an answer. The
    // mount process already runs this operation for the manager, and its version is the BETTER one:
    // it puts the file back and re-establishes its duplication, where doing the work here leaves a
    // single copy the operator has to be warned about.
    if (_RelayToMount(registry, pool, $"trash-restore:{PoolPaths.Normalize(options.Path)}", TimeSpan.FromHours(1)) is not null) {
      Console.WriteLine($"Restored '{options.Path}' to pool '{pool.Name}', with its duplication re-established.");
      return 0;
    }

    using var exclusive = _TakeEngineLock(registry, pool);
    if (exclusive == null)
      return ExitError;

    var ios = online.Select(m => m.io).ToArray();
    var trash = new PoolTrash(ios, new Journal(new MemberJournalStore(ios)), () => DateTime.UtcNow);
    var normalized = PoolPaths.Normalize(options.Path);
    if (trash.Restore(normalized) is not { } restored) {
      Console.Error.WriteLine($"No recycle-bin entry for '{options.Path}' in pool '{pool.Name}'. Run pool-trash-list to see what is there.");
      return ExitError;
    }

    // Restored as a single copy on the member that was holding it. Duplication is re-established by
    // the healer on the next mount, or by pool-restore now — said plainly rather than left for the
    // operator to discover that their recovered file is not yet redundant.
    Console.WriteLine($"Restored '{restored.restoredPath}' to pool '{pool.Name}' from '{restored.member.DisplayName}'.");
    Console.WriteLine("  It is back as a single copy; mounting the pool (or pool-restore) re-establishes its duplication level.");
    return 0;
  }

  public static int TrashPurge(IHostEnvironment host, IPoolProvider provider, BackendMemberResolver remoteResolver, MountRegistry registry, PoolTrashPurgeOptions options) {
    var (pool, online, _, _, _) = _Open(host, provider, remoteResolver, options.Pool);
    if (_RelayToMount(registry, pool, "trash-purge", TimeSpan.FromHours(2)) is { } relayed) {
      using var answer = System.Text.Json.JsonDocument.Parse(relayed);
      Console.WriteLine($"Pool '{pool.Name}': {answer.RootElement.GetProperty("purged").GetInt32()} recycle-bin entr(ies) purged.");
      return 0;
    }

    using var exclusive = _TakeEngineLock(registry, pool);
    if (exclusive == null)
      return ExitError;

    var ios = online.Select(m => m.io).ToArray();
    var config = ConfigResolver.ResolveEffective(
      host.FileExists(System.IO.Path.Combine(host.ConfigRoot, "config.json")) ? host.ReadAllText(System.IO.Path.Combine(host.ConfigRoot, "config.json")) : null,
      pool.Manifest.Defaults?.GetRawText());

    var retention = DurationSpec.Parse(config.Trash?.Retention ?? "7d");
    var total = ios.Where(io => io.BytesTotal > 0).Sum(io => io.BytesTotal);
    var maxSize = SizeSpec.Parse(config.Trash?.MaxSize ?? "5%").ResolveBytes(total);
    var purged = new PoolTrash(ios, new Journal(new MemberJournalStore(ios)), () => DateTime.UtcNow).Purge(retention, maxSize);
    if (purged > 0)
      _Recorder(host, registry).Record(pool.PoolId, new ChangeNote(ChangeKind.BinEmptied, New: $"{purged} removed"));

    Console.WriteLine($"Pool '{pool.Name}': purged {purged} item(s) past a {retention} retention or a {maxSize:N0}-byte bin.");
    return 0;
  }

  public static int RemoveMedia(IHostEnvironment host, ManifestStore store, IPoolProvider provider, PoolLifecycle lifecycle, BackendMemberResolver remoteResolver, MountRegistry registry, PoolRemoveMediaOptions options) {
    var (pool, online, duplication, allowSamePhysical, admit) = _Open(host, provider, remoteResolver, options.Member == null ? options.Pool : options.Pool);
    using var exclusive = _TakeEngineLock(registry, pool);
    if (exclusive == null)
      return ExitError;

    var member = _FindMember(pool, options.Member);
    var ios = online.Select(m => m.io).ToArray();
    var journal = new Journal(new MemberJournalStore(ios));

    // the whole manifest, not just who is online: the scatter first reconciles the pool as a mount
    // would — journal recovery and the tombstones owed to members that were away — while the member
    // leaving can still answer for what only it knows
    new MediaLifecycle(ios, journal, duplication, allowSamePhysical, admit, _RolesOf(online),
      [.. pool.Manifest.Members.Select(m => m.MemberId)]).ScatterAndRemove(member.MemberId);
    lifecycle.RemoveMember(pool.Manifest, member.MemberId); // drop from the manifest once its data is scattered
    Console.WriteLine($"Removed media '{member.Label ?? member.Path}' from pool '{pool.Name}'; data scattered over the remaining members.");
    return 0;
  }

  public static int ReplaceMedia(IHostEnvironment host, ManifestStore store, IPoolProvider provider, PoolLifecycle lifecycle, BackendMemberResolver remoteResolver, MountRegistry registry, PoolReplaceMediaOptions options) {
    var (pool, online, duplication, allowSamePhysical, admit) = _Open(host, provider, remoteResolver, options.Pool);
    using var exclusive = _TakeEngineLock(registry, pool);
    if (exclusive == null)
      return ExitError;

    var oldMember = _FindMember(pool, options.Old);

    // the replacement is a fresh local member folder (created if missing)
    if (!host.DirectoryExists(options.New))
      host.CreateDirectory(options.New);

    // The replacement joins the pool BEFORE a single file moves. Replace moves each file — copy to
    // the new disk, delete from the old — and the new disk used to be added only once all of them
    // had gone across. Anything that stopped it part-way (a read error, a new disk too small, a
    // power cut, Ctrl+C) left every file moved so far on a folder the pool did not know about: gone
    // from the pool, with the old disk no longer holding it either. As a member from the start, the
    // new disk keeps them in the pool whatever happens, and running the command again resumes the
    // swap — which is why an existing membership is taken up rather than refused.
    var newPath = MemberSchemes.ExpandLocal(options.New);
    var manifest = pool.Manifest;
    var joined = manifest.Members.FirstOrDefault(m => m.Path.Equals(newPath, StringComparison.OrdinalIgnoreCase));
    if (joined == null) {
      var before = manifest.Members.Select(m => m.MemberId).ToHashSet();
      manifest = lifecycle.AddMember(manifest, new(options.New), force: true);
      joined = manifest.Members.Single(m => !before.Contains(m.MemberId));
    } else if (joined.MemberId == oldMember.MemberId)
      throw new ManifestException($"'{options.New}' is the member being replaced");

    IVolumeIO replacement = new LocalVolumeIO(joined.MemberId, newPath, newPath, host.GetVolumeIdentity(newPath).PhysicalVolumeId);
    var ios = online.Select(m => m.io).Where(io => io.MemberId != joined.MemberId).Append(replacement).ToArray();
    var journal = new Journal(new MemberJournalStore(ios));
    new MediaLifecycle(ios, journal, duplication, allowSamePhysical, admit, _RolesOf(online),
      [.. manifest.Members.Select(m => m.MemberId)]).Replace(oldMember.MemberId, replacement); // reconciles first, as remove-media does

    lifecycle.RemoveMember(manifest, oldMember.MemberId, replacedBy: joined.MemberId);
    Console.WriteLine($"Replaced media '{oldMember.Label ?? oldMember.Path}' with '{options.New}' in pool '{pool.Name}'.");
    return 0;
  }

  public sealed record BrowseMember(Guid Id, string Label);
  public sealed record BrowsePresence(Guid MemberId, bool Primary, bool Shadow);
  public sealed record BrowseEntry(string Name, bool IsDirectory, long Length, IReadOnlyList<BrowsePresence> Presence);
  public sealed record BrowseResult(string Path, IReadOnlyList<BrowseMember> Members, IReadOnlyList<BrowseEntry> Entries);

  /// <summary>
  /// Union directory listing across all online members with per-member placement: for every
  /// entry, which member holds a primary and which a shadow copy (FR-UI-MAP — "where exactly
  /// is my data"). Read-only; sidecars and shadow folders are hidden like in the mounted view.
  /// </summary>
  public static BrowseResult Browse(IHostEnvironment host, IPoolProvider provider, BackendMemberResolver remoteResolver, string poolNameOrId, string? relativePath) {
    var (_, online, _, _, _) = _Open(host, provider, remoteResolver, poolNameOrId);
    var rel = (relativePath ?? "").Replace('\\', '/').Trim('/');

    var union = new Dictionary<string, (bool dir, long len)>(StringComparer.OrdinalIgnoreCase);
    var presence = new Dictionary<string, Dictionary<Guid, (bool primary, bool shadow)>>(StringComparer.OrdinalIgnoreCase);

    foreach (var (def, io) in online)
    foreach (var shadow in new[] { false, true }) {
      VolumeEntry[] list;
      try {
        if (!io.FolderExists(rel, shadow))
          continue;

        list = [.. io.List(rel, shadow)];
      } catch (PoolFsException) {
        continue; // member unreadable right now — show what the others have
      }

      foreach (var entry in list) {
        if (PoolPaths.IsHiddenName(entry.Name))
          continue;

        union[entry.Name] = union.TryGetValue(entry.Name, out var known)
          ? (known.dir || entry.IsDirectory, Math.Max(known.len, entry.Length))
          : (entry.IsDirectory, entry.Length);

        if (!presence.TryGetValue(entry.Name, out var byMember))
          presence[entry.Name] = byMember = [];
        var flags = byMember.GetValueOrDefault(def.MemberId);
        byMember[def.MemberId] = (flags.primary || !shadow, flags.shadow || shadow);
      }
    }

    var members = online.Select(m => new BrowseMember(m.def.MemberId, m.def.Label ?? m.def.Path)).ToArray();
    var entries = union
      .OrderByDescending(e => e.Value.dir).ThenBy(e => e.Key, StringComparer.OrdinalIgnoreCase)
      .Select(e => new BrowseEntry(e.Key, e.Value.dir, e.Value.len, [.. members.Select(m => {
        var flags = presence[e.Key].GetValueOrDefault(m.Id);
        return new BrowsePresence(m.Id, flags.primary, flags.shadow);
      })]))
      .ToArray();

    return new(rel, members, entries);
  }

  private static PoolMemberDefinition _FindMember(PoolRef pool, string? memberRef) {
    if (memberRef == null)
      throw new ManifestException("Specify the member with --member (path or id)");

    var member = Guid.TryParse(memberRef, out var id)
      ? pool.Manifest.FindMember(id)
      : pool.Manifest.Members.FirstOrDefault(m => m.Path.Equals(memberRef, StringComparison.OrdinalIgnoreCase));
    return member ?? throw new ManifestException($"Pool '{pool.Name}' has no member '{memberRef}'");
  }

}
