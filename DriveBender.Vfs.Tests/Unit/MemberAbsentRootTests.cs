using DivisonM.Vfs;
using DivisonM.Vfs.Engine;
using DivisonM.Vfs.Tests.TestSupport;
using FluentAssertions;
using NUnit.Framework;

namespace DivisonM.Vfs.Tests.Unit;

/// <summary>
/// SAFE-OFFLINE: a disk that is away is not replaced by a folder at the path it used to be at. Real
/// folders, because the fault lives between the path and the disk behind it.
/// </summary>
[TestFixture]
[Category("Unit")]
public class MemberAbsentRootTests {

  private string _base = null!;
  private string[] _roots = null!;
  private LocalVolumeIO[] _volumes = null!;

  private string _Unplugged => Path.Combine(this._base, "unplugged");

  [SetUp]
  public void SetUp() {
    this._base = Directory.CreateTempSubdirectory("dbabsent").FullName;
    this._roots = [Path.Combine(this._base, "m0"), Path.Combine(this._base, "m1")];
    foreach (var root in this._roots) {
      Directory.CreateDirectory(Path.Combine(root, PoolPaths.UtilityFolderName));
      File.WriteAllText(ManifestStore.MarkerPathFor(root), "{}");
    }

    this._volumes = [.. this._roots.Select((root, i) => new LocalVolumeIO(Guid.NewGuid(), $"m{i}", root, $"PHYS-A{i}"))];
  }

  [TearDown]
  public void TearDown() => Directory.Delete(this._base, true);

  private void _Unplug() {
    this._volumes[1].ReleaseIdleResources();
    Directory.Move(this._roots[1], this._Unplugged);
  }

  /// <summary>The disk is back at its path, over whatever was put there meanwhile.</summary>
  private void _PlugIn() {
    if (Directory.Exists(this._roots[1]))
      Directory.Delete(this._roots[1], true);

    Directory.Move(this._Unplugged, this._roots[1]);
  }

  private static void _OutlastTheProbeCache() => Thread.Sleep(1200);

  /// <summary>Files read or written stay open for 3 s, and Windows moves no folder with an open file in it.</summary>
  private static void _OutlastTheOpenHandles() => Thread.Sleep(3200);

  private static void _Overwrite(PoolFileSystem fs, string path, byte[] content) {
    var handle = fs.Open(path, AccessMode.ReadWrite, ShareMode.None);
    fs.SetLength(handle, 0);
    fs.Write(handle, content, 0, WriteMode.Normal);
    fs.Close(handle);
  }

  private byte[][] _Copies(string path) => [..
    from volume in this._volumes
    from shadow in new[] { false, true }
    where volume.FileExists(path, shadow)
    select _ReadAll(volume, path, shadow)
  ];

  private static byte[] _ReadAll(LocalVolumeIO volume, string path, bool shadow) {
    using var stream = volume.OpenRead(path, shadow);
    using var all = new MemoryStream();
    stream.CopyTo(all);
    return all.ToArray();
  }

  [Test]
  [Category("Exception")]
  public void Return_GivenTheEngineWasBusyAsTheDiskWent_ThenTheReturnedCopyStillGetsWhatItMissed() {
    using var fs = new PoolFileSystem(Guid.NewGuid(), [.. this._volumes.Select(v => new EngineMember(v))],
      new("ab" + Guid.NewGuid().ToString("N"), new() { Size = "262144", MetadataEntries = 1000, MetadataTtl = "5m" }),
      TestConfig.Resolve("""{ "duplication": 2, "trash": { "enabled": false } }"""));
    fs.Mount(new(@"A:\"));
    var scheduler = fs.CreateScheduler();
    foreach (var name in new[] { "old.bin", "other.bin" }) {
      var handle = fs.Create(name, NodeKind.File, CreateFlags.None);
      fs.Write(handle, [1, 1, 1, 1], 0, WriteMode.Normal);
      fs.Close(handle);
    }

    scheduler.Quiesce().Should().BeTrue();
    this._Copies("old.bin").Should().HaveCount(2, "the file exists twice to begin with");

    // the disk goes while the last answer to "is it there?" is still believed, and a file is created
    _OutlastTheOpenHandles();
    this._volumes[1].IsOnline.Should().BeTrue();
    this._Unplug();
    var created = fs.Create("new.bin", NodeKind.File, CreateFlags.None);
    fs.Write(created, [3, 3, 3, 3], 0, WriteMode.Normal);
    fs.Close(created);

    _OutlastTheProbeCache();
    fs.PollMembers();
    _Overwrite(fs, "old.bin", [2, 2, 2, 2]);
    scheduler.Quiesce();

    this._PlugIn();
    _OutlastTheProbeCache();
    fs.PollMembers();
    scheduler.Quiesce();

    this._Copies("old.bin").Should().HaveCount(2).And.AllSatisfy(copy => copy.Should().Equal(2, 2, 2, 2),
      "the disk slept through the overwrite, so its copy has to be replaced when it is back");
    this._Copies("new.bin").Should().HaveCount(2).And.AllSatisfy(copy => copy.Should().Equal(3, 3, 3, 3),
      "the file created as the disk went is healed onto it");
  }

  [Test]
  [Category("Exception")]
  public void Write_GivenTheRootIsGone_ThenNothingIsCreatedInItsPlace() {
    var volume = this._volumes[1];
    volume.IsOnline.Should().BeTrue();
    this._Unplug();

    Action[] creating = [
      () => volume.EnsureFolder("folder", false),
      () => volume.EnsureFolder("", true),
      () => volume.OpenWrite("folder/file.bin", false, true).Dispose(),
      () => volume.OpenWrite($"{PoolPaths.UtilityFolderName}/journal", false, true).Dispose(),
      () => volume.TryHardLink("a.bin", false, "folder/b.bin", false),
      () => volume.TryClone("a.bin", false, "folder/b.bin", false),
    ];
    foreach (var create in creating) {
      try {
        create();
      } catch (PoolFsException) {
        // refused, as it should be
      }

      Directory.Exists(this._roots[1]).Should().BeFalse("a folder where the disk was would pass for the disk");
    }

    creating[0].Should().Throw<PoolFsException>().Which.Error.Should().Be(PoolFsError.Offline);
    creating[2].Should().Throw<PoolFsException>().Which.Error.Should().Be(PoolFsError.Offline);
  }

  [Test]
  [Category("EdgeCase")]
  public void IsOnline_GivenOnlyAnEmptyFolderIsLeftAtThePath_ThenTheMemberIsAwayUntilItsMarkerIsBack() {
    // what an unmounted disk leaves on Linux: its mount point
    var volume = this._volumes[1];
    volume.IsOnline.Should().BeTrue();
    this._Unplug();
    Directory.CreateDirectory(this._roots[1]);

    _OutlastTheProbeCache();
    volume.IsOnline.Should().BeFalse("the folder is there, the disk is not");

    this._PlugIn();
    _OutlastTheProbeCache();
    volume.IsOnline.Should().BeTrue("the disk is back");
  }

}
