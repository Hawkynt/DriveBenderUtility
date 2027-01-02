using DivisonM.Vfs;
using DivisonM.Vfs.Caching;
using DivisonM.Vfs.Engine;
using DivisonM.Vfs.Tests.TestSupport;
using FluentAssertions;
using NUnit.Framework;

namespace DivisonM.Vfs.Tests.Unit;

/// <summary>Room taken before it is written (PRD § 6.2.1, FR-RESERVE-ROOM): on every copy, or refused and nothing changed.</summary>
[TestFixture]
[Category("Unit")]
public class ReserveRoomTests {

  private const int _CAPACITY = 1 << 20;
  private const int _ROOM = 300_000;

  private FakeVolumeIO _v1 = null!;
  private FakeVolumeIO _v2 = null!;
  private PoolFileSystem _fs = null!;

  [SetUp]
  public void SetUp() {
    this._v1 = new(Guid.NewGuid(), "v1", "PHYS-1", _CAPACITY);
    this._v2 = new(Guid.NewGuid(), "v2", "PHYS-2", _CAPACITY);
    var cache = new CacheInstance("room" + Guid.NewGuid().ToString("N"), new() { Size = "1048576", BlockSize = "512", MetadataEntries = 500, MetadataTtl = "1m" });
    this._fs = new(Guid.NewGuid(), [new(this._v1), new(this._v2)], cache, TestConfig.Resolve("""{ "duplication": 2 }"""));
    this._fs.Mount(new(@"X:\"));
  }

  [TearDown]
  public void TearDown() => this._fs.Dispose();

  private FakeVolumeIO[] _Volumes => [this._v1, this._v2];

  /// <summary>A handle on a file of three bytes: one under way to its first publish, or one that is there already.</summary>
  private NodeHandle _File(bool published) {
    var handle = this._fs.Create("f", NodeKind.File, CreateFlags.Exclusive);
    this._fs.Write(handle, [1, 2, 3], 0, WriteMode.Normal);
    if (!published)
      return handle;

    this._fs.Flush(handle);
    this._fs.Close(handle);
    return this._fs.Open("f", AccessMode.ReadWrite, ShareMode.Read | ShareMode.Write);
  }

  private byte[] _Read(NodeHandle handle) {
    var content = new byte[this._fs.GetAttributes("f").Length];
    this._fs.Read(handle, content, 0).Should().Be(content.Length);
    return content;
  }

  private PoolFsError _Refusal(NodeHandle handle, long offset = 0, long length = _ROOM)
    => FluentActions.Invoking(() => this._fs.ReserveRoom(handle, offset, length)).Should().Throw<PoolFsException>().Which.Error;

  [Test]
  [Category("HappyPath")]
  public void Reserve_ThenEveryDiskHasTheRoomAndTheFileGrowsWithZeros([Values] bool published) {
    var handle = this._File(published);

    this._fs.ReserveRoom(handle, 0, _ROOM);

    foreach (var volume in this._Volumes)
      (_CAPACITY - volume.BytesFree).Should().BeGreaterThanOrEqualTo(_ROOM, $"{volume.DisplayName} has taken it");
    this._Read(handle).Should().Equal([1, 2, 3, .. new byte[_ROOM - 3]]);
    this._fs.Close(handle);
    this._fs.Unmount();
    foreach (var volume in this._Volumes)
      (volume.GetContent("f", false) ?? volume.GetContent("f", true)).Should().Equal([1, 2, 3, .. new byte[_ROOM - 3]]);
  }

  [Test]
  [Category("ErrorHandling")]
  public void Reserve_GivenOneDiskHasNoRoom_ThenItIsRefusedAndNothingChanged([Values] bool published, [Values(0, 1)] int full) {
    var handle = this._File(published);
    this._Volumes[full].Seed("other", false, new byte[_CAPACITY - 1000]);
    var free = this._Volumes.Select(v => v.BytesFree).ToArray();
    var times = this._Volumes.Select(v => v.Stat("f", false)?.LastWriteTimeUtc).ToArray();

    this._Refusal(handle).Should().Be(PoolFsError.NoSpace);

    this._Volumes.Select(v => v.BytesFree).Should().Equal(free, "the disk with room has it back");
    this._Volumes.Select(v => v.Stat("f", false)?.LastWriteTimeUtc).Should().Equal(times);
    this._Read(handle).Should().Equal(1, 2, 3);
  }

  [Test]
  [Category("ErrorHandling")]
  public void Reserve_GivenADiskThatCannot_ThenItIsNotSupportedAndTheFileCanStillBeWritten([Values] bool published) {
    this._v2.CanReserveRoom = false;
    var handle = this._File(published);

    this._Refusal(handle).Should().Be(PoolFsError.NotSupported);

    this._Read(handle).Should().Equal(1, 2, 3);
    this._fs.Write(handle, [4], 3, WriteMode.Normal);
    this._fs.Close(handle);
    this._fs.Unmount();
    foreach (var volume in this._Volumes)
      (volume.GetContent("f", false) ?? volume.GetContent("f", true)).Should().Equal([1, 2, 3, 4], "a refusal is no lost write");
  }

  [Test]
  [Category("EdgeCase")]
  public void Reserve_GivenItIsDoneInSteps_ThenRoomTheFileHasIsNotAskedForAgain([Values] bool published) {
    var handle = this._File(published);
    this._fs.ReserveRoom(handle, 0, 600_000);

    this._fs.ReserveRoom(handle, 0, 600_000);
    this._fs.ReserveRoom(handle, 600_000, 300_000);

    this._fs.GetAttributes("f").Length.Should().Be(900_000);
    foreach (var volume in this._Volumes)
      (_CAPACITY - volume.BytesFree).Should().BeInRange(900_000, 900_000 + 1000, "the pool keeps a few records of its own beside it");
  }

  [Test]
  [Category("ErrorHandling")]
  public void Reserve_GivenALaterStepIsRefused_ThenTheRoomOfTheFirstStays([Values] bool published) {
    var handle = this._File(published);
    this._fs.ReserveRoom(handle, 0, 600_000);

    this._Refusal(handle, 600_000, _CAPACITY).Should().Be(PoolFsError.NoSpace);

    this._fs.GetAttributes("f").Length.Should().Be(600_000);
    foreach (var volume in this._Volumes)
      (_CAPACITY - volume.BytesFree).Should().BeInRange(600_000, 600_000 + 1000, "the pool keeps a few records of its own beside it");
  }

  [Test]
  [Category("EdgeCase")]
  public void Reserve_GivenARangeInsideTheFile_ThenItIsNotCutNorStamped([Values] bool published) {
    var handle = this._File(published);
    var times = this._Volumes.Select(v => v.Stat("f", false)?.LastWriteTimeUtc).ToArray();

    this._fs.ReserveRoom(handle, 0, 2);

    this._Read(handle).Should().Equal(1, 2, 3);
    this._Volumes.Select(v => v.Stat("f", false)?.LastWriteTimeUtc).Should().Equal(times);
  }

  [Test]
  [Category("ErrorHandling")]
  public void Reserve_GivenItWouldReachIntoAMembersReserve_ThenItIsRefused([Values] bool published) {
    var handle = this._File(published);
    this._fs.UpdateMemberReserves(new Dictionary<Guid, long> { [this._v2.MemberId] = _CAPACITY - _ROOM / 2 });

    this._Refusal(handle).Should().Be(PoolFsError.NoSpace);

    this._Read(handle).Should().Equal(1, 2, 3);
  }

  [Test]
  [Category("ErrorHandling")]
  public void Reserve_GivenNoRangeOrAHandleForReading_ThenItIsRefused() {
    var handle = this._File(published: true);
    this._Refusal(handle, length: 0).Should().Be(PoolFsError.InvalidArgument);
    this._Refusal(handle, offset: -1).Should().Be(PoolFsError.InvalidArgument);
    this._Refusal(handle, offset: long.MaxValue, length: 1).Should().Be(PoolFsError.InvalidArgument);

    var reading = this._fs.Open("f", AccessMode.Read, ShareMode.Read | ShareMode.Write);
    this._Refusal(reading).Should().Be(PoolFsError.AccessDenied);
  }

  [Test]
  [Category("EdgeCase")]
  public void Reserve_GivenTheFileSharesItsDataWithAnother_ThenOnlyItGrows() {
    const BackendCaps linking = BackendCaps.RandomRead | BackendCaps.RandomWrite | BackendCaps.AtomicRename | BackendCaps.DurableFlush
                                | BackendCaps.List | BackendCaps.Delete | BackendCaps.Timestamps | BackendCaps.HardLinks;
    var volume = new FakeVolumeIO(Guid.NewGuid(), "v", "PHYS-3", _CAPACITY) { Caps = linking };
    volume.Seed("f", false, [1, 2, 3]);
    volume.TryHardLink("f", false, "twin", false).Should().BeTrue();
    var cache = new CacheInstance("room" + Guid.NewGuid().ToString("N"), new() { Size = "1048576", BlockSize = "512", MetadataEntries = 500, MetadataTtl = "1m" });
    using var fs = new PoolFileSystem(Guid.NewGuid(), [new(volume)], cache, TestConfig.Resolve("""{ "duplication": 1 }"""));
    fs.Mount(new(@"X:\"));

    fs.ReserveRoom(fs.Open("f", AccessMode.ReadWrite, ShareMode.Read), 0, 10);

    volume.GetContent("f", false).Should().HaveCount(10);
    volume.GetContent("twin", false).Should().Equal(1, 2, 3);
  }

  [Test]
  [Category("HappyPath")]
  public void LocalMember_GivenALinuxDisk_ThenTheRoomIsTakenAndGivenBackWithACut() {
    if (!OperatingSystem.IsLinux())
      Assert.Ignore("Only on Linux: a member on Windows does not reserve room this way");

    var root = Path.Combine(Path.GetTempPath(), "dbroom-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(root);
    var volume = new LocalVolumeIO(Guid.NewGuid(), "local", root, "PHYS-LOCAL");
    try {
      using (var stream = volume.OpenWrite("f", false, true))
        stream.Write([1, 2, 3]);
      if (!volume.TryReserveRoom("f", false, 0, 8 << 20))
        Assert.Ignore("The temp folder's filesystem reserves no room");

      volume.AllocatedBytes("f", false).Should().BeGreaterThanOrEqualTo(8 << 20);
      volume.Stat("f", false)!.Value.Length.Should().Be(3);
      volume.Truncate("f", false, 3);
      volume.AllocatedBytes("f", false).Should().BeLessThan(1 << 20, "cutting to its own length gives the room back");
      FluentActions.Invoking(() => volume.TryReserveRoom("f", false, 0, 1L << 46)).Should().Throw<PoolFsException>().Which.Error.Should().Be(PoolFsError.NoSpace);
    } finally {
      volume.ReleaseIdleResources();
      Directory.Delete(root, true);
    }
  }

}
