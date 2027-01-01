using DivisonM.Vfs.Caching;
using DivisonM.Vfs.Engine;
using DivisonM.Vfs.Overview;
using DivisonM.Vfs.Tests.TestSupport;
using FluentAssertions;
using NUnit.Framework;

namespace DivisonM.Vfs.Tests.Unit.Overview;

/// <summary>
/// FR-UI-PROTECT and FR-UI-LOSS against the engine itself: the count is taken from a running pool, and
/// what is foretold for a disk is compared with what the engine does once that disk is gone.
/// </summary>
[TestFixture]
[Category("Unit")]
public class CopyCounterTests {

  private const string _TWO_COPIES = """{ "duplication": 2, "trash": { "enabled": false } }""";
  private static readonly DateTime _utc = new(2026, 12, 31, 12, 0, 0, DateTimeKind.Utc);
  private FakeVolumeIO[] _disks = null!;

  [SetUp]
  public void SetUp() => this._disks = [.. Enumerable.Range(1, 3).Select(i => new FakeVolumeIO(Guid.NewGuid(), $"v{i}", $"PHYS-{i}", capacity: 1L << 20))];

  private static PoolFileSystem _Mount(string config, params FakeVolumeIO[] disks) {
    var cache = new CacheInstance("cc" + Guid.NewGuid().ToString("N"), new() { Size = "262144", BlockSize = "1024", MetadataEntries = 1000, MetadataTtl = "5m" });
    var fs = new PoolFileSystem(Guid.NewGuid(), [.. disks.Select(d => new EngineMember(d))], cache, TestConfig.Resolve(config));
    fs.Mount(new(@"X:\"));
    return fs;
  }

  private static CopyCounter _Counter(PoolFileSystem fs, params FakeVolumeIO[] members)
    => new(fs, [.. members.Select(m => new CountedMember(m.MemberId, m.PhysicalVolumeId, false))]);

  private CopyCount _Count(PoolFileSystem fs, CopyCount? before = null) => _Counter(fs, this._disks).Count(before, _utc)!;

  private static void _Write(PoolFileSystem fs, string path, int length) {
    if (PoolPaths.GetParent(path) is { Length: > 0 } parent)
      try { fs.MakeDir(parent); } catch (PoolFsException) { /* there already */ }

    var handle = fs.Create(path, NodeKind.File, CreateFlags.None);
    fs.Write(handle, new byte[length], 0, WriteMode.Normal);
    fs.Close(handle);
  }

  private static void _Settle(PoolFileSystem fs) => fs.CreateScheduler().Quiesce(TimeSpan.FromSeconds(20)).Should().BeTrue();

  private LossAnswer _Loss(CopyCount count, FakeVolumeIO disk, double? rate = 1000)
    => DiskLoss.Of(disk.PhysicalVolumeId, count, new HashSet<Guid>(), [.. this._disks.Select(d => new MemberCapacity(d.MemberId, true, rate, rate))],
      this._disks.ToDictionary(d => d.PhysicalVolumeId, d => d.BytesFree));

  private static bool _Reads(PoolFileSystem fs, string path) {
    try {
      var handle = fs.Open(path, AccessMode.Read, ShareMode.Read | ShareMode.Write);
      var read = fs.Read(handle, new byte[1], 0);
      fs.Close(handle);
      return read == 1;
    } catch (PoolFsException) {
      return false;
    }
  }

  [Test]
  [Category("HappyPath")]
  public void Count_GivenAFolderAsksForOneCopy_ThenItsFilesAreProtectedToo() {
    var fs = _Mount("""{ "duplication": 2, "trash": { "enabled": false }, "folders": { "once/**": { "duplication": 1 }, "once": { "duplication": 1 } } }""", this._disks);
    _Write(fs, "twice.bin", 100);
    _Write(fs, "once/a.bin", 10);
    _Settle(fs);

    var count = this._Count(fs);

    count.Protection().Should().Be(new Protection(new(2, 110), default, default, default));
    count.Classes.Select(c => (c.Level, c.Members.Count)).Should().BeEquivalentTo([(2, 2), (1, 1)]);
    count.OnOneDisk.Select(f => f.Path).Should().Equal("once/a.bin");
  }

  [Test]
  [Category("HappyPath")]
  public void Count_GivenACopyWasDeletedOnItsDisk_ThenTheFileIsNamed() {
    var fs = _Mount(_TWO_COPIES, this._disks);
    _Write(fs, "docs/a.bin", 100);
    _Write(fs, "docs/b.bin", 50);
    var holder = this._disks.First(d => d.GetContent("docs/a.bin", true) != null);
    holder.Delete("docs/a.bin", true);

    var count = this._Count(fs);

    count.Protection().TooFew.Should().Be(new FileSum(1, 100));
    count.Short.Select(f => f.Path).Should().Equal("docs/a.bin");
    count.Utc.Should().Be(_utc);
  }

  [Test]
  [Category("EdgeCase")]
  public void Count_GivenAFileIsBeingWritten_ThenItIsCountedAsSuch() {
    var fs = _Mount(_TWO_COPIES, this._disks);
    var handle = fs.Create("growing.bin", NodeKind.File, CreateFlags.None);
    fs.Write(handle, new byte[64], 0, WriteMode.Normal);

    this._Count(fs).Protection().Should().Be(new Protection(default, default, default, new(1, 64)));

    fs.Close(handle);
    _Settle(fs);
    this._Count(fs).Protection().Should().Be(new Protection(new(1, 64), default, default, default));
  }

  [Test]
  [Category("EdgeCase")]
  public void Count_GivenCopiesOnOneDisk_ThenTheyAreOneUnlessThePoolAllowsIt() {
    FakeVolumeIO[] together = [new(Guid.NewGuid(), "a", "SAME", 1L << 20), new(Guid.NewGuid(), "b", "SAME", 1L << 20)];
    foreach (var disk in together)
      disk.Seed("x.bin", disk == together[1], new byte[10]);

    var strict = _Counter(_Mount(_TWO_COPIES, together), together).Count(null, _utc)!;
    var allowed = _Counter(_Mount("""{ "duplication": 2, "placement": { "shadowNeverSamePhysical": false }, "trash": { "enabled": false } }""", together), together).Count(null, _utc)!;

    strict.Protection().TooFew.Files.Should().Be(1);
    allowed.Protection().Protected.Files.Should().Be(1);
    DiskLoss.Of("SAME", allowed, new HashSet<Guid>(), [], new Dictionary<string, long>()).Lost.Files.Should().Be(1, "both members go with the disk");
  }

  [Test]
  [Category("Exception")]
  public void Count_GivenACopyMissedAWrite_ThenItIsNone() {
    var fs = _Mount(_TWO_COPIES, this._disks[0], this._disks[1]);
    _Write(fs, "a.bin", 100);
    _Settle(fs);
    this._disks[1].IsOnline = false;
    fs.PollMembers();
    var handle = fs.Open("a.bin", AccessMode.ReadWrite, ShareMode.Read | ShareMode.Write);
    fs.Write(handle, new byte[10], 0, WriteMode.Normal);
    fs.Flush(handle);
    this._disks[1].IsOnline = true; // back, but nothing has dealt with its copy yet

    var count = _Counter(fs, this._disks[0], this._disks[1]).Count(null, _utc)!;

    count.Classes.Sum(c => c.Files).Should().BeLessThanOrEqualTo(1);
    count.Classes.Should().NotContain(c => c.Members.Contains(this._disks[1].MemberId));
  }

  [Test]
  [Category("Exception")]
  public void Count_GivenAMemberStopsAnsweringMidway_ThenThereIsNoResult() {
    var fs = _Mount(_TWO_COPIES, this._disks);
    _Write(fs, "a/b.bin", 100);
    var listed = 0;
    this._disks[2].Delay = op => {
      if (op == VolumeOp.List && ++listed == 2)
        this._disks[2].IsOnline = false;
    };

    _Counter(fs, this._disks).Count(null, _utc).Should().BeNull();
  }

  [Test]
  [Category("Exception")]
  public void Loss_GivenOneFileHasASingleCopy_ThenExactlyThatOneIsLostAndTheRestIsRepairedAsForetold() {
    var fs = _Mount("""{ "duplication": 2, "trash": { "enabled": false }, "folders": { "once": { "duplication": 1 } } }""", this._disks);
    var paths = Enumerable.Range(0, 40).Select(i => $"twice/{i}.bin").Append("once/a.bin").ToArray();
    var random = new Random(7);
    foreach (var path in paths)
      _Write(fs, path, random.Next(100, 4000));

    _Settle(fs);
    var count = this._Count(fs);
    var disk = this._disks.Single(d => d.FileExists("once/a.bin", false));
    var foretold = this._Loss(count, disk);

    var left = this._disks.Where(d => d != disk).ToArray();
    var written = left.Sum(d => d.BytesUsed);
    disk.IsOnline = false;
    fs.PollMembers();
    var unreadable = paths.Where(p => !_Reads(fs, p)).ToArray();
    fs.CopiesHealed.Should().Be(0, "the loss alone starts no repair");
    fs.Placement.InvalidateAll();
    fs.RequestHeal();
    _Settle(fs);

    unreadable.Should().Equal("once/a.bin");
    foretold.LostNames.Select(f => f.Path).Should().Equal(unreadable);
    foretold.Lost.Files.Should().Be(1);
    foretold.LeftOnOneDisk.Files.Should().Be(foretold.ToCopy.Files).And.Be(paths.Count(p => p != "once/a.bin" && (disk.GetContent(p, false) ?? disk.GetContent(p, true)) != null));
    foretold.ToCopy.Files.Should().Be(fs.CopiesHealed);
    foretold.WithoutRoom.Should().Be(0);
    foretold.SecondsAtLeast.Should().BeApproximately(foretold.ToCopy.Bytes / 1000.0 + foretold.ToCopy.Files / 16, 0.001);

    var after = this._Count(fs, count);
    after.Protection().Should().Be(new Protection(count.Protection().Protected with { Files = 40, Bytes = count.Protection().Protected.Bytes - foretold.Lost.Bytes }, default, foretold.Lost, default));
    after.Short.Select(f => f.Path).Should().Equal(["once/a.bin"], "it can no longer be listed, but the count before knew it");
    left.Sum(d => d.FilePaths.Where(p => p.EndsWith(".bin")).Count()).Should().Be(80);
    (left.Sum(d => d.BytesUsed) - written).Should().BeGreaterThanOrEqualTo(foretold.ToCopy.Bytes);
  }

  [Test]
  [Category("Exception")]
  public void Loss_GivenNoRoomForAllCopies_ThenTheEngineLeavesFilesShortAsForetold() {
    this._disks[2].Capacity = 30_000;
    this._disks[1].Capacity = 100_000;
    var fs = _Mount(_TWO_COPIES, this._disks);
    for (var i = 0; i < 40; ++i)
      _Write(fs, $"{i}.bin", 2000);

    _Settle(fs);
    var count = this._Count(fs);
    count.Protection().Protected.Files.Should().Be(40);
    var foretold = this._Loss(count, this._disks[1]);

    this._disks[1].IsOnline = false;
    fs.PollMembers();
    fs.RequestHeal();
    fs.CreateScheduler().Quiesce(TimeSpan.FromSeconds(20));
    var stillShort = this._Count(fs, count).Protection().TooFew;

    foretold.WithoutRoom.Should().BeGreaterThan(0);
    foretold.SecondsAtLeast.Should().BeNull();
    ((double)foretold.WithoutRoom).Should().BeApproximately(stillShort.Bytes, 4000, "the healer keeps its journal on the disks too, so a file or two may differ");
  }

  [Test]
  [Category("EdgeCase")]
  public void Loss_GivenTwoDisksAndTwoCopies_ThenNothingIsLostAndThereIsNoOtherDisk() {
    this._disks = this._disks[..2];
    var fs = _Mount(_TWO_COPIES, this._disks);
    _Write(fs, "a.bin", 500);
    _Settle(fs);

    var foretold = this._Loss(this._Count(fs), this._disks[0]);

    foretold.Lost.Files.Should().Be(0);
    foretold.LeftOnOneDisk.Should().Be(new FileSum(1, 500));
    (foretold.NoOtherDisk, foretold.WithoutRoom).Should().Be((true, 500));
  }

  [Test]
  [Category("EdgeCase")]
  public void Loss_GivenADiskWithoutAMeasuredSpeed_ThenNoTimeIsGiven() {
    var fs = _Mount(_TWO_COPIES, this._disks);
    _Write(fs, "a.bin", 500);
    _Settle(fs);
    var count = this._Count(fs);

    this._Loss(count, this._disks.First(d => d.FileExists("a.bin", false)), rate: null).SecondsAtLeast.Should().BeNull();
  }

  [Test]
  [Category("EdgeCase")]
  public void Tally_GivenAFileOutOfReachIsWrittenAnew_ThenItIsNoLongerMissing() {
    CountedMember here = new(Guid.NewGuid(), "A", true), gone = new(Guid.NewGuid(), "B", true);
    var before = new CopyTally([here, gone], false);
    before.Add("x.bin", 5, [gone.Id], 1);
    before.Add("y.bin", 7, [gone.Id], 1);
    var first = before.Finish(_utc, 1);

    var tally = new CopyTally([here, gone with { Online = false }], false, first);
    tally.Add("x.bin", 6, [here.Id], 1);
    var second = tally.Finish(_utc, 1);

    second.Protection().Should().Be(new Protection(new(1, 6), default, new(1, 7), default));
    new CopyTally([here], false, second).Finish(_utc, 1).Protection().Unreachable.Files.Should().Be(0, "a member taken out of the pool takes its files along");
  }

  [Test]
  [Category("HappyPath")]
  public void Store_GivenACount_ThenItComesBackAsItWas() {
    var fs = _Mount(_TWO_COPIES, this._disks);
    _Write(fs, "a.bin", 500);
    this._disks.First(d => d.FileExists("a.bin", true)).Delete("a.bin", true);
    var count = this._Count(fs);
    var host = new FakeHostEnvironment();
    var pool = Guid.NewGuid();

    CopyCountStore.TryLoad(host, pool).Should().BeNull();
    CopyCountStore.Save(host, pool, count);
    CopyCountStore.TryLoad(host, pool).Should().BeEquivalentTo(count);
    host.WriteAllTextAtomic(CopyCountStore.PathOf(host.ConfigRoot, pool), "{ torn");
    CopyCountStore.TryLoad(host, pool).Should().BeNull("a damaged file is no answer");
  }
}
