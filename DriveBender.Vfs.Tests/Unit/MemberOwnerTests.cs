using System.Diagnostics;
using FluentAssertions;
using NUnit.Framework;

namespace DivisonM.Vfs.Tests.Unit;

/// <summary>
/// Whose files a member gets (FR-MOUNT-OWNER). Only root may give files away, so a run as a normal user gives them to a
/// group it is in besides its own, and is skipped where there is none.
/// </summary>
[TestFixture]
[Category("Unit")]
public class MemberOwnerTests {

  private string _root = null!;
  private (uint Uid, uint Gid) _owner;
  private LocalVolumeIO _volume = null!;

  [SetUp]
  public void SetUp() {
    if (!OperatingSystem.IsLinux())
      Assert.Ignore("owners are a matter of Linux");

    var uid = uint.Parse(_Run("id", "-u"));
    var own = uint.Parse(_Run("id", "-g"));
    if (uid == 0)
      this._owner = (1234, 2345);
    else if (_Run("id", "-G").Split(' ').Select(uint.Parse).Where(g => g != own && g != 65534).Cast<uint?>().FirstOrDefault() is { } group)
      this._owner = (uid, group);
    else
      Assert.Ignore("needs root, or a user in two groups");

    this._root = Path.Combine(Path.GetTempPath(), "dbowner-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(Path.Combine(this._root, "member"));
    this._volume = new(Guid.NewGuid(), "m", Path.Combine(this._root, "member"), "PHYS", this._owner);
  }

  [TearDown]
  public void TearDown() {
    if (this._root != null)
      Directory.Delete(this._root, true);
  }

  private static string _Run(string file, params string[] arguments) {
    using var process = Process.Start(new ProcessStartInfo(file, arguments) { RedirectStandardOutput = true })!;
    var text = process.StandardOutput.ReadToEnd().Trim();
    process.WaitForExit();
    return text;
  }

  private string _OwnerOf(string path) => _Run("stat", "-c", "%u:%g", Path.Combine(this._root, path));
  private string _Wanted => $"{this._owner.Uid}:{this._owner.Gid}";

  [Test]
  [Category("HappyPath")]
  public void Write_GivenANewFileInNewFolders_ThenAllOfThemAreTheOwners() {
    using (var stream = this._volume.OpenWrite("a/b/file.txt", false, true))
      stream.Write("text"u8);

    this._OwnerOf("member/a").Should().Be(this._Wanted);
    this._OwnerOf("member/a/b").Should().Be(this._Wanted);
    this._OwnerOf("member/a/b/file.txt").Should().Be(this._Wanted);
  }

  [Test]
  [Category("HappyPath")]
  public void Write_GivenAFileOfSomebodyElse_ThenItIsTheOwnersAfterwards() {
    File.WriteAllText(Path.Combine(this._root, "member", "old.txt"), "old");
    this._OwnerOf("member/old.txt").Should().NotBe(this._Wanted);

    using (var stream = this._volume.OpenWrite("old.txt", false, false))
      stream.Write("new"u8);

    this._OwnerOf("member/old.txt").Should().Be(this._Wanted);
  }

  [Test]
  [Category("HappyPath")]
  public void EnsureFolder_ThenItIsTheOwnersAndTheMemberItselfIsLeftAlone() {
    var before = this._OwnerOf("member");

    this._volume.EnsureFolder("x/y", false);

    this._OwnerOf("member/x/y").Should().Be(this._Wanted);
    this._OwnerOf("member").Should().Be(before);
  }

  [Test]
  [Category("Exception")]
  public void Write_GivenALinkOutOfTheMember_ThenTheFileThereKeepsItsOwner() {
    Directory.CreateDirectory(Path.Combine(this._root, "outside"));
    File.WriteAllText(Path.Combine(this._root, "outside", "secret"), "secret");
    var before = this._OwnerOf("outside/secret");
    Directory.CreateSymbolicLink(Path.Combine(this._root, "member", "link"), Path.Combine(this._root, "outside"));

    using (this._volume.OpenWrite("link/secret", false, false)) { }
    this._volume.EnsureFolder("link/new", false);

    this._OwnerOf("outside/secret").Should().Be(before);
    this._OwnerOf("outside/new").Should().Be(before);
  }

  [Test]
  [Category("EdgeCase")]
  public void Write_GivenAMemberBehindALink_ThenItsFilesAreTheOwners() {
    Directory.CreateSymbolicLink(Path.Combine(this._root, "alias"), Path.Combine(this._root, "member"));
    var volume = new LocalVolumeIO(Guid.NewGuid(), "m", Path.Combine(this._root, "alias"), "PHYS", this._owner);

    using (volume.OpenWrite("file.txt", false, true)) { }

    this._OwnerOf("member/file.txt").Should().Be(this._Wanted);
  }

  [Test]
  [Category("EdgeCase")]
  public void Clone_GivenStorageThatShares_ThenTheCloneIsTheOwners() {
    File.WriteAllText(Path.Combine(this._root, "member", "source"), "text");
    if (!this._volume.TryClone("source", false, "clone", false))
      Assert.Ignore("this filesystem shares no blocks");

    this._OwnerOf("member/clone").Should().Be(this._Wanted);
  }

}
