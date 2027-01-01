using DivisonM.Vfs.Caching;
using DivisonM.Vfs.Changes;
using DivisonM.Vfs.Engine;
using DivisonM.Vfs.Tests.TestSupport;
using FluentAssertions;
using NUnit.Framework;

namespace DivisonM.Vfs.Tests.Unit.Alarms;

/// <summary>Which files the pool knows to be damaged beyond repair: until they are gone, written anew or repaired (FR-UI-ALARMS).</summary>
[TestFixture]
[Category("Unit")]
public class DamagedFilesTests {

  private FakeVolumeIO[] _volumes = null!;
  private PoolFileSystem _fs = null!;
  private readonly List<(ChangeKind Kind, string? What, int Count)> _noticed = [];

  [SetUp]
  public void SetUp() {
    this._volumes = [new(Guid.NewGuid(), "v1", "PHYS-1", 1L << 26), new(Guid.NewGuid(), "v2", "PHYS-2", 1L << 26)];
    this._fs = this._Mounted();
    this._noticed.Clear();
  }

  [TearDown]
  public void TearDown() => this._fs.Dispose();

  private PoolFileSystem _Mounted() {
    var cache = new CacheInstance("df" + Guid.NewGuid().ToString("N"), new() { Size = "4194304", BlockSize = "65536", MetadataEntries = 500, MetadataTtl = "1m" });
    var fs = new PoolFileSystem(Guid.NewGuid(), [.. this._volumes.Select(v => new EngineMember(v))], cache,
      ConfigResolver.ResolveEffective(null, """{ "duplication": 2, "readAhead": { "enabled": false }, "write": { "closeIsDurable": true }, "integrity": { "parity": 0 } }"""));
    fs.Noticed += (kind, what, count) => this._noticed.Add((kind, what, count));
    fs.Mount(new(@"X:\"));
    return fs;
  }

  private void _Write(string path, int seed = 1) {
    var content = new byte[100_000];
    new Random(seed).NextBytes(content);
    var handle = this._fs.Create(path, NodeKind.File, CreateFlags.Truncate);
    this._fs.Write(handle, content, 0, WriteMode.Normal);
    this._fs.Close(handle);
  }

  /// <summary>Damages every copy silently, each elsewhere, and lets a scrub find it.</summary>
  private void _Damage(string path) {
    this._Write(path);
    this._fs.RunScrub();
    for (var i = 0; i < 2; ++i)
      foreach (var shadow in new[] { false, true })
        if (this._volumes[i].GetContent(path, shadow) != null)
          this._volumes[i].CorruptSilently(path, shadow, bytes => bytes[5000 + 100 * i] ^= 0x10);
    this._fs.RunScrub();
  }

  [Test]
  [Category("HappyPath")]
  public void Damaged_GivenAScrubFindsAFileNoCopyOfWhichIsIntact_ThenItIsKnownAndNotifiedOnce() {
    this._Damage("a.bin");
    this._fs.RunScrub();
    this._fs.RecheckDamaged();

    this._fs.Damaged.Paths.Should().Equal("a.bin");
    this._noticed.Should().Equal((ChangeKind.RepairFailed, "a.bin", 1));
  }

  [Test]
  [Category("HappyPath")]
  public void Damaged_GivenTheFileIsDeleted_ThenItIsNoLonger() {
    this._Damage("a.bin");
    this._fs.Unlink("a.bin");
    this._fs.RecheckDamaged();

    this._fs.Damaged.Paths.Should().BeEmpty();
  }

  [Test]
  [Category("HappyPath")]
  public void Damaged_GivenTheFileIsWrittenAnew_ThenItIsNoLonger() {
    this._Damage("a.bin");
    this._Write("a.bin", seed: 2);
    this._fs.RecheckDamaged();

    this._fs.Damaged.Paths.Should().BeEmpty();
  }

  [Test]
  [Category("EdgeCase")]
  public void Damaged_GivenTheFileOrItsFolderIsRenamed_ThenItIsStillDamaged() {
    this._fs.MakeDir("x");
    this._Damage("x/a.bin");
    this._fs.Rename("x/a.bin", "x/b.bin", RenameFlags.None);
    this._fs.Rename("x", "y", RenameFlags.None);
    this._fs.RecheckDamaged();

    this._fs.Damaged.Paths.Should().Equal("y/b.bin");
  }

  [Test]
  [Category("EdgeCase")]
  public void Damaged_GivenAnotherFileTakesItsName_ThenThatOneIsFine() {
    this._Damage("a.bin");
    this._Write("b.bin", seed: 2);
    this._fs.Rename("b.bin", "a.bin", RenameFlags.ReplaceExisting);
    this._fs.RecheckDamaged();

    this._fs.Damaged.Paths.Should().BeEmpty();
  }

  [Test]
  [Category("EdgeCase")]
  public void Damaged_GivenAnotherMount_ThenItIsRememberedWithoutANewNotice() {
    this._Damage("a.bin");
    var known = this._fs.Damaged.Snapshot();
    this._fs.Dispose();
    this._noticed.Clear();
    this._fs = this._Mounted();

    this._fs.RememberDamaged(known);
    this._fs.RecheckDamaged();

    this._fs.Damaged.Paths.Should().Equal("a.bin");
    this._noticed.Should().BeEmpty();
  }
}
