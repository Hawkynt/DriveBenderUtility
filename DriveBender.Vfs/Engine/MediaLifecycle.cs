namespace DivisonM.Vfs.Engine;

public sealed record MediaLifecycleReport(int FilesMoved, int CopiesCreated, int CopiesRemoved) {
  public bool AnythingDone => this.FilesMoved + this.CopiesCreated + this.CopiesRemoved > 0;
}

/// <summary>
/// Administrative media operations over a pool's members (§1.1 whole-file model):
/// scatter-and-remove a member, replace a member, and restore the pool to its
/// duplication level. Each operation moves whole files via <see cref="WholeFilePublisher"/>
/// under journalled intents, honours failure domains (SAFE-PHYS) — with
/// <paramref name="allowSamePhysical"/> as the pool's explicit opt-in to co-locate copies
/// on one disk (bit-rot protection without disk-loss protection) — and only ever removes a
/// copy once another exists (SAFE-DUP); safe to interrupt and resume.
/// </summary>
/// <param name="admit">
/// Charges a member for a chunk of copying, blocking until its limits allow it; null for unmetered.
/// This is the path an operator most wants held down — scattering or replacing a member reads one
/// disk end to end and writes another flat out, for hours, while the pool stays mounted and in use.
/// </param>
/// <param name="poolMemberIds">
/// Every member the pool's manifest lists, online or not. Retiring a member replays the namespace
/// changes owed to members that were away (the tombstone log), and that replay forgets whatever is
/// owed to a member it is not told about — so it only runs when the full list is given, never with
/// just the members that happen to be online.
/// </param>
/// <param name="levelOf">The duplication level of a folder, where folders have one of their own; null when all have the pool's.</param>
public sealed class MediaLifecycle(IReadOnlyList<IVolumeIO> members, Journal journal, int duplicationLevel, bool allowSamePhysical = false,
  Action<IVolumeIO, long>? admit = null, IReadOnlyDictionary<Guid, MemberRole>? roles = null,
  IReadOnlyCollection<Guid>? poolMemberIds = null, Func<string, int>? levelOf = null) {

  /// <summary>The copies a file is owed: what its folder asks for, or the pool's level where nothing else is known.</summary>
  private int _LevelOf(string path) => levelOf?.Invoke(PoolPaths.GetParent(path)) ?? duplicationLevel;

  private sealed record Copy(IVolumeIO Member, string Path, bool Shadow);

  private IEnumerable<IVolumeIO> _Online => members.Where(m => m.IsOnline);

  /// <summary>How well a file is covered: independent disks by default, distinct members when same-disk copies are allowed.</summary>
  private int _Coverage(IEnumerable<Copy> copies) => allowSamePhysical
    ? copies.Select(c => c.Member.MemberId).Distinct().Count()
    : copies.Select(c => c.Member.PhysicalVolumeId).Distinct(StringComparer.OrdinalIgnoreCase).Count();

  /// <summary>The coverage the members staying behind can give a file: the duplication level, or every independent disk left.</summary>
  private MemberRole _RoleOf(IVolumeIO member)
    => roles != null && roles.TryGetValue(member.MemberId, out var role) ? role : MemberRole.Capacity;

  private int _ReachableCoverage(IVolumeIO leaving) {
    // a read-only member can keep a copy it already has, but cannot be given one
    var staying = this._Online.Where(m => m != leaving && this._RoleOf(m) != MemberRole.ReadOnly).ToArray();
    var reachable = allowSamePhysical
      ? staying.Length
      : staying.Select(m => m.PhysicalVolumeId).Distinct(StringComparer.OrdinalIgnoreCase).Count();
    return Math.Min(duplicationLevel, reachable);
  }

  /// <summary>Whether a copy exists that does not share the leaving member's fate.</summary>
  private bool _SurvivesOffDomain(IReadOnlyList<Copy> elsewhere, IVolumeIO leaving) => allowSamePhysical
    ? elsewhere.Count > 0
    : elsewhere.Any(c => !string.Equals(c.Member.PhysicalVolumeId, leaving.PhysicalVolumeId, StringComparison.OrdinalIgnoreCase));

  /// <summary>Files that are below their duplication level or missing a primary (read-only audit for health checks).</summary>
  public int CountUnderDuplicated() {
    var count = 0;
    foreach (var (path, copies) in this._EnumerateLogicalFiles())
      if (this._Coverage(copies) < this._LevelOf(path) || !copies.Any(c => !c.Shadow))
        ++count;

    return count;
  }

  /// <summary>All logical files and where their copies live (primary + shadow), across every online member.</summary>
  private Dictionary<string, List<Copy>> _EnumerateLogicalFiles() {
    var map = new Dictionary<string, List<Copy>>(StringComparer.OrdinalIgnoreCase);
    foreach (var member in this._Online)
      foreach (var (path, shadow) in this._WalkMember(member)) {
        if (!map.TryGetValue(path, out var copies))
          map.Add(path, copies = []);

        copies.Add(new(member, path, shadow));
      }

    return map;
  }

  /// <summary>Every file physically on one member, with its shadow flag (walks both the primary tree and shadow containers).</summary>
  private IEnumerable<(string path, bool shadow)> _WalkMember(IVolumeIO member) {
    var stack = new Stack<string>();
    stack.Push("");
    while (stack.Count > 0) {
      var folder = stack.Pop();
      VolumeEntry[] primaries, shadows;
      try {
        primaries = [.. member.List(folder, false)];
      } catch (PoolFsException) {
        continue;
      }

      foreach (var entry in primaries) {
        if (PoolPaths.IsHiddenName(entry.Name))
          continue;

        var childPath = folder.Length == 0 ? entry.Name : $"{folder}/{entry.Name}";
        if (entry.IsDirectory)
          stack.Push(childPath);
        else
          yield return (childPath, false);
      }

      try {
        shadows = member.FolderExists(folder, true) ? [.. member.List(folder, true)] : [];
      } catch (PoolFsException) {
        shadows = [];
      }

      foreach (var entry in shadows)
        if (!entry.IsDirectory && !PoolPaths.IsHiddenName(entry.Name))
          yield return (folder.Length == 0 ? entry.Name : $"{folder}/{entry.Name}", true);
    }
  }

  private static long _Size(Copy copy) => copy.Member.Stat(copy.Path, copy.Shadow)?.Length ?? 0;

  /// <summary>
  /// Where a copy goes. A read-only member never receives one. When a disk is being RETIRED an idle
  /// member is filled first — that is what it joined the pool for — and only then the rest, by free
  /// space; for the pool's own housekeeping (restoring duplication) an idle member is not a target
  /// at all. This used to choose by free space alone, so retiring a disk could fill a read-only one.
  /// </summary>
  private IVolumeIO? _ChooseTarget(IEnumerable<Copy> existing, long size, IVolumeIO? exclude, bool retiring) {
    var list = existing.ToArray();
    var candidates = this._Online
      .Where(m => m != exclude && m.BytesFree >= size)
      .Where(m => this._RoleOf(m) switch {
        MemberRole.ReadOnly => false,
        MemberRole.Idle => retiring,
        _ => true,
      })
      .OrderByDescending(m => retiring && this._RoleOf(m) == MemberRole.Idle)
      .ThenByDescending(m => m.BytesFree)
      .ToArray();

    var occupiedDomains = new HashSet<string>(list.Select(c => c.Member.PhysicalVolumeId), StringComparer.OrdinalIgnoreCase);
    var independent = candidates.FirstOrDefault(m => !occupiedDomains.Contains(m.PhysicalVolumeId));
    if (independent != null || !allowSamePhysical)
      return independent;

    // opted in: no independent disk left — use another member on an occupied disk, but never
    // one that already holds a copy of this file (that would duplicate onto itself)
    var holders = new HashSet<Guid>(list.Select(c => c.Member.MemberId));
    return candidates.FirstOrDefault(m => !holders.Contains(m.MemberId));
  }

  /// <summary>
  /// Scatters a member's data over the remaining members and removes it: every file it
  /// holds is guaranteed to still exist on an independent failure domain before its copy
  /// here is deleted (SAFE-DUP), so no interruption loses data.
  /// </summary>
  public MediaLifecycleReport ScatterAndRemove(Guid memberId) {
    var leaving = members.FirstOrDefault(m => m.MemberId == memberId)
                  ?? throw new PoolFsException(PoolFsError.NotFound, $"No member {memberId} in the pool");
    if (this._Online.Count(m => m != leaving) == 0)
      throw new PoolFsException(PoolFsError.NoSpace, "No other online member to scatter onto");

    this._ReconcileBeforeRetiring();
    this._leavingId = memberId;

    var moved = 0;
    var removed = 0;
    foreach (var (path, allCopies) in this._EnumerateLogicalFiles()) {
      var here = allCopies.Where(c => c.Member.MemberId == memberId).ToList();
      if (here.Count == 0)
        continue;

      var elsewhere = allCopies.Where(c => c.Member.MemberId != memberId).ToList();
      moved += this._ConvergeCopies(path, allCopies);
      foreach (var copy in here) {
        // Before this copy goes, the members that stay must hold the file at its duplication level —
        // or on every independent disk left, when fewer remain. It used to be enough that ONE copy
        // survived elsewhere, and no new ones were made: retiring a disk with duplication 2 and a disk
        // to spare left every file it held with a single copy until some later mount's healer caught
        // up, so protection quietly halved at the very moment somebody was changing hardware.
        while (this._Coverage(elsewhere) < this._ReachableCoverage(leaving) || !this._SurvivesOffDomain(elsewhere, leaving)) {
          var size = _Size(copy);
          var target = this._ChooseTarget(elsewhere, size, leaving, retiring: true);
          if (target == null) {
            if (this._SurvivesOffDomain(elsewhere, leaving)) {
              DriveBender.Logger($"[Warning]'{path}' is below its duplication level after removing '{leaving.DisplayName}' — no room for another copy; the healer will retry");
              break;
            }

            throw new PoolFsException(PoolFsError.NoSpace, $"Nowhere to move '{path}' off '{leaving.DisplayName}'");
          }

          var sequence = journal.LogIntent(JournalOp.Rebalance, path, memberId: target.MemberId);
          var parent = PoolPaths.GetParent(path);
          if (parent.Length > 0)
            target.EnsureFolder(parent, copy.Shadow);

          WholeFilePublisher.CopyBetween(copy.Member, path, copy.Shadow, target, path, copy.Shadow,
            admit: WholeFilePublisher.Pace(admit, copy.Member, target));
          journal.Complete(sequence, JournalOp.Rebalance);
          elsewhere.Add(new(target, path, copy.Shadow));
          ++moved;
        }

        copy.Member.Delete(path, copy.Shadow);
        ++removed;
      }
    }

    moved += this._ScatterRecoverables(leaving);

    DriveBender.Logger($"Removed media '{leaving.DisplayName}': {moved} file(s) relocated, {removed} copy(ies) cleared");
    return new(moved, moved, removed);
  }

  /// <summary>
  /// Does what a mount does before it serves anything, while every member is still here to answer:
  /// finishes the journal's interrupted operations and replays the namespace changes owed to members
  /// that were away.
  ///
  /// Retiring a member used to skip both, and the member being retired is often the one that knows
  /// most. A write the power cut left open, acknowledged on that member's copy only, is replayed by
  /// byte range FROM that copy; once the member is gone, recovery can only fall back to "the newest
  /// copy wins" for the whole file, and a block acknowledged on another copy is overwritten by it. A
  /// member that was online while another was away also holds the only tombstones telling the
  /// returning one which of its files were deleted or renamed meanwhile — and those leave with it.
  ///
  /// Only for a pool nobody has mounted (the callers hold the engine lock): run behind a live engine,
  /// recovery would take its in-flight intents for interrupted ones.
  /// </summary>
  private void _ReconcileBeforeRetiring() {
    journal.ReconcileMirrors();
    var online = this._Online.ToArray();
    var snapshots = new PoolSnapshots(online, journal, () => DateTime.UtcNow, admit);
    var report = new PoolRecovery(online, journal, admit, snapshots).Run();
    if (report.AnythingDone)
      DriveBender.Logger($"Recovery before retiring media: {report.RolledForward} rolled forward, {report.Reconciled} reconciled, {report.TempsRemoved} staging files removed");

    if (poolMemberIds == null)
      return;

    var replayed = new TombstoneLog(online).Replay(online, poolMemberIds);
    if (replayed > 0)
      DriveBender.Logger($"Applied {replayed} missed namespace change(s) from the tombstone log before retiring media");
  }

  /// <summary>
  /// Brings every copy of a file to the same content before one of them is deleted, by the rule
  /// recovery uses: the newest copy wins, and a tie goes to the content most copies already hold.
  ///
  /// The scatter used to delete the leaving copy as soon as ANOTHER copy existed, without asking
  /// whether the two agreed. A member that was away while the file was edited comes back holding the
  /// old version; retire the member that took the edit before the pool is mounted again and the edit
  /// is deleted, with the stale copy left behind as the file.
  ///
  /// Copies that agree in length and modification time are taken as one version without reading
  /// them: neither rule could prefer one over the other anyway, and a member being retired is read
  /// end to end already for every file it has to give away. Only when they disagree are they hashed —
  /// a copy that merely carries another time is not rewritten.
  /// </summary>
  /// <returns>How many copies were rewritten.</returns>
  private int _ConvergeCopies(string path, IReadOnlyList<Copy> copies) {
    if (copies.Count < 2)
      return 0;

    var stated = new List<(Copy copy, long length, DateTime written)>();
    foreach (var copy in copies)
      if (copy.Member.Stat(copy.Path, copy.Shadow) is { IsDirectory: false } meta)
        stated.Add((copy, meta.Length, meta.LastWriteTimeUtc));

    if (stated.Count < 2 || stated.All(s => s.length == stated[0].length && s.written == stated[0].written))
      return 0;

    var hashed = new List<(Copy copy, DateTime written, string hash)>();
    foreach (var (copy, _, written) in stated)
      try {
        using var stream = copy.Member.OpenRead(copy.Path, copy.Shadow);
        hashed.Add((copy, written, ChecksumDatabase.HashOf(stream))); // streamed
      } catch (PoolFsException) {
        // an unreadable copy can neither win nor be trusted to agree; it is left as it is
      }

    if (hashed.Count < 2)
      return 0;

    var winner = hashed
      .OrderByDescending(h => h.written.Ticks)
      .ThenByDescending(h => hashed.Count(o => o.hash == h.hash))
      .First();

    var rewritten = 0;
    foreach (var (copy, _, hash) in hashed) {
      if (hash == winner.hash)
        continue;

      // Newest wins, as in recovery, but nothing proves the newer copy is the one that matters: two
      // copies edited outside the pool are a conflict. The version about to be overwritten is kept
      // under conflicts/ on its own member first, as a scrub keeps it. When that fails the retire
      // stops here: overwriting would lose that version, and going on would delete the newer one
      // with the leaving member.
      if (copy.Member.MemberId != this._leavingId)
        _KeepAsConflict(copy, path);

      var sequence = journal.LogIntent(JournalOp.Rebalance, path, memberId: copy.Member.MemberId);
      WholeFilePublisher.CopyBetween(winner.copy.Member, path, winner.copy.Shadow, copy.Member, path, copy.Shadow,
        admit: WholeFilePublisher.Pace(admit, winner.copy.Member, copy.Member));
      journal.Complete(sequence, JournalOp.Rebalance);
      ++rewritten;
    }

    if (rewritten > 0)
      DriveBender.Logger($" - '{path}': {rewritten} copy(ies) brought up to the newest version on '{winner.copy.Member.DisplayName}' before retiring media");

    return rewritten;
  }

  /// <summary>The member being retired by the running scatter; its copies are going anyway.</summary>
  private Guid _leavingId;

  private static void _KeepAsConflict(Copy copy, string path) {
    var kept = $"{PoolPaths.UtilityFolderName}/conflicts/{path}.retire.{Guid.NewGuid():N}";
    try {
      copy.Member.EnsureFolder(PoolPaths.GetParent(kept), false);
      WholeFilePublisher.CopyBetween(copy.Member, path, copy.Shadow, copy.Member, kept, false);
      DriveBender.Logger($" - '{path}': the version on '{copy.Member.DisplayName}' differs and is kept as {kept}");
    } catch (PoolFsException e) {
      throw new PoolFsException(e.Error,
        $"'{path}' has differing copies, and the one on '{copy.Member.DisplayName}' could not be preserved before converging them ({e.Message}); its copies were left as they are and the member was not removed", e);
    }
  }

  /// <summary>
  /// Moves the leaving member's RECYCLE BIN and SNAPSHOT STORE onto the members that stay.
  ///
  /// The scatter above walks the visible namespace, and that walk skips the pool's own hidden tree —
  /// correctly, because most of what is in there is per-member bookkeeping (this member's journal,
  /// its manifest mirror, its checksums) which belongs to the disk and must not be scattered. The
  /// recycle bin is the exception: it is USER DATA, kept precisely so somebody can still ask for it,
  /// and it was going out of the door with the disk. The verb promises to scatter a member's data
  /// before removing it, and answered that promise by silently destroying every recoverable file
  /// that happened to live on the member being removed.
  ///
  /// Copied before the original is dropped, like everything else here, so an interruption leaves the
  /// version on one member or both and never on neither.
  /// </summary>
  private int _ScatterRecoverables(IVolumeIO leaving) {
    var moved = 0;
    foreach (var root in new[] { PoolTrash.TrashPrefix, PoolSnapshots.SnapshotPrefix })
      moved += this._ScatterHiddenTree(leaving, root);

    return moved;
  }

  /// <summary>The sidecars that describe a kept file, named after it: the bin's and the snapshot store's.</summary>
  private static readonly string[] _SIDECAR_SUFFIXES = [".trashinfo", PoolSnapshots.InfoSuffix];

  /// <summary>
  /// Moves one recoverable tree off the leaving member, each kept file TOGETHER with its sidecar.
  ///
  /// The two were placed one file at a time, each on whichever member had the most room at that
  /// moment — and moving the file changes which member that is. A snapshot version landed on one disk
  /// and the sidecar naming it on another: the store only sees a version whose sidecar sits beside it,
  /// so the version was on a disk, paid for, and invisible, and the snapshot reported it lost. A bin
  /// entry split the same way lost its deletion date, and its sidecar was left describing nothing.
  /// </summary>
  private int _ScatterHiddenTree(IVolumeIO leaving, string root) {
    var moved = 0;
    var files = this._WalkFolder(leaving, root).ToList();
    var present = new HashSet<string>(files, StringComparer.OrdinalIgnoreCase);
    foreach (var path in files) {
      // a sidecar travels with the file it describes; only one whose file is gone travels alone
      if (_SIDECAR_SUFFIXES.Any(s => path.EndsWith(s, StringComparison.OrdinalIgnoreCase) && present.Contains(path[..^s.Length])))
        continue;

      string[] unit = [path, .. _SIDECAR_SUFFIXES.Select(s => path + s).Where(present.Contains)];
      var size = unit.Sum(file => leaving.Stat(file, false)?.Length ?? 0);
      var target = this._ChooseTarget([], size, leaving, retiring: true);
      if (target == null) {
        // Said out loud rather than swallowed: the bin is the one thing here that has no second
        // copy anywhere, so failing to place it is the difference between "moved" and "gone".
        DriveBender.Logger($"[Warning]Nowhere to move recoverable '{path}' off '{leaving.DisplayName}' — it stays on the removed member");
        continue;
      }

      var parent = PoolPaths.GetParent(path);
      if (parent.Length > 0)
        target.EnsureFolder(parent, false);

      // every half copied before any original goes, and the sidecars go first: an interruption leaves
      // the entry whole on one member or both, never a sidecar describing a file that is not there
      foreach (var file in unit) {
        var sequence = journal.LogIntent(JournalOp.Rebalance, file, memberId: target.MemberId);
        WholeFilePublisher.CopyBetween(leaving, file, false, target, file, false,
          admit: WholeFilePublisher.Pace(admit, leaving, target));
        journal.Complete(sequence, JournalOp.Rebalance);
      }

      for (var index = unit.Length - 1; index >= 0; --index) {
        leaving.Delete(unit[index], false);
        ++moved;
      }
    }

    return moved;
  }

  /// <summary>Every file under one folder of a member, hidden names included — the walk above deliberately excludes them.</summary>
  private IEnumerable<string> _WalkFolder(IVolumeIO member, string root) {
    var stack = new Stack<string>();
    stack.Push(root);
    while (stack.Count > 0) {
      var folder = stack.Pop();
      VolumeEntry[] entries;
      try {
        entries = [.. member.List(folder, false)];
      } catch (PoolFsException) {
        continue; // the bin may simply not exist on this member
      }

      foreach (var entry in entries) {
        var child = $"{folder}/{entry.Name}";
        if (entry.IsDirectory)
          stack.Push(child);
        else
          yield return child;
      }
    }
  }

  /// <summary>
  /// Migrates every file from <paramref name="oldMemberId"/> onto <paramref name="replacement"/>
  /// (same primary/shadow role), then clears the old member — a like-for-like swap that keeps
  /// the failure-domain layout intact.
  /// </summary>
  public MediaLifecycleReport Replace(Guid oldMemberId, IVolumeIO replacement) {
    var old = members.FirstOrDefault(m => m.MemberId == oldMemberId)
              ?? throw new PoolFsException(PoolFsError.NotFound, $"No member {oldMemberId} in the pool");

    // NEVER replace from a member we cannot read: _WalkMember swallows per-folder errors, so an
    // offline/dying source would migrate ZERO files, "succeed", and let the caller drop it from the
    // manifest — silently abandoning all its data. Refuse instead so the data is not lost (SAFE-DUP).
    if (!old.IsOnline)
      throw new PoolFsException(PoolFsError.Offline, $"Cannot replace '{old.DisplayName}' — it is offline; its data would be abandoned. Bring it online, or use restore/remove-media which rebuild from surviving copies.");

    // the same reasoning as for a scatter: a journal intent naming the old member, or a tombstone
    // only it carries, cannot be acted on once it has left
    this._ReconcileBeforeRetiring();

    var moved = 0;
    foreach (var (path, shadow) in this._WalkMember(old).ToArray()) {
      var sequence = journal.LogIntent(JournalOp.Rebalance, path, memberId: replacement.MemberId);
      var parent = PoolPaths.GetParent(path);
      if (parent.Length > 0)
        replacement.EnsureFolder(parent, shadow);

      WholeFilePublisher.CopyBetween(old, path, shadow, replacement, path, shadow,
        admit: WholeFilePublisher.Pace(admit, old, replacement));
      journal.Complete(sequence, JournalOp.Rebalance);
      old.Delete(path, shadow);
      ++moved;
    }

    moved += this._MigrateRecoverables(old, replacement);

    DriveBender.Logger($"Replaced media '{old.DisplayName}' with '{replacement.DisplayName}': {moved} file(s) migrated");
    return new(moved, moved, moved);
  }

  /// <summary>
  /// Carries the member's RECOVERABLE hidden trees — the recycle bin and the snapshot store — onto
  /// the replacement.
  ///
  /// <see cref="_WalkMember"/> skips hidden names, and it is right to: the rest of the utility folder
  /// is a per-member mirror — the journal, the manifest copy, the checksum database — that the pool
  /// rebuilds on the new disk anyway. These two are not mirrors. They hold the ONLY copy of what is
  /// in them, and replace ends by dropping the old member from the manifest, so whatever is left
  /// behind here is gone at that moment: no error, nothing to notice, and a recycle bin that was
  /// offering the file a minute ago now empty.
  ///
  /// The remove path learned this twice — first for the bin, then for the snapshot versions. This is
  /// the same lesson on the sibling operation, which was never checked and is the worse one to get
  /// wrong, because remove at least leaves the data where it was.
  /// </summary>
  private int _MigrateRecoverables(IVolumeIO old, IVolumeIO replacement) {
    var moved = 0;
    foreach (var root in new[] { PoolTrash.TrashPrefix, PoolSnapshots.SnapshotPrefix })
      foreach (var path in this._WalkFolder(old, root).ToArray()) {
        var parent = PoolPaths.GetParent(path);
        if (parent.Length > 0)
          replacement.EnsureFolder(parent, false);

        var sequence = journal.LogIntent(JournalOp.Rebalance, path, memberId: replacement.MemberId);
        WholeFilePublisher.CopyBetween(old, path, false, replacement, path, false,
          admit: WholeFilePublisher.Pace(admit, old, replacement));
        journal.Complete(sequence, JournalOp.Rebalance);
        old.Delete(path, false);
        ++moved;
      }

    return moved;
  }

  /// <summary>
  /// Restores the pool to its duplication level: promotes a shadow to primary where the
  /// primary is missing, and creates missing shadow copies on independent failure domains
  /// (SAFE-DUP / SAFE-PHYS). Reuses existing copies as the source — no data is fetched twice.
  /// </summary>
  /// <param name="operation">
  /// Reports which file is being restored and how far through the pass it is, and carries the
  /// caller's cancellation. Stopping is checked BETWEEN files: a copy abandoned half-written is
  /// the very state this method exists to repair.
  /// </param>
  public MediaLifecycleReport RestorePool(OperationContext? operation = null) {
    var context = operation ?? OperationContext.None;
    var created = 0;

    // materialised up front so the count is REAL. The walk is metadata-only and cheap next to the
    // copying that follows, and a progress bar whose total grows as it goes is worse than none.
    context.Phase("looking at what the members hold");
    var files = this._EnumerateLogicalFiles();
    long done = 0;

    foreach (var (path, copies) in files) {
      context.ThrowIfStopping();
      context.Step(done++, files.Count, path);
      var distinctDomains = this._Coverage(copies);
      var hasPrimary = copies.Any(c => !c.Shadow);
      var source = copies[0];

      // promote a shadow to primary when no primary survives (FixMissingPrimaries) — streamed
      if (!hasPrimary) {
        var sequence = journal.LogIntent(JournalOp.ShadowCreate, path, memberId: source.Member.MemberId);
        WholeFilePublisher.CopyBetween(source.Member, path, true, source.Member, path, false,
          admit: WholeFilePublisher.Pace(admit, source.Member, source.Member));
        source.Member.Delete(path, true);
        journal.Complete(sequence, JournalOp.ShadowCreate);
        copies[0] = source with { Shadow = false };
        ++created;
      }

      // create missing shadow copies up to the duplication level (FixMissingShadowCopies) — streamed
      var level = this._LevelOf(path);
      while (distinctDomains < level) {
        var size = _Size(copies[0]);
        var target = this._ChooseTarget(copies, size, null, retiring: false);
        if (target == null)
          break; // not placeable without co-locating (SAFE-PHYS) — leave for later

        var sequence = journal.LogIntent(JournalOp.ShadowCreate, path, memberId: target.MemberId);
        var parent = PoolPaths.GetParent(path);
        if (parent.Length > 0)
          target.EnsureFolder(parent, true);

        WholeFilePublisher.CopyBetween(copies[0].Member, path, copies[0].Shadow, target, path, true,
          admit: WholeFilePublisher.Pace(admit, copies[0].Member, target));
        journal.Complete(sequence, JournalOp.ShadowCreate);
        copies.Add(new(target, path, true));
        ++distinctDomains;
        ++created;
      }
    }

    context.Step(done, files.Count, "done");
    DriveBender.Logger($"Restored pool: {created} copy(ies) created/promoted to reach the duplication level");
    return new(0, created, 0);
  }

  /// <summary>
  /// Restores duplication on a pool that is MOUNTED, through the engine's own healer rather than by
  /// copying between the members behind its back.
  ///
  /// <see cref="RestorePool"/> is the right tool for a pool nobody is using. Run against a live mount
  /// — the daemon did exactly that for pool-restore and pool-health --fix — it copied files the
  /// engine was serving with none of the healer's protection: no namespace gate, no lease, no check
  /// for a file being open or written, no watch on the source, no refresh of the engine's copy list.
  /// Promoting a lone shadow copied it to a primary and deleted the shadow; a write that landed in
  /// between went to the shadow, the rename published the image taken before it, and the delete
  /// removed the only copy that held the write. Creating a shadow could likewise publish a stale
  /// image over one the engine had just written.
  ///
  /// The healer already does this work with all of those guards, so the mounted case asks it to and
  /// waits for it to settle. It runs on the scheduler's pump, which is the only thread allowed to
  /// advance it.
  /// </summary>
  /// <param name="settleCheckEvery">How often the pool is counted for progress; the walk is metadata only, but a whole pool.</param>
  /// <param name="giveUpAfter">
  /// How long the count may stay the same before this stops waiting. A file held open is deferred by
  /// the healer for as long as it stays open, so "nothing pending" can be a long time coming; the
  /// work is not abandoned, it carries on in the background, it is just no longer waited for.
  /// </param>
  public MediaLifecycleReport RestoreMounted(PoolFileSystem fs, OperationContext? operation = null,
    TimeSpan? settleCheckEvery = null, TimeSpan? giveUpAfter = null) {
    if (!fs.IsMounted)
      return this.RestorePool(operation);

    if (fs.IsReadOnly)
      throw new PoolFsException(PoolFsError.AccessDenied, "The pool is mounted read-only; its healer does not change members. Remount it writable, or unmount it, to restore duplication.");

    var context = operation ?? OperationContext.None;
    var checkEvery = settleCheckEvery ?? TimeSpan.FromSeconds(30);
    var stallLimit = giveUpAfter ?? TimeSpan.FromMinutes(10);

    context.Phase("looking at what the members hold");
    var owedAtStart = this.CountUnderDuplicated();

    // A restore is asked for because somebody believes the disks no longer hold what the engine
    // thinks — a copy lost to a bad sector or deleted by hand. The engine's cached copy lists still
    // describe the copies as they were, and a healer going by those finds every file whole. Drop
    // them, as a member coming or going does, so the heal looks at the members themselves.
    fs.Placement.InvalidateAll();
    fs.RequestHeal();

    var owed = owedAtStart;
    var lastCheck = Environment.TickCount64;
    var lastProgress = lastCheck;
    while (fs.HealPending) {
      context.ThrowIfStopping();
      Thread.Sleep(50);

      var now = Environment.TickCount64;
      if (now - lastCheck < checkEvery.TotalMilliseconds)
        continue;

      lastCheck = now;
      var current = this.CountUnderDuplicated();
      context.Step(Math.Max(0, owedAtStart - current), owedAtStart, "the pool's healer is restoring copies");

      // Pending can stay true for a file that is merely held open, whole or not; once nothing is
      // owed any more there is nothing left worth waiting for.
      if (current == 0)
        break;

      if (current < owed) {
        owed = current;
        lastProgress = now;
      } else if (now - lastProgress >= stallLimit.TotalMilliseconds) {
        DriveBender.Logger($"[Warning]Restore stopped waiting with {current} file(s) still below their duplication level — they are in use or have nowhere to go; the healer keeps trying in the background");
        break;
      }
    }

    var left = this.CountUnderDuplicated();
    context.Step(owedAtStart, owedAtStart, "done");
    var restored = Math.Max(0, owedAtStart - left);
    DriveBender.Logger($"Restored pool through its healer: {restored} file(s) brought back to their duplication level, {left} still owed");
    return new(0, restored, 0);
  }

}
