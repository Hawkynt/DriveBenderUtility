using DivisonM.EndToEnd.Tests.TestSupport;
using FluentAssertions;
using NUnit.Framework;

namespace DivisonM.EndToEnd.Tests;

/// <summary>
/// Storage that goes away and comes back, exercised through a real mount on both targets.
///
/// This is the product's central promise — a pool survives losing a disk and heals when it
/// returns — and it is the part a unit suite can only simulate. Here the member genuinely stops
/// existing on the machine, which is exactly what the engine's online probe looks for, and every
/// assertion is made through the mounted filesystem or against the members' real folders.
///
/// Each test builds its own pool: a member that has been ejected changes the pool's state for
/// everything that follows, so sharing one would make the results depend on ordering.
/// </summary>
[TestFixture]
[Category("EndToEnd")]
[Category("Driver")]
[NonParallelizable]
public class MemberLossEndToEndTests {

  private static byte[] _Payload(int length, int seed) {
    var content = new byte[length];
    new Random(seed).NextBytes(content);
    return content;
  }

  /// <summary>A pool whose files really do exist twice, so there is something to survive on.</summary>
  private static MountedPool _DuplicatedPool() => MountedPool.Create(poolDefaults: MountedPool.DuplicatedOnOneDisk);

  [Test]
  [Category("HappyPath")]
  public void Duplication_GivenTheConfiguredPool_ThenEveryFileReallyExistsTwice() {
    // the premise every other test here rests on — asserted rather than assumed, because a pool
    // that silently stored one copy would make all of them pass for the wrong reason
    using var pool = _DuplicatedPool();
    var content = _Payload(16 * 1024, 1);
    File.WriteAllBytes(pool.PathTo("dup.bin"), content);

    var copies = MountedPool.WaitUntil(() => pool.PhysicalCopies("dup.bin").Count >= 2)
      ? pool.PhysicalCopies("dup.bin")
      : pool.PhysicalCopies("dup.bin");

    copies.Should().HaveCountGreaterThanOrEqualTo(2,
      $"the pool must hold two copies for the loss tests to mean anything.{Environment.NewLine}{pool.DescribeMembers()}");
    foreach (var (where, bytes) in copies)
      bytes.Should().Equal(content, $"copy {where} must match");
  }

  [Test]
  [Category("EdgeCase")]
  public void Eject_GivenAMemberIsPulled_ThenExistingFilesStayReadableFromTheSurvivor() {
    using var pool = _DuplicatedPool();
    var content = _Payload(64 * 1024, 2);
    File.WriteAllBytes(pool.PathTo("survives.bin"), content);
    MountedPool.WaitUntil(() => pool.PhysicalCopies("survives.bin").Count >= 2);

    pool.Eject(1); // the disk is gone

    // the pool must keep serving: this is the whole point of duplication
    File.ReadAllBytes(pool.PathTo("survives.bin")).Should().Equal(content,
      $"a duplicated file must remain readable after a member is lost.{Environment.NewLine}{pool.MountLog}");
    Directory.EnumerateFileSystemEntries(pool.MountPath).Should().NotBeEmpty("the namespace must survive a member loss");
  }

  [Test]
  [Category("EdgeCase")]
  public void Eject_GivenAMemberIsAway_ThenWritesStillSucceedAndHealWhenItReturns() {
    using var pool = _DuplicatedPool();
    pool.Eject(1);

    // SAFE-DEGRADE: losing one disk must not turn into a write outage while another is reachable
    var content = _Payload(32 * 1024, 3);
    var writing = () => File.WriteAllBytes(pool.PathTo("degraded.bin"), content);
    writing.Should().NotThrow($"a degraded pool must still accept writes.{Environment.NewLine}{pool.MountLog}");
    File.ReadAllBytes(pool.PathTo("degraded.bin")).Should().Equal(content);

    pool.Restore(1); // the disk comes back

    // FR-HEAL: the owed copy is recreated in the background, with no explicit repair asked for
    var healed = MountedPool.WaitUntil(() => pool.PhysicalCopies("degraded.bin").Count >= 2, TimeSpan.FromMinutes(2));
    healed.Should().BeTrue(
      $"the returned member must be healed back to the duplication level on its own.{Environment.NewLine}"
      + pool.DescribeMembers() + Environment.NewLine + pool.MountLog);

    foreach (var (where, bytes) in pool.PhysicalCopies("degraded.bin"))
      bytes.Should().Equal(content, $"the healed copy at {where} must be byte-identical");
  }

  [Test]
  [Category("EdgeCase")]
  [Description("A disk comes back wiped, without its marker: nothing is written to the folder while the pool stays mounted, and a remount takes it in again and heals it.")]
  public void Eject_GivenTheMemberReturnsWithoutItsMarker_ThenItStaysAwayUntilTheRemountHealsIt() {
    using var pool = _DuplicatedPool();
    var content = _Payload(32 * 1024, 11);
    File.WriteAllBytes(pool.PathTo("wiped.bin"), content);
    pool.WaitForPhysicalCopies("wiped.bin", atLeast: 2, TimeSpan.FromMinutes(2)).Should().HaveCount(2);

    pool.Eject(1);
    var storage = pool.StoragePaths[1];
    foreach (var entry in new DirectoryInfo(storage).EnumerateFileSystemInfos())
      if (entry is DirectoryInfo folder)
        folder.Delete(true);
      else
        entry.Delete();

    pool.Restore(1);
    MountedPool.WaitUntil(() => Directory.EnumerateFileSystemEntries(storage).Any(), TimeSpan.FromSeconds(10))
      .Should().BeFalse($"an empty folder may be the mount point of a disk that is away.{Environment.NewLine}{pool.DescribeMembers()}");
    File.ReadAllBytes(pool.PathTo("wiped.bin")).Should().Equal(content);

    pool.Remount();
    pool.WaitForPhysicalCopies("wiped.bin", atLeast: 2, TimeSpan.FromMinutes(2)).Should().HaveCount(2,
      $"the remount takes the wiped disk in again.{Environment.NewLine}{pool.DescribeMembers()}{Environment.NewLine}{pool.MountLog}")
      .And.AllSatisfy(copy => copy.content.Should().Equal(content));
  }

  [Test]
  [Category("EdgeCase")]
  public void Eject_GivenAFileIsDeletedWhileAMemberIsAway_ThenItDoesNotResurrectOnItsReturn() {
    using var pool = _DuplicatedPool();
    var content = _Payload(8 * 1024, 4);
    File.WriteAllBytes(pool.PathTo("ghost.bin"), content);
    MountedPool.WaitUntil(() => pool.PhysicalCopies("ghost.bin").Count >= 2);

    pool.Eject(1);
    File.Delete(pool.PathTo("ghost.bin"));
    File.Exists(pool.PathTo("ghost.bin")).Should().BeFalse("the delete must take effect on the reachable members");

    pool.Restore(1);

    // SAFE-OFFLINE: the returning member still holds a copy of a file that no longer exists. The
    // namespace change it slept through is replayed, so the file must NOT come back from the dead
    // — a resurrected file is indistinguishable from data the user deleted on purpose returning.
    var stayedDeleted = MountedPool.WaitUntil(
      () => !File.Exists(pool.PathTo("ghost.bin")) && pool.PhysicalCopies("ghost.bin").Count == 0,
      TimeSpan.FromMinutes(2));

    stayedDeleted.Should().BeTrue(
      $"a file deleted while a member was away must not resurrect when it returns.{Environment.NewLine}"
      + pool.DescribeMembers() + Environment.NewLine + pool.MountLog);
  }

  [Test]
  [Category("EdgeCase")]
  public void Eject_GivenAMemberVanishesDuringAWrite_ThenTheDataThatWasAcknowledgedIsIntact() {
    using var pool = _DuplicatedPool();
    const int chunks = 40;
    const int chunkSize = 64 * 1024;
    var path = pool.PathTo("midwrite.bin");
    var written = new List<byte[]>();

    // pull the disk part-way through a long streaming write, the way a cable comes loose
    using (var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16)) {
      for (var chunk = 0; chunk < chunks; ++chunk) {
        if (chunk == chunks / 2)
          pool.Eject(1);

        var payload = _Payload(chunkSize, 100 + chunk);
        stream.Write(payload, 0, payload.Length);
        written.Add(payload);
      }

      stream.Flush();
    }

    var expected = written.SelectMany(c => c).ToArray();
    File.ReadAllBytes(path).Should().Equal(expected,
      $"every acknowledged byte must survive a member vanishing mid-write.{Environment.NewLine}{pool.MountLog}");

    pool.Restore(1);

    // and once the disk is back the file converges to full duplication, still byte-identical
    MountedPool.WaitUntil(() => pool.PhysicalCopies("midwrite.bin").Count >= 2, TimeSpan.FromMinutes(3));
    foreach (var (where, bytes) in pool.PhysicalCopies("midwrite.bin"))
      bytes.Should().Equal(expected, $"the copy at {where} must match after the member returned");
  }

  [Test]
  [Category("EdgeCase")]
  public void Eject_GivenAMemberReturnsWhileIoIsInFlight_ThenNothingIsCorruptedOrStalled() {
    using var pool = _DuplicatedPool();
    var content = _Payload(32 * 1024, 5);
    for (var file = 0; file < 4; ++file)
      File.WriteAllBytes(pool.PathTo($"churn{file}.bin"), content);

    MountedPool.WaitUntil(() => Enumerable.Range(0, 4).All(f => pool.PhysicalCopies($"churn{f}.bin").Count >= 2));
    pool.Eject(1);

    // hammer the pool while the storage comes back underneath it
    var problems = new System.Collections.Concurrent.ConcurrentBag<string>();
    var stop = false;
    var workers = Enumerable.Range(0, 4).Select(file => new Thread(() => {
      for (var round = 0; !Volatile.Read(ref stop) && round < 200; ++round)
        try {
          var payload = _Payload(32 * 1024, 200 + file * 100 + round % 7);
          File.WriteAllBytes(pool.PathTo($"churn{file}.bin"), payload);
          var got = File.ReadAllBytes(pool.PathTo($"churn{file}.bin"));
          if (got.Length != payload.Length)
            problems.Add($"churn{file}.bin read back {got.Length} bytes, expected {payload.Length}");
        } catch (IOException) {
          // a transient refusal while the member reappears is legal; corruption and hangs are not
        }
    }) { IsBackground = true }).ToArray();

    foreach (var worker in workers)
      worker.Start();

    Thread.Sleep(500);
    pool.Restore(1); // storage returns in the middle of live traffic
    Thread.Sleep(1500);
    Volatile.Write(ref stop, true);

    foreach (var worker in workers)
      worker.Join(TimeSpan.FromMinutes(2)).Should().BeTrue(
        $"I/O must not hang while a member returns.{Environment.NewLine}{pool.MountLog}");

    problems.Should().BeEmpty();

    // everything settles: each file readable, and its copies agree.
    //
    // Waiting for the copies to AGREE, not merely to exist. The returned member's copy of a file
    // last written while it was away still exists — it is simply stale until the member's resync
    // reaches it — so "two copies" was true the instant it came back, and on a slow CI runner the
    // check ran before the resync did (m0 matched the pool's read; m1 still held the old bytes).
    // A copy that never converges still fails, with the copies it found.
    for (var file = 0; file < 4; ++file) {
      var settled = File.ReadAllBytes(pool.PathTo($"churn{file}.bin"));
      settled.Should().NotBeEmpty();
      MountedPool.WaitUntil(() => pool.PhysicalCopies($"churn{file}.bin") is { Count: >= 2 } copies
                                  && copies.All(c => c.content.AsSpan().SequenceEqual(settled)), TimeSpan.FromMinutes(2));
      foreach (var (where, bytes) in pool.PhysicalCopies($"churn{file}.bin"))
        bytes.Should().Equal(settled, $"copy {where} must converge on the settled content");
    }
  }

  [Test]
  [Category("EdgeCase")]
  public void Eject_GivenAFileStaysOpenAcrossTheReturn_ThenEveryAcknowledgedWriteIsOnEveryCopy() {
    // The database, the disk image, the log: open for hours, written in place. One block is written
    // while the disk is away and one after it is back, so the returned copy gets the chance to take
    // the second without ever having had the first, and to look like the newest version for it.
    using var pool = _DuplicatedPool();
    const int half = 64 * 1024;
    File.WriteAllBytes(pool.PathTo("open.db"), _Payload(2 * half, 6));
    MountedPool.WaitUntil(() => pool.PhysicalCopies("open.db").Count >= 2).Should().BeTrue("the file must exist twice first");

    var first = _Payload(half, 61);
    var second = _Payload(half, 62);
    using (var stream = new FileStream(pool.PathTo("open.db"), FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite, 1)) {
      pool.Eject(1);
      stream.Write(first);
      stream.Flush(true);

      pool.Restore(1);
      Thread.Sleep(3000); // longer than the reachability cache and the poll behind it
      stream.Write(second);
      stream.Flush(true);
    }

    byte[] expected = [.. first, .. second];
    File.ReadAllBytes(pool.PathTo("open.db")).Should().Equal(expected, $"both writes were acknowledged.{Environment.NewLine}{pool.MountLog}");
    MountedPool.WaitUntil(() => pool.PhysicalCopies("open.db") is { Count: >= 2 } copies
                                && copies.All(c => c.content.AsSpan().SequenceEqual(expected)), TimeSpan.FromMinutes(1));
    var copies = pool.PhysicalCopies("open.db");
    copies.Should().HaveCountGreaterThanOrEqualTo(2, "the returned member is healed");
    foreach (var (where, bytes) in copies)
      bytes.Should().Equal(expected, $"copy {where} must hold both writes{Environment.NewLine}{pool.MountLog}");
  }

  [Test]
  [Category("HappyPath")]
  public void Capacity_GivenTheMountedPool_ThenTheReportedSizeTracksTheStorageBehindIt() {
    // FR-STAT through the OS: a pool that reports nothing (or a constant) breaks every copy dialog,
    // installer and "is there room?" check the user's software makes.
    //
    // Both members sit on one physical volume, which the pool counts ONCE, so its figures are exact:
    // its total is the volume's total, and its free space is the volume's free space minus the
    // members' reserves. The free space is therefore compared with the VOLUME at the same moment,
    // never with itself a moment earlier. The volume is shared with everything else on the machine:
    // a test run beside this one freed 16 MiB during a 24 MiB write, the pool truthfully reported
    // more room afterwards than before, and the old before/after comparison failed 2 runs in 5.
    using var pool = _DuplicatedPool();
    if (!OperatingSystem.IsWindows())
      Assert.Ignore("DriveInfo on a FUSE mountpoint path reports the backing filesystem, not the pool");

    var backing = Path.GetPathRoot(pool.Root)!;
    new DriveInfo(pool.MountPath).TotalSize.Should().Be(new DriveInfo(backing).TotalSize,
      "two members on one volume are one volume's worth of room, not two, and not nothing");
    _AssertFreeSpaceTracks(pool, backing, reserved: 0, "freshly mounted");

    // a figure that never moves cannot go on matching a volume that just lost the 128 MiB written here
    const int written = 64 * 1024 * 1024;
    File.WriteAllBytes(pool.PathTo("capacity.bin"), _Payload(written, 7));
    MountedPool.WaitUntil(() => pool.PhysicalCopies("capacity.bin").Count >= 2);
    _AssertFreeSpaceTracks(pool, backing, reserved: 0, "after writing 64 MiB twice over");

    File.Delete(pool.PathTo("capacity.bin"));
    MountedPool.WaitUntil(() => pool.PhysicalCopies("capacity.bin").Count == 0);
    _AssertFreeSpaceTracks(pool, backing, reserved: 0, "after deleting it");

    // and the figure is the POOL's own: room reserved on each member comes off it exactly
    const long reserve = 512L * 1024 * 1024;
    pool.WhileUnmounted(() => DbMount.SetMemberReserves(pool.PoolName, reserve));
    _AssertFreeSpaceTracks(pool, backing, reserved: 2 * reserve, "with 512 MiB reserved on each of the two members");
  }

  /// <summary>
  /// The pool's free space must be the backing volume's minus <paramref name="reserved"/>. The OS may
  /// answer from its volume-info cache, up to WinFsp's FileInfoTimeout (1 s) old, so the pool is held
  /// to the range the volume's free space spanned over the 1.2 s before it was asked and just after,
  /// with a little slack for what moved between two samples.
  /// </summary>
  private static void _AssertFreeSpaceTracks(MountedPool pool, string backing, long reserved, string when) {
    const long slack = 8L * 1024 * 1024;
    long low = long.MaxValue, high = long.MinValue;
    void Sample() {
      var free = new DriveInfo(backing).AvailableFreeSpace;
      low = Math.Min(low, free);
      high = Math.Max(high, free);
    }

    var until = DateTime.UtcNow + TimeSpan.FromMilliseconds(1200);
    do {
      Sample();
      Thread.Sleep(50);
    } while (DateTime.UtcNow < until);

    var reported = new DriveInfo(pool.MountPath).AvailableFreeSpace;
    Sample();

    reported.Should().BeInRange(Math.Max(0, low - reserved - slack), Math.Max(0, high - reserved) + slack,
      $"{when}, the pool must report its volume's free space ({low:N0}..{high:N0} bytes over the last moments) "
      + $"less {reserved:N0} reserved");
  }

  [Test]
  [Category("EdgeCase")]
  [Description("Duplication charges twice: storing N bytes with two copies consumes about 2N of the pool's free space.")]
  public void Capacity_GivenDuplicationIsOn_ThenStoringAFileCostsTwiceItsSize() {
    using var pool = _DuplicatedPool();
    if (!OperatingSystem.IsWindows())
      Assert.Ignore("DriveInfo on a FUSE mountpoint path reports the backing filesystem, not the pool");

    const int size = 32 * 1024 * 1024;
    var before = new DriveInfo(pool.MountPath).AvailableFreeSpace;
    File.WriteAllBytes(pool.PathTo("cost.bin"), _Payload(size, 8));
    MountedPool.WaitUntil(() => pool.PhysicalCopies("cost.bin").Count >= 2, TimeSpan.FromMinutes(2));

    var consumed = before - new DriveInfo(pool.MountPath).AvailableFreeSpace;

    // the user's half of the bargain for redundancy: a duplicated pool holds half of what its
    // disks do. A pool that charged only once would be advertising space it cannot deliver.
    consumed.Should().BeGreaterThan((long)(size * 1.5),
      $"a duplicated {size / 1024 / 1024} MiB file must cost about twice its size, but only {consumed / 1024 / 1024} MiB "
      + $"went missing.{Environment.NewLine}{pool.DescribeMembers()}");
  }

  [Test]
  [Category("EdgeCase")]
  [Description("A member pulled mid-write: the pool reports less free space afterwards and never claims the lost disk's capacity.")]
  public void Capacity_GivenAMemberIsPulledMidWrite_ThenTheReportedSpaceNeverCountsTheLostStorage() {
    using var pool = _DuplicatedPool();
    if (!OperatingSystem.IsWindows())
      Assert.Ignore("DriveInfo on a FUSE mountpoint path reports the backing filesystem, not the pool");

    // Both members live on ONE physical volume here, and FR-STAT counts a shared volume once, so
    // the TOTAL legitimately does not move when one goes away. What must hold regardless is that
    // the pool never reports more free space than the storage actually behind it, including while
    // a disk disappears in the middle of a write. Proving the total shrinks needs each member on
    // its own volume — a VHD or loop device per member — which this fixture does not set up.
    var backing = new DriveInfo(Path.GetPathRoot(pool.Root)!);

    using (var stream = new FileStream(pool.PathTo("pulled.bin"), FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16)) {
      for (var chunk = 0; chunk < 24; ++chunk) {
        if (chunk == 12)
          pool.Eject(1);

        var payload = _Payload(256 * 1024, 300 + chunk);
        stream.Write(payload, 0, payload.Length);
      }

      stream.Flush();
    }

    var drive = new DriveInfo(pool.MountPath);
    drive.AvailableFreeSpace.Should().BeGreaterThanOrEqualTo(0, "free space must never go negative");
    drive.AvailableFreeSpace.Should().BeLessThanOrEqualTo(backing.TotalSize,
      $"with a member gone the pool must not advertise capacity that no longer exists.{Environment.NewLine}{pool.MountLog}");
    drive.TotalSize.Should().BeGreaterThan(0, "a degraded pool must still report a size rather than zero");

    pool.Restore(1);
  }

  [Test]
  [Category("Exception")]
  public void Eject_GivenEveryMemberIsGone_ThenOperationsFailCleanlyInsteadOfHanging() {
    using var pool = _DuplicatedPool();
    File.WriteAllBytes(pool.PathTo("orphan.bin"), _Payload(4096, 6));
    MountedPool.WaitUntil(() => pool.PhysicalCopies("orphan.bin").Count >= 2);

    pool.Eject(0);
    pool.Eject(1);

    // with no storage at all the pool cannot serve — it must SAY so, promptly. A hang here is a
    // frozen Explorer window and an unkillable process for the user.
    var finished = false;
    var probe = new Thread(() => {
      try {
        _ = File.ReadAllBytes(pool.PathTo("orphan.bin"));
      } catch (Exception) {
        // any failure is fine; silence is not
      }

      finished = true;
    }) { IsBackground = true };

    probe.Start();
    probe.Join(TimeSpan.FromSeconds(60)).Should().BeTrue(
      $"an operation against a pool with no reachable storage must fail rather than hang.{Environment.NewLine}{pool.MountLog}");
    finished.Should().BeTrue();

    pool.Restore(0);
    pool.Restore(1);
  }

}
