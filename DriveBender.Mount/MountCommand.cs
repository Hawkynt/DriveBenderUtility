using DivisonM.Backends;
using DivisonM.Vfs;
using DivisonM.Vfs.Caching;
using DivisonM.Vfs.Changes;
using DivisonM.Vfs.Engine;

namespace DivisonM.Mount;

/// <summary>
/// The mount host plumbing (CMP-HOST): resolves (manifest, target), builds the engine
/// over the resolved members, and hands it to the platform adapter — WinFsp on Windows
/// (FR-MOUNT-CLI, FR-MOUNT-WIN-CLI). Every invocation path is "mount this manifest at
/// this target".
/// </summary>
internal static class MountCommand {

  /// <summary>How often the stop watcher looks for an unmount request; a file-exists check, so it can be brisk.</summary>
  private static readonly TimeSpan _STOP_POLL = TimeSpan.FromMilliseconds(250);

  /// <summary>How often a mounted pool publishes its statistics (NFR-UI-LIVE).</summary>
  private static readonly TimeSpan _METRICS_PACE = TimeSpan.FromSeconds(1);

  public static int Run(IHostEnvironment host, ManifestStore store, IPoolProvider provider, BackendMemberResolver remoteResolver, MountRegistry registry, MountOptions options) {
    // key any failure report by the requested pool id so the launching daemon can read the real
    // reason even when this child was elevated (its stderr can't be captured across the UAC boundary)
    Guid? errorKey = Guid.TryParse(options.Manifest, out var requestedId) ? requestedId : null;
    try {
      // resolve the manifest argument: a *.json file path, a pool id, or a pool name
      PoolRef? pool;
      if (File.Exists(options.Manifest)) {
        var manifest = ManifestSerializer.Parse(File.ReadAllText(options.Manifest));
        pool = new(manifest.PoolId, manifest.Name, manifest.IsVirtual, manifest);
      } else {
        var pools = provider.Discover();
        pool = Guid.TryParse(options.Manifest, out var id)
          ? pools.FirstOrDefault(p => p.PoolId == id)
          : pools.FirstOrDefault(p => p.Name.Equals(options.Manifest, StringComparison.OrdinalIgnoreCase));
      }

      if (pool == null)
        return _Fail(registry, errorKey, $"No pool or manifest '{options.Manifest}' found.", 2);

      errorKey = pool.PoolId;

      var target = options.Target ?? pool.Manifest.Mount?.Target;
      if (string.IsNullOrWhiteSpace(target))
        return _Fail(registry, errorKey, "No mount target — choose a drive letter (e.g. X:) or an empty folder to mount at.", 1);
      target = MemberSchemes.ExpandLocal(target); // a ~/… or %VAR% mount target resolves like a member path

      // resolve members and surface health before serving (SAFE-OFFLINE, SAFE-PHYS)
      var health = provider.Inspect(pool);
      foreach (var warning in health.Warnings)
        Console.WriteLine($"! {warning}");

      var owner = SystemdFiles.Owner(options.Owner); // checked where the pool is mounted
      var members = health.OnlineMembers.Select(m => {
        var definition = pool.Manifest.FindMember(m.MemberId)!;
        IVolumeIO io = MemberSchemes.IsRemoteMember(definition)
          ? remoteResolver.OpenVolume(definition)
          : new LocalVolumeIO(m.MemberId, m.Label ?? m.ResolvedPath, m.ResolvedPath, m.PhysicalVolumeId, owner);
        // measured so placement, read routing and the dashboard see real per-member latency
        return new EngineMember(new MeasuredVolumeIO(io), m.Role, m.ReserveBytes, m.MaxIops, m.MaxThroughput) {
          Limits = m.Limits,
        };
      }).ToArray();

      if (members.Length == 0)
        return _Fail(registry, errorKey, $"Pool '{pool.Name}' has no online member — refusing to mount.", 2);

      // effective config: built-in defaults ← global file ← the manifest's defaults block (§8)
      var globalConfigPath = Path.Combine(host.ConfigRoot, "config.json");
      var globalJson = host.FileExists(globalConfigPath) ? host.ReadAllText(globalConfigPath) : null;
      var poolJson = pool.Manifest.Defaults?.GetRawText();
      var config = ConfigResolver.ResolveEffective(globalJson, poolJson);
      ConfigValidator.Validate(config, GC.GetGCMemoryInfo().TotalAvailableMemoryBytes);
      ConfigValidator.ValidateTierAssignments(pool.Manifest, config);

      var cacheConfig = config.Caches != null && config.Caches.TryGetValue(config.Cache?.Use ?? "global", out var found)
        ? found
        : new CacheInstanceConfig { Size = "4GiB" };
      var cache = new CacheInstance(config.Cache?.Use ?? "global", cacheConfig);

      var label = pool.Manifest.Mount?.VolumeLabel ?? pool.Name;
      var fs = new PoolFileSystem(pool.PoolId, members, cache, config);

      return _MountPlatform(host, store, fs, pool, [.. members.Select(m => m.Io)], config, target, label, registry, options);
    } catch (Exception e) {
      // record the reason before it bubbles to Program's stderr guard (invisible when elevated);
      // unwrap so a driver mismatch surfaces "incorrect dll version …", not the generic wrapper
      if (errorKey != null)
        registry.ReportError(errorKey.Value, _Unwrap(e));
      throw;
    }
  }

  /// <summary>The innermost message — TypeInitializationException/wrappers hide the real cause otherwise.</summary>
  private static string _Unwrap(Exception e) {
    var inner = e;
    while (inner.InnerException != null)
      inner = inner.InnerException;
    return inner.Message;
  }

  private static int _Fail(MountRegistry registry, Guid? errorKey, string message, int code) {
    Console.Error.WriteLine(message);
    if (errorKey != null)
      registry.ReportError(errorKey.Value, message);
    return code;
  }

  /// <summary>
  /// Returns a human-readable reason the Linux FUSE mountpoint can't be used (missing, not a
  /// directory, or not writable by this user), or null when it is fine. An unprivileged FUSE mount
  /// requires write access to the mountpoint — mounting on a root-owned dir like <c>/mnt</c> fails.
  /// </summary>
  private static string? _UnusableMountpoint(string target) {
    if (!Directory.Exists(target)) {
      if (File.Exists(target))
        return $"Mount target '{target}' is a file, not a directory. Pick an empty directory to mount at.";
      return $"Mount target '{target}' does not exist. Create the (empty) directory first — e.g. mkdir -p \"{target}\" — then mount.";
    }

    // fusermount3 needs the invoking user to be able to write the mountpoint; probe it directly
    try {
      var probe = Path.Combine(target, "." + Guid.NewGuid().ToString("N") + ".dbwritetest");
      using (File.Create(probe)) { }
      File.Delete(probe);
      return null;
    } catch (Exception e) when (e is UnauthorizedAccessException or IOException) {
      var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
      return $"Mount target '{target}' is not writable by your user, so an unprivileged FUSE mount is refused "
        + $"(fusermount3: \"user has no write access to mountpoint\"). Choose a directory you own — e.g. "
        + $"'{Path.Combine(home, "pool")}' — or create and take ownership of a subdirectory: "
        + $"sudo mkdir -p \"{Path.Combine(target, "pool")}\" && sudo chown \"$USER\" \"{Path.Combine(target, "pool")}\", then mount there.";
    }
  }

  /// <summary>
  /// Re-reads the manifest + global config and applies them to the running mount (CFG.reload,
  /// requested cross-process by the daemon). A raised duplication level immediately creates
  /// the owed copies for existing files instead of waiting for the next write to each.
  /// Returns the new effective config (null when the reload failed).
  /// </summary>
  private static PoolConfig? _ReloadLive(IHostEnvironment host, ManifestStore store, PoolFileSystem fs, PoolRef pool, PoolWatch? watch) {
    try {
      var manifest = store.TryLoadRegistry(pool.PoolId) ?? pool.Manifest;
      var globalConfigPath = Path.Combine(host.ConfigRoot, "config.json");
      var globalJson = host.FileExists(globalConfigPath) ? host.ReadAllText(globalConfigPath) : null;
      var config = ConfigResolver.ResolveEffective(globalJson, manifest.Defaults?.GetRawText());
      fs.ReloadConfig(config);
      fs.UpdateMemberRoles(manifest.Members.ToDictionary(m => m.MemberId, m => m.Role)); // tier changes act on new writes immediately
      fs.UpdateMemberLimits(manifest.Members.Select(m => (m.MemberId, m.EffectiveLimits)));
      fs.UpdateMemberReserves(manifest.Members.Where(m => m.ReserveBytes > 0).ToDictionary(m => m.MemberId, m => m.ReserveBytes)); // room promised elsewhere, kept at once

      // raising the duplication level owes new copies — hand that to the background heal job
      // (it converges incrementally via the scheduler) instead of a blocking RestorePool that
      // would freeze the pump for the whole restore on a large pool
      if (Math.Max(1, config.Duplication ?? 1) >= 2)
        fs.RequestHeal();

      watch?.Reloaded(manifest, config);
      return config;
    } catch (Exception e) {
      DriveBender.Logger($"[Warning]Live config reload failed: {e.Message}");
      return null;
    }
  }

  /// <summary>
  /// Executes a manager-filed operation INSIDE the pool's own process (the pool cares for its
  /// pool; the manager only relays): health scan, correcting fix, or duplication restore — all
  /// against the live engine's members, off the pump thread, result filed for the manager.
  /// </summary>
  private static void _RunPoolOp(PoolFileSystem fs, PoolRef pool, IVolumeIO[] ios, PoolConfig config, MountRegistry registry, CopyCountLoop copies, PoolWatch watch, string id, string op, Actor by) {
    string json;
    watch.WorkFor(by);

    // The manager cannot call into this process, so the two directions it needs — "stop" and "how
    // far along are you" — ride the same channel directory the request arrived through. The stop
    // marker is polled BETWEEN items by OperationContext rather than watched, because the only
    // safe place to abandon a scrub or a restore is between files.
    using var stopping = new CancellationTokenSource();
    using var stopWatcher = new Timer(_ => {
      try {
        if (registry.IsOpCancelRequested(pool.PoolId, id))
          stopping.Cancel();
      } catch (Exception) {
        // the channel is unreadable for a moment; the next tick tries again
      }
    }, null, TimeSpan.FromMilliseconds(500), TimeSpan.FromMilliseconds(500));

    var lastPublished = 0L;
    var context = new OperationContext(stopping.Token, step => {
      // rate-limited to one file write a second: a scrub steps once per file and a pool has
      // millions of them, so publishing every step would cost more than the work being reported
      var now = Environment.TickCount64;
      if (now - Interlocked.Read(ref lastPublished) < 1000 && step.Completed < step.Total)
        return;

      Interlocked.Exchange(ref lastPublished, now);
      registry.WriteOpProgress(pool.PoolId, id, System.Text.Json.JsonSerializer.Serialize(
        new { completed = step.Completed, total = step.Total, item = step.Item, text = step.ToString() }));
    });

    try {
      var duplication = Math.Max(1, config.Duplication ?? 1);
      var allowSamePhysical = config.Placement?.ShadowNeverSamePhysical == false;
      var media = new MediaLifecycle(ios, fs.Journal, duplication, allowSamePhysical, fs.AdmitBulk,
        pool.Manifest.Members.ToDictionary(m => m.MemberId, m => m.Role), levelOf: fs.Placement.DuplicationLevelFor);
      switch (op) {
        case "health" or "health-deep" or "fix": {
          // duplication is restored by the engine's own healer: this pool is being served, and only
          // the healer copies a file with the guards that keep a concurrent write from being lost
          var service = new HealthService(ios, new SmartctlMonitor(), fs.Integrity, media, space: fs.CreateSpaceOptimizer(),
            restore: operation => media.RestoreMounted(fs, operation));
          var report = op == "fix"
            ? watch.Repair(() => service.CheckAndCorrect(operation: context))
            : service.Check(deep: op == "health-deep", operation: context);
          if (op == "fix")
            watch.Log(new(ChangeKind.Repaired, New: PoolWatch.Repairs(report.CopiesRepaired, report.FilesRepaired, fs.NoteDamage(report.IntegrityIssues))));

          json = PoolOpsCommand.HealthReportJson(report);
          break;
        }
        case "restore": {
          var report = watch.Repair(() => media.RestoreMounted(fs, context)); // never behind the live engine's back
          watch.Log(new(ChangeKind.Repaired, New: PoolWatch.Repairs(report.CopiesCreated, 0)));
          json = System.Text.Json.JsonSerializer.Serialize(new { ok = true, copiesCreated = report.CopiesCreated });
          break;
        }
        case "count-copies": {
          var count = copies.CountNow(context);
          json = System.Text.Json.JsonSerializer.Serialize(new { ok = true, countedUtc = count.Utc, seconds = count.Seconds });
          break;
        }
        case not null when op.StartsWith("snapshot-take:", StringComparison.Ordinal): {
          var taken = fs.TakeSnapshot(op["snapshot-take:".Length..]);
          json = System.Text.Json.JsonSerializer.Serialize(new {
            ok = true, id = taken.Id, name = taken.Name, createdUtc = taken.CreatedUtc, files = taken.Files,
          });
          break;
        }
        case "snapshot-list": {
          json = System.Text.Json.JsonSerializer.Serialize(new {
            ok = true,
            snapshots = fs.ListSnapshots().Select(s => new {
              id = s.Id, name = s.Name, createdUtc = s.CreatedUtc, files = s.Files,
              // what this one is actually costing, which is the number an operator needs before
              // deciding which to drop
              bytesHeld = fs.Snapshots.BytesHeldBy(s.Id),
            }),
            storeBytes = fs.Snapshots.StoreBytes(),
          });
          break;
        }
        case not null when op.StartsWith("snapshot-delete:", StringComparison.Ordinal): {
          var released = Guid.TryParse(op["snapshot-delete:".Length..], out var target)
            ? fs.DeleteSnapshot(target)
            : throw new ManifestException("snapshot-delete needs a snapshot id");
          json = System.Text.Json.JsonSerializer.Serialize(new { ok = true, released });
          break;
        }
        case not null when op.StartsWith("snapshot-restore:", StringComparison.Ordinal): {
          var rest = op["snapshot-restore:".Length..];
          var split = rest.IndexOf(':');
          if (split <= 0 || !Guid.TryParse(rest[..split], out var restoring))
            throw new ManifestException("snapshot-restore needs <id>:<path>");

          fs.RestoreFromSnapshot(restoring, rest[(split + 1)..]);
          json = System.Text.Json.JsonSerializer.Serialize(new { ok = true });
          break;
        }
        case not null when op.StartsWith("snapshot-browse:", StringComparison.Ordinal): {
          var browsing = Guid.TryParse(op["snapshot-browse:".Length..], out var parsed)
            ? parsed
            : throw new ManifestException("snapshot-browse needs a snapshot id");
          json = System.Text.Json.JsonSerializer.Serialize(new {
            ok = true,
            entries = fs.BrowseSnapshot(browsing).Select(e => new { path = e.Path, preserved = e.Preserved, length = e.Length }),
          });
          break;
        }
        case "trash-list": {
          // Read straight off the live engine. Listing the recycle bin of a MOUNTED pool from
          // outside would mean a second process walking members the mount is serving from, which is
          // the thing the engine lock exists to stop; here it is simply the pool answering about
          // itself.
          json = System.Text.Json.JsonSerializer.Serialize(new {
            ok = true,
            entries = fs.Trash.List()
              .OrderByDescending(e => e.DeletedUtc)
              .Select(e => new { path = e.OriginalPath, deletedUtc = e.DeletedUtc, length = e.Length }),
          });
          break;
        }
        case "trash-purge": {
          json = System.Text.Json.JsonSerializer.Serialize(new { ok = true, purged = fs.PurgeTrash() });
          break;
        }
        case not null when op.StartsWith("trash-restore:", StringComparison.Ordinal): {
          // The ENGINE's restore, not the trash object's: it puts the file back and then
          // re-establishes its duplication level, so a recovered file is redundant again rather
          // than sitting as the single copy the CLI path has to warn about.
          fs.RestoreFromTrash(op["trash-restore:".Length..]);
          json = System.Text.Json.JsonSerializer.Serialize(new { ok = true });
          break;
        }
        default:
          json = System.Text.Json.JsonSerializer.Serialize(new { ok = false, error = $"unknown pool operation '{op}'" });
          break;
      }
    } catch (OperationCanceledException) {
      // asked to stop, and it did: a distinct answer from a failure, because everything it managed
      // before the stop is real work that was kept
      json = System.Text.Json.JsonSerializer.Serialize(new { ok = false, error = "cancelled" });
      LogFailure("cancelled");
    } catch (Exception e) {
      json = System.Text.Json.JsonSerializer.Serialize(new { ok = false, error = e.Message });
      LogFailure(Secrets.Cut(e.Message));
    }

    registry.WriteOpResult(pool.PoolId, id, json);
    registry.ClearOp(pool.PoolId, id);

    void LogFailure(string why) {
      if (op is "fix" or "restore")
        watch.Log(new(ChangeKind.RepairFailed, New: why));
    }
  }

  private static int _MountPlatform(IHostEnvironment host, ManifestStore store, PoolFileSystem fs, PoolRef pool, IVolumeIO[] ios, PoolConfig config, string target, string label, MountRegistry registry, MountOptions options) {
    // exclusive cross-process guard: two engines over one member set race and corrupt each other,
    // and the registry-entry check alone is TOCTOU-racy. Held for the mount's whole lifetime.
    using var mountLock = registry.TryAcquireMountLock(pool.PoolId);
    if (mountLock == null)
      return _Fail(registry, pool.PoolId, "This pool is already mounted by another process — unmount it first.", 1);

    registry.List(); // notes a former mount that stopped without an unmount, before this one takes its place

#if WINDOWS
    // WinFsp preferred (richer semantics); Dokan (LGPL) as the no-extra-install fallback (§4.1)
    IDisposable mountHost;
    Action unmountAction;
    if (Windows.WinFspMountHost.IsWinFspAvailable()) {
      var winFsp = new Windows.WinFspMountHost();
      winFsp.Mount(fs, target, label, options.ReadOnly);
      mountHost = winFsp;
      unmountAction = winFsp.Unmount;
    } else if (Windows.DokanMountHost.IsDokanAvailable()) {
      var dokan = new Windows.DokanMountHost();
      dokan.Mount(fs, target, label, options.ReadOnly);
      mountHost = dokan;
      unmountAction = dokan.Unmount;
    } else {
      return _Fail(registry, pool.PoolId, "No filesystem driver found — install WinFsp (https://winfsp.dev) or Dokan (https://dokan-dev.github.io) and retry.", 3);
    }

    var backend = mountHost is Windows.WinFspMountHost ? "winfsp" : "dokan";
    var entry = new MountEntry { PoolId = pool.PoolId, Name = pool.Name, Target = target, ProcessId = Environment.ProcessId, Backend = backend, StartedUtc = DateTime.UtcNow.ToString("O") };
    registry.Register(entry);
    var metrics = new MetricsPublisher(host);
    var history = new HistoryRecorder(host.ConfigRoot);
    var smartCache = new MemberSmartCache(new SmartctlMonitor());
    using (mountHost) {
      var scheduler = fs.CreateScheduler();
      using var stop = new ManualResetEventSlim();
      var currentConfig = config;
      using var copies = new CopyCountLoop(host, fs, pool.Manifest);
      using var watch = new PoolWatch(host, fs, pool.Manifest, config, smartCache, () => copies.Latest, registry.Actor, target);
      using var metricsLoop = new MetricsLoop(() => {
        // SMART is sampled on its own thread and only every few minutes; this hands the publish
        // whatever was last learned rather than shelling out to smartctl here
        smartCache.RefreshInBackground(ios, m => m.PhysicalVolumeId);
        var snapshot = metrics.Publish(fs, entry, ios, smartCache.Current, copies.Latest); // live snapshot for the serve daemon (§6.13) …
        watch.Measure(snapshot);
        history.Record(snapshot); // … and its history (§6.16)
      }, _METRICS_PACE);
      // NON-REENTRANT: the timer is armed for a single shot and re-armed at the END of each tick,
      // so a slow tick (a live reload) can never overlap the next one —
      // System.Threading.Timer's periodic mode fires on a new thread-pool thread regardless, which
      // would run Pump()/metrics/reload concurrently and race the engine.
      Timer? pump = null;
      pump = new Timer(_ => {
        // an unhandled exception in a Timer callback kills the process — the background pump
        // must never take the driver-event loop down with it (process-isolation hardening)
        try {
          scheduler.Pump();
          if (registry.ConsumeReload(pool.PoolId)) // the daemon changed settings — apply them live
            currentConfig = _ReloadLive(host, store, fs, pool, watch) ?? currentConfig;
          foreach (var (opId, op, by) in registry.ConsumeOps(pool.PoolId)) { // manager-filed pool work runs HERE, in the pool's process
            var cfg = currentConfig;
            new Thread(() => _RunPoolOp(fs, pool, ios, cfg, registry, copies, watch, opId, op, by)) { IsBackground = true }.Start();
          }
        } catch (Exception e) {
          DriveBender.Logger($"[Warning]background pump tick failed: {e.Message}");
        } finally {
          if (!stop.IsSet)
            try { pump?.Change(TimeSpan.FromSeconds(1), Timeout.InfiniteTimeSpan); } catch (ObjectDisposedException) { }
        }
      }, null, TimeSpan.FromSeconds(1), Timeout.InfiniteTimeSpan);
      using var pumpHandle = pump;

      // A DEDICATED watcher, not a step in the pump tick, which is where this check used to live.
      //
      // The pump is deliberately non-reentrant: it re-arms only at the END of each tick. One unit of
      // its work is a whole file, so a drain down a member held to 64 KiB/s keeps a single tick busy
      // for minutes — and the stop check sat AFTER that work, so the unmount request was not even
      // NOTICED until the copy the operator had throttled finished. The verb waited twenty seconds,
      // reported the mount still active, and the process had to be killed. Rate-limiting a disk must
      // not cost the ability to shut down cleanly, and this poll is far too cheap to be behind the
      // work it has to interrupt.
      using var stopWatcher = new Timer(_ => {
        if (!registry.StopRequested(pool.PoolId))
          return;

        fs.AbortBackgroundWork(); // a copy already in flight stops at its next chunk
        stop.Set();
      }, null, _STOP_POLL, _STOP_POLL);

      Console.WriteLine($"Pool mounted at '{target}'. Press Ctrl+C or run 'dbmount unmount {target}' to unmount.");
      Console.CancelKeyPress += (_, e) => {
        e.Cancel = true;
        stop.Set();
      };
      stop.Wait();

      Console.WriteLine("Unmounting (flushing dirty state)…");
      metricsLoop.Dispose(); // before the engine goes and the snapshot is removed
      copies.Dispose();
      unmountAction();
      // Housekeeping only, and bounded: a throttled member must not be able to hold the unmount
      // open. What is left behind is journalled and resumes on the next mount.
      if (!scheduler.Quiesce(BackgroundScheduler.UnmountBudget, fs.AbortBackgroundWork))
        DriveBender.Logger(
          $"[Warning]Unmounting with background work still pending after {BackgroundScheduler.UnmountBudget.TotalSeconds:F0}s "
          + "(a member's rate limit, or a slow disk) — it is journalled and resumes on the next mount.");
      fs.Unmount(); // clean unmount flushes everything (FR-CLEAN-UNMOUNT)
      watch.Unmounted(target, registry.StopRequestedBy(pool.PoolId));
      registry.Unregister(pool.PoolId);
      metrics.Remove(pool.PoolId);
    }

    return 0;
#else
    if (!OperatingSystem.IsLinux())
      return _Fail(registry, pool.PoolId, "Mounting is supported on Windows (WinFsp build) and Linux (FUSE); this platform has no adapter.", 3);

    var owner = SystemdFiles.Owner(options.Owner);
    if (options.Owner != null) {
      if (owner == null)
        return _Fail(registry, pool.PoolId, $"'{options.Owner}' is no owner; give the numbers of a user and a group, as in 1000:1000.", 1);
      if (!Environment.IsPrivilegedProcess)
        return _Fail(registry, pool.PoolId, "Only root can mount a pool for another user; leave --owner out.", 1);
    }

    if (!Linux.LinuxFuseMountHost.IsFuseAvailable())
      return _Fail(registry, pool.PoolId, "FUSE is not available (/dev/fuse missing) — install fuse3 and retry.", 3);

    // Recover from a stale mount first: a previous mount whose process died without unmounting
    // leaves the target as a dead FUSE mount, and mounting over it fails ("fusermount3: failed to
    // access mountpoint … Permission denied"). Detach the dead mount so the remount can proceed.
    if (Linux.LinuxFuseMountHost.TryClearStaleMount(target))
      Console.WriteLine($"Cleared a stale mount left on '{target}' before remounting.");
    if (Linux.LinuxFuseMountHost.IsMountpoint(target))
      return _Fail(registry, pool.PoolId, $"Something is already mounted at '{target}'. Unmount it first — fusermount3 -u \"{target}\" — or pick another mount location.", 1);

    // Preflight the mountpoint BEFORE libfuse: an unprivileged FUSE mount needs write access to the
    // target, and fusermount3's refusal ("user has no write access to mountpoint") gets masked as a
    // bare EINTR when a runtime signal interrupts libfuse's waitpid. Catching it here yields a clear,
    // actionable message instead of "Interrupted system call (4)".
    if (_UnusableMountpoint(target) is { } reason)
      return _Fail(registry, pool.PoolId, reason, 1);

    var fuseEntry = new MountEntry { PoolId = pool.PoolId, Name = pool.Name, Target = target, ProcessId = Environment.ProcessId, Backend = "fuse", StartedUtc = DateTime.UtcNow.ToString("O") };
    var fuseMetrics = new MetricsPublisher(host);
    var fuseHistory = new HistoryRecorder(host.ConfigRoot);
    var fuseSmart = new MemberSmartCache(new SmartctlMonitor());
    var fuseConfig = config;
    MetricsLoop? fuseMetricsLoop = null;
    CopyCountLoop? fuseCopies = null;
    PoolWatch? fuseWatch = null;
    return Linux.LinuxFuseMountHost.Run(fs, target, options.ReadOnly, owner: owner,
      onMounted: () => {
        registry.Register(fuseEntry);
        var copies = fuseCopies = new(host, fs, pool.Manifest);
        var watch = fuseWatch = new(host, fs, pool.Manifest, config, fuseSmart, () => copies.Latest, registry.Actor, target);
        fuseMetricsLoop = new(() => {
          fuseSmart.RefreshInBackground(ios, m => m.PhysicalVolumeId);
          var snapshot = fuseMetrics.Publish(fs, fuseEntry, ios, fuseSmart.Current, copies.Latest);
          watch.Measure(snapshot);
          fuseHistory.Record(snapshot);
        }, _METRICS_PACE);
      },
      stopRequested: () => registry.StopRequested(pool.PoolId),
      onUnmounted: () => {
        fuseMetricsLoop?.Dispose(); // or it would write the snapshot again
        fuseCopies?.Dispose();
        fuseWatch?.Unmounted(target, registry.StopRequestedBy(pool.PoolId));
        registry.Unregister(pool.PoolId);
        fuseMetrics.Remove(pool.PoolId);
      },
      onTick: () => {
        if (registry.ConsumeReload(pool.PoolId))
          fuseConfig = _ReloadLive(host, store, fs, pool, fuseWatch) ?? fuseConfig;
        foreach (var (opId, op, by) in registry.ConsumeOps(pool.PoolId)) {
          var cfg = fuseConfig;
          new Thread(() => _RunPoolOp(fs, pool, ios, cfg, registry, fuseCopies!, fuseWatch!, opId, op, by)) { IsBackground = true }.Start();
        }
      });
#endif
  }

}
