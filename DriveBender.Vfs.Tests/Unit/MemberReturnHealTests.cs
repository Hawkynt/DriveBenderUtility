using DivisonM.Vfs;
using DivisonM.Vfs.Caching;
using DivisonM.Vfs.Engine;
using DivisonM.Vfs.Tests.TestSupport;
using FluentAssertions;
using NUnit.Framework;

namespace DivisonM.Vfs.Tests.Unit;

/// <summary>
/// SAFE-OFFLINE / FR-HEAL: a member dropping out mid-operation loses no data and throws no
/// errors while at least one copy survives; when it returns, the pool restores itself to
/// full health — missed deletes/renames replay (no ghost resurrection), stale content
/// re-syncs to the newest write, and owed duplication heals in the background.
/// </summary>
[TestFixture]
[Category("Unit")]
public class MemberReturnHealTests {

  private static readonly Guid _pool = Guid.Parse("cccccccc-5555-6666-7777-888888888888");

  private FakeVolumeIO _volume1 = null!;
  private FakeVolumeIO _volume2 = null!;

  [SetUp]
  public void SetUp() {
    this._volume1 = new(Guid.NewGuid(), "v1", "PHYS-1", capacity: 1L << 20);
    this._volume2 = new(Guid.NewGuid(), "v2", "PHYS-2", capacity: 1L << 20);
  }

  private PoolFileSystem _CreateFs(string configJson = """{ "duplication": 2, "trash": { "enabled": false } }""", bool mount = true) {
    var cache = new CacheInstance("hr" + Guid.NewGuid().ToString("N"), new() { Size = "262144", BlockSize = "16", MetadataEntries = 1000, MetadataTtl = "5m" });
    var fs = new PoolFileSystem(_pool, [new(this._volume1), new(this._volume2)], cache, TestConfig.Resolve(configJson));
    if (mount)
      fs.Mount(new(@"X:\"));
    return fs;
  }

  private static void _CreateWithContent(PoolFileSystem fs, string path, byte[] content) {
    var handle = fs.Create(path, NodeKind.File, CreateFlags.None);
    fs.Write(handle, content, 0, WriteMode.Normal);
    fs.Close(handle);
  }

  private byte[]? _AnyCopy(FakeVolumeIO volume, string path)
    => volume.GetContent(path, false) ?? volume.GetContent(path, true);

  [Test]
  [Category("Exception")]
  public void OwedSync_GivenTheFlushFailsOnOneCopy_ThenTheOwedWritesAreNotDiscarded() {
    // The write buffer is the ONLY record of what a lagging copy still needs. FlushPath drains it
    // first and writes to the copies second, with nothing in between to put the ops back — so one
    // error on one member (a full disk, a bad sector, a member dropping between the resolve and the
    // open) takes the owed writes with it, and nothing re-queues them.
    //
    // Three members at duplication three, because that is where the pool defers on purpose: the ack
    // floor is two reachable copies, so a write is acknowledged once two have it and the third is
    // owed. Every member stays online throughout, so none of the repairs that a member RETURNING
    // triggers can stand in for the thing being asked about here.
    var volume3 = new FakeVolumeIO(Guid.NewGuid(), "v3", "PHYS-3", capacity: 1L << 20);
    var cache = new CacheInstance("od" + Guid.NewGuid().ToString("N"),
      new() { Size = "262144", BlockSize = "16", MetadataEntries = 1000, MetadataTtl = "5m" });
    // pinned to the unstriped path: this tests the RAM owed-copy buffer, which new files only reach with striping off
    var fs = new PoolFileSystem(_pool, [new(this._volume1), new(this._volume2), new(volume3)], cache,
      TestConfig.Resolve(
        """{ "duplication": 3, "placement": { "shadowNeverSamePhysical": false }, "trash": { "enabled": false }, "write": { "striping": false } }"""));
    fs.Mount(new(@"X:\"));

    // the handle stays OPEN: closing it flushes, and the question here is what happens to owed ops
    // that are still owed when a flush of them fails
    var handle = fs.Create("report.doc", NodeKind.File, CreateFlags.None);
    fs.Write(handle, [1, 1, 1], 0, WriteMode.Normal);

    fs.WriteBuffer.IsDirty("report.doc").Should().BeTrue(
      "with three copies and an ack floor of two, the third is owed — or this scenario has nothing "
      + "to lose and proves nothing");

    // the flush of what is owed fails on one member
    foreach (var volume in new[] { this._volume1, this._volume2, volume3 })
      volume.FailNext(VolumeOp.OpenWrite, PoolFsError.IoError);

    var flush = () => fs.FlushPath("report.doc");
    flush.Should().Throw<PoolFsException>("a copy could not be written");

    fs.WriteBuffer.IsDirty("report.doc").Should().BeTrue(
      "a flush that FAILED must not have consumed the only record of what is still owed. Dropping "
      + "it leaves copies disagreeing with nothing left to notice: the pool reports itself fully "
      + "duplicated, and which version a read gets depends on which copy it picks.");

    // and once whatever went wrong has passed, the retry actually lands them
    foreach (var volume in new[] { this._volume1, this._volume2, volume3 })
      volume.ClearFaults();

    fs.FlushPath("report.doc");
    fs.WriteBuffer.IsDirty("report.doc").Should().BeFalse("the retry succeeded, so nothing is owed any more");

    // the content lands under its real name at Close: until then it lives in the staging file, so
    // this is where the bytes the failed flush was carrying can finally be looked at
    fs.Close(handle);

    var holders = new[] { this._volume1, this._volume2, volume3 }
      .Where(v => this._AnyCopy(v, "report.doc") != null)
      .ToArray();

    holders.Length.Should().BeGreaterThanOrEqualTo(2, "the write was acknowledged on at least the ack floor");
    foreach (var volume in holders)
      this._AnyCopy(volume, "report.doc").Should().Equal(new byte[] { 1, 1, 1 },
        "every copy carries the write that the first flush failed to deliver");
  }

  [Test]
  [Category("Exception")]
  public void Quiesce_GivenAFileStaysOpenAndOwesACopy_ThenTheSchedulerStillRunsDry() {
    // A file that is open when the healer reaches it cannot be healed right then, and it is put
    // back on the queue so it is not forgotten. That re-queue must not be reported as PROGRESS:
    // Quiesce pumps until every job runs dry, so a job that keeps saying "I did something" about a
    // file it keeps deferring never lets it stop. Not a wedge — Quiesce has a safety limit and
    // escapes after a hundred thousand rounds — but it burns them all to achieve nothing, and it
    // comes back reporting that work is still pending when the pool is in fact as settled as it can
    // get. The return value is what this asserts, because it distinguishes the two exactly: true
    // means the jobs ran dry, false means the limit did.
    var fs = this._CreateFs();

    // written while the second member is away, so it owes a copy the moment it returns
    this._volume2.IsOnline = false;
    fs.PollMembers();
    _CreateWithContent(fs, "held.bin", [4, 5, 6]);

    // the handle is taken BEFORE the member returns, so the healer meets an open file every time
    var handle = fs.Open("held.bin", AccessMode.ReadWrite, ShareMode.Read | ShareMode.Write);
    try {
      this._volume2.IsOnline = true;
      fs.PollMembers();

      var scheduler = fs.CreateScheduler();
      var settled = Task.Run(() => scheduler.Quiesce());
      settled.Wait(TimeSpan.FromSeconds(30)).Should().BeTrue("Quiesce must return at all");
      settled.Result.Should().BeTrue(
        "the jobs must RUN DRY, not spin on a file they keep deferring until the safety limit stops "
        + "them. Reporting a deferral as progress is what makes the difference, and it costs a "
        + "hundred thousand wasted rounds on every clean unmount that meets an open file.");

      fs.HealPending.Should().BeTrue(
        "the copy is still owed — reporting the pool as settled would lose it silently, which is what "
        + "dropping the file from the queue used to do");
    } finally {
      fs.Close(handle);
    }

    // once the handle is gone the deferred heal completes on its own
    fs.CreateScheduler().Quiesce();
    this._AnyCopy(this._volume2, "held.bin").Should().Equal(new byte[] { 4, 5, 6 },
      "the file the healer kept deferring is duplicated once it is closed");
  }

  [Test]
  [Category("HappyPath")]
  public void Write_GivenMemberOfflineDuringWrite_WhenItReturns_ThenDuplicationHealsWithoutAnyExplicitOp() {
    var fs = this._CreateFs();
    var scheduler = fs.CreateScheduler();
    fs.PollMembers(); // baseline the watcher

    this._volume2.IsOnline = false;
    fs.PollMembers();

    // the write proceeds degraded — no error while one copy is reachable (§10 SAFE-DEGRADE)
    _CreateWithContent(fs, "vacation.jpg", [1, 2, 3, 4, 5]);
    this._volume1.GetContent("vacation.jpg", false).Should().Equal(new byte[] { 1, 2, 3, 4, 5 }, "the surviving member carries every acknowledged byte");
    this._AnyCopy(this._volume2, "vacation.jpg").Should().BeNull("the offline member took nothing");

    this._volume2.IsOnline = true;
    scheduler.Quiesce(); // member-watch sees the return, heal re-establishes duplication

    this._AnyCopy(this._volume2, "vacation.jpg").Should().Equal(new byte[] { 1, 2, 3, 4, 5 },
      "the pool heals back to duplication level 2 on its own when the member returns (FR-HEAL)");
    fs.HealPending.Should().BeFalse("the heal converged completely");
  }

  [Test]
  [Category("HappyPath")]
  public void Unlink_GivenMemberOfflineDuringDelete_WhenItReturns_ThenNoGhostResurrects() {
    var fs = this._CreateFs();
    _CreateWithContent(fs, "old.log", [9, 9]);
    fs.PollMembers();

    this._volume2.IsOnline = false;
    fs.PollMembers();
    fs.Unlink("old.log");

    this._volume2.IsOnline = true;
    fs.PollMembers(); // return → the missed delete replays from the tombstone log (SAFE-OFFLINE)

    this._AnyCopy(this._volume2, "old.log").Should().BeNull("the returned member's stale copies were removed");
    fs.ReadDirectory("").Should().NotContain(e => e.Name == "old.log", "a deleted file never resurrects into the pool");
  }

  [Test]
  [Category("HappyPath")]
  public void Rename_GivenMemberOfflineDuringRename_WhenItReturns_ThenRenameReplays() {
    var fs = this._CreateFs();
    _CreateWithContent(fs, "draft.txt", [1, 2]);
    fs.PollMembers();

    this._volume2.IsOnline = false;
    fs.PollMembers();
    fs.Rename("draft.txt", "final.txt", RenameFlags.None);

    this._volume2.IsOnline = true;
    fs.PollMembers();

    this._AnyCopy(this._volume2, "draft.txt").Should().BeNull("the old name is gone on the returned member too");
    this._AnyCopy(this._volume2, "final.txt").Should().Equal(new byte[] { 1, 2 }, "the returned member followed the rename it missed");
    var names = fs.ReadDirectory("").Select(e => e.Name).ToArray();
    names.Should().Contain("final.txt");
    names.Should().NotContain("draft.txt", "the union namespace shows exactly one name after the replay");
  }

  [Test]
  [Category("HappyPath")]
  public void Write_GivenStaleCopyOnReturnedMember_WhenItReturns_ThenNewestContentWinsEverywhere() {
    var fs = this._CreateFs();
    _CreateWithContent(fs, "report.doc", [1, 1, 1]);
    fs.PollMembers();

    this._volume2.IsOnline = false;
    fs.PollMembers();

    Thread.Sleep(30); // the overwrite must carry a measurably newer timestamp
    var handle = fs.Open("report.doc", AccessMode.ReadWrite, ShareMode.None);
    fs.Write(handle, [7, 7, 7], 0, WriteMode.Normal);
    fs.Close(handle);

    this._volume2.IsOnline = true;
    fs.PollMembers(); // return → quick scan re-syncs the stale copy from the newest write

    this._AnyCopy(this._volume2, "report.doc").Should().Equal(new byte[] { 7, 7, 7 },
      "the copy that missed writes while offline re-synchronizes to the newest content (SAFE-OFFLINE)");

    var buffer = new byte[3];
    var readHandle = fs.Open("report.doc", AccessMode.Read, ShareMode.Read);
    fs.Read(readHandle, buffer, 0);
    fs.Close(readHandle);
    buffer.Should().Equal(new byte[] { 7, 7, 7 }, "reads only ever see the acknowledged newest bytes");
  }

  [Test]
  [Category("EdgeCase")]
  public void Overwrite_GivenTheMemberReturnsWhileTheFileIsBeingWritten_ThenItsStaleCopyConverges() {
    // The overwrite begins while the member is away, so its replacement goes to the survivor alone,
    // and it is still open when the member returns with the version before it.
    var fs = this._CreateFs();
    var scheduler = fs.CreateScheduler();
    _CreateWithContent(fs, "churn.bin", [1, 1, 1]);
    fs.PollMembers();

    this._volume2.IsOnline = false;
    fs.PollMembers();

    var handle = fs.Open("churn.bin", AccessMode.ReadWrite, ShareMode.None);
    fs.SetLength(handle, 0);
    fs.Write(handle, [7, 7, 7], 0, WriteMode.Normal);

    this._volume2.IsOnline = true;
    fs.PollMembers(); // the resync finds the file busy
    Thread.Sleep(30); // the publish must carry a measurably newer timestamp
    fs.Close(handle);
    scheduler.Quiesce();

    this._AnyCopy(this._volume1, "churn.bin").Should().Equal(new byte[] { 7, 7, 7 }, "that is what was written");
    this._AnyCopy(this._volume2, "churn.bin").Should().Equal(new byte[] { 7, 7, 7 },
      "a file busy at the moment its member returned is still owed the resync, not forgotten by it");
  }

  [Test]
  [Category("EdgeCase")]
  public void Write_GivenAnOpenFileAcrossTheMembersReturn_ThenNoAcknowledgedBlockIsLost() {
    // Block A is written while the member is away, block B after it is back. The returned copy never
    // had A, so taking B must not make it look like the newest version of the file.
    var fs = this._CreateFs();
    var scheduler = fs.CreateScheduler();
    _CreateWithContent(fs, "db.bin", [1, 1, 1, 1]);
    fs.PollMembers();

    this._volume2.IsOnline = false;
    fs.PollMembers();

    var handle = fs.Open("db.bin", AccessMode.ReadWrite, ShareMode.None);
    fs.Write(handle, [7, 7], 0, WriteMode.Normal);

    this._volume2.IsOnline = true;
    fs.PollMembers();
    fs.Write(handle, [8, 8], 2, WriteMode.Normal);
    var seen = new byte[4];
    fs.Read(handle, seen, 0);
    seen.Should().Equal(new byte[] { 7, 7, 8, 8 }, "a read must see both acknowledged writes");
    fs.Close(handle);
    scheduler.Quiesce();

    this._AnyCopy(this._volume1, "db.bin").Should().Equal(new byte[] { 7, 7, 8, 8 }, "both writes were acknowledged");
    this._AnyCopy(this._volume2, "db.bin").Should().Equal(new byte[] { 7, 7, 8, 8 }, "the returned copy catches up with both");
  }

  [Test]
  [Category("EdgeCase")]
  public void Write_GivenAMemberWasGoneBetweenTwoPolls_ThenItsCopyStillConverges() {
    // the poll runs on the pump, and the pump can be busy for longer than a cable is loose
    var fs = this._CreateFs();
    _CreateWithContent(fs, "blip.bin", [1, 1]);
    fs.PollMembers();

    this._volume2.IsOnline = false;
    var handle = fs.Open("blip.bin", AccessMode.ReadWrite, ShareMode.None);
    fs.Write(handle, [7, 7], 0, WriteMode.Normal);
    fs.Close(handle);
    this._volume2.IsOnline = true;

    fs.CreateScheduler().Quiesce();
    this._AnyCopy(this._volume2, "blip.bin").Should().Equal(new byte[] { 7, 7 }, "the write it missed is known even though nobody saw it leave");
  }

  [Test]
  [Category("EdgeCase")]
  public void Overwrite_GivenTheStaleCopyLooksNewer_ThenTheAcknowledgedContentWins() {
    var fs = this._CreateFs();
    _CreateWithContent(fs, "skew.bin", [1, 1]);
    fs.PollMembers();

    this._volume2.IsOnline = false;
    fs.PollMembers();
    var handle = fs.Open("skew.bin", AccessMode.ReadWrite, ShareMode.None);
    fs.Write(handle, [7, 7], 0, WriteMode.Normal);
    fs.Close(handle);

    // the returned disk's clock ran ahead
    foreach (var shadow in new[] { false, true })
      if (this._volume2.GetContent("skew.bin", shadow) != null)
        this._volume2.SetTimestamps("skew.bin", shadow, null, DateTime.UtcNow.AddDays(1));

    this._volume2.IsOnline = true;
    fs.CreateScheduler().Quiesce();

    foreach (var volume in new[] { this._volume1, this._volume2 })
      this._AnyCopy(volume, "skew.bin").Should().Equal(new byte[] { 7, 7 }, "the engine saw which copy missed the write; no timestamp outranks that");
    this._volume2.FilePaths.Should().Contain(p => p.Contains("conflicts/") && p.Contains("skew.bin.stale"), "the version it replaces is preserved, never destroyed");
  }

  [TestCase(true)]
  [TestCase(false)]
  [Category("EdgeCase")]
  public void Namespace_GivenAStaleCopyNotYetReplaced_ThenItNeverComesBackUnderItsName(bool rename) {
    var fs = this._CreateFs();
    _CreateWithContent(fs, "ghost.bin", [1, 1]);
    fs.PollMembers();
    this._volume2.IsOnline = false;
    fs.PollMembers();
    var handle = fs.Open("ghost.bin", AccessMode.ReadWrite, ShareMode.None);
    fs.Write(handle, [7, 7], 0, WriteMode.Normal);
    this._volume2.IsOnline = true;
    fs.PollMembers(); // the file is open, so its stale copy has to wait
    fs.Close(handle);

    if (rename)
      fs.Rename("ghost.bin", "moved.bin", RenameFlags.None);
    else
      fs.Unlink("ghost.bin");
    fs.CreateScheduler().Quiesce();

    foreach (var volume in new[] { this._volume1, this._volume2 }) {
      this._AnyCopy(volume, "ghost.bin").Should().BeNull("the name is gone, on the stale copy too");
      if (rename)
        this._AnyCopy(volume, "moved.bin").Should().Equal([7, 7], "the current version moved, and was duplicated from there");
    }
  }

  [TestCase(true, false, false)]
  [TestCase(false, false, false)]
  [TestCase(false, true, false)]
  [TestCase(false, false, true)]
  [Category("Exception")]
  public void Namespace_GivenAStaleCopyThatCannotBeSetAside_ThenItNeverComesBackUnderItsName(bool rename, bool bin, bool stillOpen) {
    var fs = this._CreateFs($$"""{ "duplication": 2, "trash": { "enabled": {{(bin ? "true" : "false")}} } }""");
    _CreateWithContent(fs, "ghost.bin", [1, 1]);
    fs.PollMembers();
    this._volume2.IsOnline = false;
    fs.PollMembers();
    var handle = fs.Open("ghost.bin", AccessMode.ReadWrite, ShareMode.None);
    fs.Write(handle, [7, 7], 0, WriteMode.Normal);
    this._volume2.IsOnline = true;
    this._volume2.BeforeOperation = (op, path) => {
      if (op == VolumeOp.EnsureFolder && path.Contains("/conflicts"))
        throw new PoolFsException(PoolFsError.AccessDenied, "conflicts/ is refused");
    };
    fs.PollMembers();
    if (!stillOpen)
      fs.Close(handle);

    if (rename)
      fs.Rename("ghost.bin", "moved.bin", RenameFlags.None);
    else
      fs.Unlink("ghost.bin");

    foreach (var volume in new[] { this._volume1, this._volume2 })
      this._AnyCopy(volume, "ghost.bin").Should().BeNull("the name is gone, on the stale copy too");

    if (stillOpen)
      fs.Close(handle);
    if (!rename)
      return;

    var reader = fs.Open("moved.bin", AccessMode.Read, ShareMode.Read);
    var seen = new byte[2];
    fs.Read(reader, seen, 0);
    fs.Close(reader);
    seen.Should().Equal(new byte[] { 7, 7 }, "the stale copy moved along, and is still known to be stale");

    this._volume2.BeforeOperation = null;
    fs.RunScrub();
    fs.CreateScheduler().Quiesce();
    foreach (var volume in new[] { this._volume1, this._volume2 })
      this._AnyCopy(volume, "moved.bin").Should().Equal(new byte[] { 7, 7 }, "it is replaced once its disk lets it");
  }

  [TestCase(false)]
  [TestCase(true)]
  [Category("Exception")]
  public void Return_GivenReplacingTheStaleCopyBreaksOffHalfWay_ThenThePartialCopyNeverWins(bool cannotBeRemoved) {
    // a store without an atomic rename is written under the real name, so a copy that breaks off stays there
    this._volume2 = new(Guid.NewGuid(), "v2", "PHYS-2", capacity: 1L << 20) {
      Caps = BackendCaps.RandomRead | BackendCaps.RandomWrite | BackendCaps.DurableFlush | BackendCaps.List | BackendCaps.Delete | BackendCaps.Timestamps
    };
    var fs = this._CreateFs();
    this._volume1.Seed("torn.bin", false, [1, 1, 1, 1]);
    this._volume2.Seed("torn.bin", true, [1, 1, 1, 1]);
    fs.PollMembers();
    this._volume2.IsOnline = false;
    fs.PollMembers();
    var handle = fs.Open("torn.bin", AccessMode.ReadWrite, ShareMode.None);
    fs.Write(handle, [7, 7, 7, 7], 0, WriteMode.Normal);
    fs.Close(handle);
    Thread.Sleep(30); // the partial copy must look measurably newer

    var broken = 0;
    this._volume2.BeforeOperation = (op, path) => {
      if (op == VolumeOp.OpenWrite && path == "torn.bin" && broken++ == 0)
        this._volume2.InjectPartialWrite(1);
      else if (op == VolumeOp.Delete && path == "torn.bin" && cannotBeRemoved && broken > 0)
        throw new PoolFsException(PoolFsError.AccessDenied, "the partial copy is held");
    };
    this._volume2.IsOnline = true;
    fs.PollMembers();

    broken.Should().BePositive("the replacement was tried");
    this._AnyCopy(this._volume1, "torn.bin").Should().Equal(new byte[] { 7, 7, 7, 7 }, "a copy that broke off is no version of the file");
    var reader = fs.Open("torn.bin", AccessMode.Read, ShareMode.Read);
    var seen = new byte[4];
    fs.Read(reader, seen, 0).Should().Be(4);
    fs.Close(reader);
    seen.Should().Equal(new byte[] { 7, 7, 7, 7 }, "and it is not read");

    this._volume2.BeforeOperation = null;
    fs.RunScrub();
    fs.CreateScheduler().Quiesce();
    foreach (var volume in new[] { this._volume1, this._volume2 })
      this._AnyCopy(volume, "torn.bin").Should().Equal(new byte[] { 7, 7, 7, 7 }, "the returned disk catches up once it can be written");
  }

  [Test]
  [Category("EdgeCase")]
  public void Rename_GivenItReplacesANewerFileWhileAMemberIsAway_ThenTheReplacedFileDoesNotReturn() {
    var fs = this._CreateFs();
    _CreateWithContent(fs, "draft.bin", [7, 7]);
    Thread.Sleep(30);
    _CreateWithContent(fs, "final.bin", [1, 1]); // replaced below, though its content is the newer one
    fs.PollMembers();

    this._volume2.IsOnline = false;
    fs.PollMembers();
    fs.Rename("draft.bin", "final.bin", RenameFlags.ReplaceExisting);
    this._volume2.IsOnline = true;
    fs.CreateScheduler().Quiesce();

    foreach (var volume in new[] { this._volume1, this._volume2 }) {
      this._AnyCopy(volume, "final.bin").Should().Equal(new byte[] { 7, 7 }, "the rename replaced it everywhere");
      this._AnyCopy(volume, "draft.bin").Should().BeNull("and the old name is gone");
    }
  }

  [Test]
  [Category("EdgeCase")]
  public void Heal_GivenTheOnlyReachableCopyBlinkedAndAnotherDiskIsGoneForGood_ThenTheFileIsStillDuplicated() {
    var volume3 = new FakeVolumeIO(Guid.NewGuid(), "v3", "PHYS-3", capacity: 1L << 20) { IsOnline = false };
    var cache = new CacheInstance("bl" + Guid.NewGuid().ToString("N"), new() { Size = "262144", BlockSize = "16", MetadataEntries = 1000, MetadataTtl = "5m" });
    var fs = new PoolFileSystem(_pool, [new(this._volume1), new(this._volume2), new(volume3)], cache,
      TestConfig.Resolve("""{ "duplication": 2, "trash": { "enabled": false } }"""));
    fs.Mount(new(@"X:\"));
    fs.PollMembers();
    _CreateWithContent(fs, "last.bin", [1, 1]);

    this._volume2.IsOnline = false; // for good
    this._volume1.IsOnline = false;
    fs.PollMembers();
    this._volume1.IsOnline = true; // back, and written to before the pool has dealt with its return
    var handle = fs.Open("last.bin", AccessMode.ReadWrite, ShareMode.None);
    fs.Write(handle, [7, 7], 0, WriteMode.Normal);
    fs.Close(handle);

    volume3.IsOnline = true;
    fs.CreateScheduler().Quiesce();

    this._AnyCopy(this._volume1, "last.bin").Should().Equal(new byte[] { 7, 7 }, "it took the write");
    this._AnyCopy(volume3, "last.bin").Should().Equal(new byte[] { 7, 7 }, "a disk that never returns must not keep the file at one copy");
  }

  [Test]
  [Category("EdgeCase")]
  public void Heal_GivenShadowOnlySurvivor_WhenMounted_ThenPrimaryPromotedAndDuplicationRestored() {
    // only a shadow copy survives (the primary's member died and was replaced empty)
    this._volume1.Seed("survivor.dat", true, [7, 7]);
    var fs = this._CreateFs();
    var scheduler = fs.CreateScheduler();

    scheduler.Quiesce(); // the mount-time heal request drains

    this._volume1.GetContent("survivor.dat", false).Should().Equal(new byte[] { 7, 7 }, "the surviving shadow was promoted to a primary");
    this._volume1.GetContent("survivor.dat", true).Should().BeNull("the promoted shadow does not linger as a duplicate on the same member");
    this._volume2.GetContent("survivor.dat", true).Should().Equal(new byte[] { 7, 7 }, "duplication level 2 was re-established on the other member");
  }

  [Test]
  [Category("EdgeCase")]
  public void Churn_GivenFlappingMemberUnderLoad_WhenSettled_ThenNoLossNoErrorsNoGhostsAndFullHealth() {
    var volume3 = new FakeVolumeIO(Guid.NewGuid(), "v3", "PHYS-3", capacity: 1L << 20);
    var cache = new CacheInstance("ch" + Guid.NewGuid().ToString("N"), new() { Size = "262144", BlockSize = "16", MetadataEntries = 1000, MetadataTtl = "5m" });
    var fs = new PoolFileSystem(_pool, [new(this._volume1), new(this._volume2), new(volume3)], cache,
      TestConfig.Resolve("""{ "duplication": 2, "trash": { "enabled": false } }"""));
    fs.Mount(new(@"X:\"));
    var scheduler = fs.CreateScheduler();
    var volumes = new[] { this._volume1, this._volume2, volume3 };

    var random = new Random(20260710); // seeded — reproducible
    var oracle = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
    var deleted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    FakeVolumeIO? offline = null;
    var fileCounter = 0;

    // overwriting a file whose copy sits on the offline member would legitimately create a
    // stale copy (covered by its own test); the churn keeps every op loss-free by contract
    bool FullyReachable(string path) => offline == null || this._AnyCopy(offline, path) == null;

    for (var op = 0; op < 200; ++op)
      switch (random.Next(10)) {
        case 0: // flap: exactly one member is ever away, like a real cable/USB dropout
          if (offline == null) {
            offline = volumes[random.Next(volumes.Length)];
            offline.IsOnline = false;
          } else {
            offline.IsOnline = true;
            offline = null;
          }

          fs.PollMembers();
          break;

        case 1 or 2: {
          var name = $"f{fileCounter++}.bin";
          var content = new byte[random.Next(1, 64)];
          random.NextBytes(content);
          _CreateWithContent(fs, name, content);
          oracle[name] = content;
          break;
        }

        case 3 or 4: {
          var candidates = oracle.Keys.Where(FullyReachable).ToArray();
          if (candidates.Length == 0)
            break;

          var name = candidates[random.Next(candidates.Length)];
          var content = new byte[random.Next(1, 64)];
          random.NextBytes(content);
          var handle = fs.Open(name, AccessMode.ReadWrite, ShareMode.None);
          fs.Write(handle, content, 0, WriteMode.Normal);
          fs.SetLength(handle, content.Length);
          fs.Close(handle);
          oracle[name] = content;
          break;
        }

        case 5: {
          if (oracle.Count == 0)
            break;

          var name = oracle.Keys.ElementAt(random.Next(oracle.Count));
          fs.Unlink(name);
          oracle.Remove(name);
          deleted.Add(name);
          break;
        }

        default:
          scheduler.Pump();
          break;
      }

    if (offline != null)
      offline.IsOnline = true;
    fs.PollMembers();
    scheduler.Quiesce(); // heal + owed sync settle completely

    foreach (var (name, expected) in oracle) {
      var buffer = new byte[expected.Length];
      var handle = fs.Open(name, AccessMode.Read, ShareMode.Read);
      var total = 0;
      while (total < expected.Length) {
        var got = fs.Read(handle, buffer.AsSpan(total), total);
        if (got == 0)
          break;

        total += got;
      }

      fs.Close(handle);
      total.Should().Be(expected.Length, $"file '{name}' must be fully readable after the churn");
      buffer.Should().Equal(expected, $"file '{name}' carries exactly the acknowledged bytes (SAFE-NOLOSS)");

      var holders = volumes.Where(v => this._AnyCopy(v, name) != null).ToArray();
      holders.Length.Should().BeGreaterThanOrEqualTo(2, $"'{name}' is back at duplication level 2 after settling (FR-HEAL)");
      foreach (var holder in holders)
        this._AnyCopy(holder, name).Should().Equal(expected, $"every copy of '{name}' is identical");
    }

    foreach (var name in deleted)
    foreach (var volume in volumes)
      this._AnyCopy(volume, name).Should().BeNull($"deleted '{name}' never resurrects (SAFE-OFFLINE)");

    fs.HealPending.Should().BeFalse("nothing is left to heal once the pool settled");
  }

  [Test]
  [Category("Exception")]
  public void Read_GivenAllCopiesUnreachable_WhenRead_ThenFailsCleanlyWithoutCorruption() {
    var fs = this._CreateFs("""{ "duplication": 1, "trash": { "enabled": false } }""");
    _CreateWithContent(fs, "single.bin", [5]);
    fs.PollMembers();

    var holder = new[] { this._volume1, this._volume2 }.Single(v => this._AnyCopy(v, "single.bin") != null);
    var handle = fs.Open("single.bin", AccessMode.Read, ShareMode.Read);
    holder.IsOnline = false;
    fs.PollMembers();

    var act = () => fs.Read(handle, new byte[1], 0);
    act.Should().Throw<PoolFsException>("with NO copy left the read must fail — but only then");
    fs.Close(handle);

    holder.IsOnline = true;
    fs.PollMembers();
    var again = fs.Open("single.bin", AccessMode.Read, ShareMode.Read);
    var buffer = new byte[1];
    fs.Read(again, buffer, 0).Should().Be(1);
    buffer.Should().Equal(new byte[] { 5 }, "the data is intact once its member is back");
    fs.Close(again);
  }

}

/// <summary>
/// Detection vs. correction on the integrity layer: health checks must never mutate the
/// pool, and copies that silently diverged (each matching its own checksum DB) are found
/// and re-synchronized from the newest write.
/// </summary>
[TestFixture]
[Category("Unit")]
public class StaleCopyIntegrityTests {

  private FakeVolumeIO _v1 = null!;
  private FakeVolumeIO _v2 = null!;

  [SetUp]
  public void SetUp() {
    this._v1 = new(Guid.NewGuid(), "v1", "PHYS-1", capacity: 1L << 20);
    this._v2 = new(Guid.NewGuid(), "v2", "PHYS-2", capacity: 1L << 20);
  }

  private IntegrityService _SeedDivergentButDbMatchingCopies() {
    // both copies match their OWN checksum DB — but not each other (a member missed writes)
    this._v1.Seed("f.bin", false, [9, 9]);
    this._v2.Seed("f.bin", true, [1, 1]);
    this._v1.SetTimestamps("f.bin", false, null, new DateTime(2026, 1, 2, 0, 0, 0, DateTimeKind.Utc)); // newer
    this._v2.SetTimestamps("f.bin", true, null, new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc));

    var integrity = new IntegrityService([this._v1, this._v2]);
    integrity.RecordWholeFile(this._v1, "f.bin", false, [9, 9]);
    integrity.RecordWholeFile(this._v2, "f.bin", true, [1, 1]);
    integrity.SaveAll();
    return integrity;
  }

  [Test]
  [Category("HappyPath")]
  public void DetectAll_GivenStaleDivergentCopies_WhenDetected_ThenReportedButNothingMutated() {
    var integrity = this._SeedDivergentButDbMatchingCopies();

    var issues = integrity.DetectAll();

    issues.Should().ContainSingle(i => i.Kind == IntegrityIssueKind.StaleCopyDetected && i.Path == "f.bin");
    this._v2.GetContent("f.bin", true).Should().Equal(new byte[] { 1, 1 }, "detection NEVER mutates the pool");
    this._v2.FilePaths.Should().NotContain(p => p.Contains("conflicts"), "nothing was quarantined by a detect-only pass");
  }

  [Test]
  [Category("HappyPath")]
  public void ScrubAll_GivenStaleDivergentCopies_WhenScrubbed_ThenNewestWinsEverywhere() {
    var integrity = this._SeedDivergentButDbMatchingCopies();

    var issues = integrity.ScrubAll();

    issues.Should().ContainSingle(i => i.Kind == IntegrityIssueKind.StaleCopyRepaired && i.Path == "f.bin");
    this._v2.GetContent("f.bin", true).Should().Equal(new byte[] { 9, 9 }, "the stale copy re-synchronized from the newest write");
  }

  [Test]
  [Category("EdgeCase")]
  public void ScrubAll_GivenDivergenceWithIdenticalTimestamps_WhenScrubbed_ThenConflictPreservedNeverGuessed() {
    var stamp = new DateTime(2026, 1, 3, 0, 0, 0, DateTimeKind.Utc);
    this._v1.Seed("f.bin", false, [9, 9]);
    this._v2.Seed("f.bin", true, [1, 1]);
    this._v1.SetTimestamps("f.bin", false, null, stamp);
    this._v2.SetTimestamps("f.bin", true, null, stamp);

    var integrity = new IntegrityService([this._v1, this._v2]);
    integrity.RecordWholeFile(this._v1, "f.bin", false, [9, 9]);
    integrity.RecordWholeFile(this._v2, "f.bin", true, [1, 1]);

    var issues = integrity.ScrubAll();

    issues.Should().ContainSingle(i => i.Kind == IntegrityIssueKind.Conflict && i.Path == "f.bin");
    this._v1.GetContent("f.bin", false).Should().Equal(new byte[] { 9, 9 }, "no copy is overwritten when the winner is ambiguous");
    this._v2.GetContent("f.bin", true).Should().Equal(new byte[] { 1, 1 });
  }

}
