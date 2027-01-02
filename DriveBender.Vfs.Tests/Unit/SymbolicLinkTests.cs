using System.Text;
using DivisonM.Vfs;
using DivisonM.Vfs.Caching;
using DivisonM.Vfs.Engine;
using DivisonM.Vfs.Tests.TestSupport;
using FluentAssertions;
using NUnit.Framework;

namespace DivisonM.Vfs.Tests.Unit;

/// <summary>Symbolic links as files of the format of Minshall and French (PRD § 6.2.1, FR-SYMLINK).</summary>
[TestFixture]
[Category("Unit")]
public class SymbolicLinkTests {

  /// <summary>Put together by hand from the published description; the MD5 values are those of `md5sum`.</summary>
  private static byte[] _File(string length, string md5, string target)
    => Encoding.UTF8.GetBytes($"XSym\n{length}\n{md5}\n{target}\n".PadRight(1067 - (Encoding.UTF8.GetByteCount(target) - target.Length)));

  private static readonly byte[] _TO_A = _File("0001", "0cc175b9c0f1b6a831c399e269772661", "a");

  private FakeVolumeIO _v1 = null!;
  private FakeVolumeIO _v2 = null!;
  private PoolFileSystem _fs = null!;

  [SetUp]
  public void SetUp() {
    this._v1 = new(Guid.NewGuid(), "v1", "PHYS-1", capacity: 1L << 24);
    this._v2 = new(Guid.NewGuid(), "v2", "PHYS-2", capacity: 1L << 24);
    var cache = new CacheInstance("links" + Guid.NewGuid().ToString("N"), new() { Size = "1048576", BlockSize = "512", MetadataEntries = 500, MetadataTtl = "1m" });
    this._fs = new(Guid.NewGuid(), [new(this._v1), new(this._v2)], cache, TestConfig.Resolve("""{ "duplication": 2 }"""));
    this._fs.Mount(new(@"X:\"));
  }

  [TearDown]
  public void TearDown() => this._fs.Dispose();

  private byte[]? _Target(string path) => this._fs.ReadSymbolicLink(path, this._fs.GetAttributes(path).Length);

  [Test]
  [Category("HappyPath")]
  public void Encode_ThenTheFileIsTheOneTheFormatDescribes() {
    SymbolicLinkFile.Encode("a"u8).Should().Equal(_TO_A);
    SymbolicLinkFile.Encode("../größe"u8).Should().Equal(_File("0010", "e0a2f49eca2bac680c1fe77f4a1f3eb9", "../größe"));
  }

  [Test]
  [Category("EdgeCase")]
  public void Encode_GivenTheLongestTarget_ThenItFillsTheFileAndReadsBack() {
    var target = Enumerable.Repeat((byte)'p', 1024).ToArray();

    var file = SymbolicLinkFile.Encode(target);

    file.Should().HaveCount(1067);
    Encoding.ASCII.GetString(file, 0, 43).Should().Be("XSym\n1024\n829d7987a09f871a41413d2b50ce0508\n");
    SymbolicLinkFile.TryDecode(file).Should().Equal(target);
  }

  [Test]
  [Category("EdgeCase")]
  public void Decode_GivenBytesThatAreNoText_ThenTheyAreKept()
    => SymbolicLinkFile.TryDecode(SymbolicLinkFile.Encode([0xFF, 0xFE, (byte)'\n', 0x80])).Should().Equal(0xFF, 0xFE, (byte)'\n', 0x80);

  [Test]
  [Category("ErrorHandling")]
  public void Encode_GivenNoOrTooLongOrBrokenTarget_ThenItIsRefused() {
    foreach (var target in new byte[][] { [], new byte[1025], [1, 0, 2] })
      FluentActions.Invoking(() => SymbolicLinkFile.Encode(target)).Should().Throw<PoolFsException>().Which.Error.Should().Be(PoolFsError.InvalidArgument);
  }

  [Test]
  [Category("EdgeCase")]
  public void Decode_GivenAnythingElseOfThatSize_ThenItIsAFile() {
    SymbolicLinkFile.TryDecode(_TO_A).Should().Equal((byte)'a');
    SymbolicLinkFile.TryDecode(new byte[1067]).Should().BeNull();
    SymbolicLinkFile.TryDecode(_TO_A.AsSpan(0, 1066)).Should().BeNull();
    SymbolicLinkFile.TryDecode([.. _TO_A, (byte)' ']).Should().BeNull();
    foreach (var (at, value) in new (int, char)[] { (0, 'x'), (4, ' '), (5, '-'), (7, '9'), (8, '0'), (9, ' '), (10, '1'), (42, ' '), (43, 'b') }) {
      var broken = (byte[])_TO_A.Clone();
      broken[at] = (byte)value;
      SymbolicLinkFile.TryDecode(broken).Should().BeNull($"byte {at} is wrong");
    }
  }

  [Test]
  [Category("HappyPath")]
  public void Create_ThenEveryCopyIsTheLinkFileAndItReadsBack() {
    this._fs.CreateSymbolicLink("b", "a"u8);

    this._Target("b").Should().Equal((byte)'a');
    this._fs.Unmount();
    foreach (var volume in new[] { this._v1, this._v2 })
      (volume.GetContent("b", false) ?? volume.GetContent("b", true)).Should().Equal(_TO_A, $"{volume.DisplayName} holds a copy");
  }

  [Test]
  [Category("ErrorHandling")]
  public void Create_GivenTheNameIsTaken_ThenItIsRefusedAndTheFileStays() {
    this._v1.Seed("b", false, [1, 2, 3]);

    FluentActions.Invoking(() => this._fs.CreateSymbolicLink("b", "a"u8)).Should().Throw<PoolFsException>().Which.Error.Should().Be(PoolFsError.Exists);

    this._v1.GetContent("b", false).Should().Equal(1, 2, 3);
  }

  [Test]
  [Category("ErrorHandling")]
  public void Create_GivenItCannotBeWritten_ThenNothingIsLeftAtTheName() {
    this._v1.AlwaysFail(VolumeOp.Write);
    this._v2.AlwaysFail(VolumeOp.Write);

    FluentActions.Invoking(() => this._fs.CreateSymbolicLink("b", "a"u8)).Should().Throw<PoolFsException>();

    FluentActions.Invoking(() => this._fs.GetAttributes("b")).Should().Throw<PoolFsException>().Which.Error.Should().Be(PoolFsError.NotFound);
  }

  [Test]
  [Category("ErrorHandling")]
  public void Read_GivenTheFileCannotBeRead_ThenItCountsAsAFileAndCanBeRemoved() {
    this._v1.Seed("b", false, _TO_A);
    this._v1.AlwaysFail(VolumeOp.OpenRead);

    this._Target("b").Should().BeNull();
    this._fs.Unlink("b");

    this._v1.GetContent("b", false).Should().BeNull();
  }

  [Test]
  [Category("HappyPath")]
  public void Rename_ThenTheLinkKeepsItsTarget() {
    this._fs.CreateSymbolicLink("b", "a"u8);
    this._fs.Rename("b", "c", RenameFlags.None);
    this._Target("c").Should().Equal((byte)'a');
  }

}
