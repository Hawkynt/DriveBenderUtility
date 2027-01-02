using System.Diagnostics;
using System.Runtime.InteropServices;
using DivisonM.EndToEnd.Tests.TestSupport;
using FluentAssertions;
using NUnit.Framework;

namespace DivisonM.EndToEnd.Tests;

/// <summary>
/// What programs on Linux expect of a file system beside files and folders (PRD § 6.2.1): symbolic
/// links, an honest answer about hard links, and room that is really reserved.
/// </summary>
[TestFixture]
[Category("EndToEnd")]
[Category("Driver")]
[NonParallelizable]
public class LinuxFileSystemEndToEndTests {

  private const int _LINK_FILE_BYTES = 1067;

  [DllImport("libc", SetLastError = true)]
  private static extern int link(string oldPath, string newPath);

  [SetUp]
  public void SetUp() {
    if (!OperatingSystem.IsLinux())
      Assert.Ignore("Only on Linux: these are calls of the Linux kernel; Windows shows a link as a small file");
  }

  private static (int ExitCode, string Output, string Error) _Run(string folder, string file, params string[] arguments) {
    var start = new ProcessStartInfo(file, arguments) { WorkingDirectory = folder, RedirectStandardOutput = true, RedirectStandardError = true };
    start.Environment["LC_ALL"] = "C";
    using var process = Process.Start(start)!;
    var error = process.StandardError.ReadToEndAsync();
    var output = process.StandardOutput.ReadToEnd();
    process.WaitForExit();
    return (process.ExitCode, output.TrimEnd('\n'), error.Result);
  }

  private static string _Succeed(MountedPool pool, string file, params string[] arguments) {
    var (exitCode, output, error) = _Run(pool.MountPath, file, arguments);
    exitCode.Should().Be(0, $"`{file} {string.Join(' ', arguments)}` said: {error}{Environment.NewLine}{pool.MountLog}");
    return output;
  }

  [Test]
  [Category("HappyPath")]
  [Description("Only on Linux: `ln -s` in a duplicated folder gives a link that reads back, works, and is whole on both disks, also after a remount.")]
  public void SymbolicLink_GivenADuplicatedPool_ThenItReadsBackAfterARemountAndIsOnEveryCopy() {
    using var pool = MountedPool.Create(members: 2, poolDefaults: MountedPool.DuplicatedOnOneDisk);
    File.WriteAllText(pool.PathTo("a"), "content of a");
    _Succeed(pool, "ln", "-s", "a", "b");

    _Succeed(pool, "readlink", "b").Should().Be("a");
    _Succeed(pool, "cat", "b").Should().Be("content of a");
    _Succeed(pool, "stat", "-c", "%F %s", "b").Should().Be("symbolic link 1");

    pool.Remount();

    _Succeed(pool, "readlink", "b").Should().Be("a");
    _Succeed(pool, "find", ".", "-type", "l").Should().Be("./b", "a listing tells a link from a file");
    var copies = pool.WaitForPhysicalCopies("b", atLeast: 2);
    copies.Should().HaveCount(2);
    copies.Should().OnlyContain(c => c.content.Length == _LINK_FILE_BYTES && c.content.SequenceEqual(copies[0].content));
  }

  [Test]
  [Category("EdgeCase")]
  [Description("Only on Linux: links to nothing, to a folder, with blanks and umlauts; replaced and removed without touching what they name.")]
  public void SymbolicLink_GivenEveryKindOfTarget_ThenTheLinkIsKeptAndItsTargetLeftAlone() {
    using var pool = MountedPool.Create(members: 1);
    Directory.CreateDirectory(pool.PathTo("folder"));
    File.WriteAllText(pool.PathTo("folder", "inside"), "x");

    _Succeed(pool, "ln", "-s", "/nowhere/at all/größe", "dangling");
    _Succeed(pool, "readlink", "dangling").Should().Be("/nowhere/at all/größe");

    _Succeed(pool, "ln", "-s", "folder", "to-folder");
    _Succeed(pool, "cat", "to-folder/inside").Should().Be("x");

    _Succeed(pool, "ln", "-sfn", "dangling", "to-folder"); // made under another name, renamed over the old link
    _Succeed(pool, "readlink", "to-folder").Should().Be("dangling");

    _Run(pool.MountPath, "ln", "-s", "other", "to-folder").ExitCode.Should().NotBe(0, "the name is taken");
    _Succeed(pool, "ln", "-s", new string('p', 1024), "longest");
    _Succeed(pool, "readlink", "longest").Should().HaveLength(1024);
    _Run(pool.MountPath, "ln", "-s", new string('p', 1025), "too-long").Error.Should().Contain("File name too long");

    _Succeed(pool, "rm", "-r", "to-folder", "dangling", "longest");
    File.ReadAllText(pool.PathTo("folder", "inside")).Should().Be("x");
    _Succeed(pool, "ls", "-A").Should().Be("folder");
  }

  [Test]
  [Category("HappyPath")]
  [Description("Only on Linux: a git repository with links is cloned into the pool, and git finds nothing changed in it.")]
  public void Git_GivenARepositoryWithLinks_WhenItIsClonedIntoThePool_ThenItIsClean() {
    using var pool = MountedPool.Create(members: 2);
    var origin = Path.Combine(pool.Root, "origin");
    Directory.CreateDirectory(Path.Combine(origin, "sub"));
    File.WriteAllText(Path.Combine(origin, "file"), "1");
    File.CreateSymbolicLink(Path.Combine(origin, "sub", "link"), "../file");
    foreach (var arguments in new string[][] {
      ["init", "-q"], ["add", "-A"],
      ["-c", "user.name=t", "-c", "user.email=t@example.invalid", "-c", "commit.gpgsign=false", "commit", "-q", "-m", "1"],
    })
      _Run(origin, "git", arguments).ExitCode.Should().Be(0);

    _Succeed(pool, "git", "clone", "-q", origin, "clone");

    _Succeed(pool, "git", "-C", "clone", "status", "--porcelain").Should().BeEmpty();
    _Succeed(pool, "readlink", "clone/sub/link").Should().Be("../file");
    _Succeed(pool, "cp", "-a", "clone", "copied");
    _Succeed(pool, "readlink", "copied/sub/link").Should().Be("../file");
  }

  [Test]
  [Category("EdgeCase")]
  [Description("Only on Linux: a stored link copied back as a file, as from a disk taken out of the pool, is the link again.")]
  public void SymbolicLink_GivenItsStoredFileIsCopiedIn_ThenTheCopySucceedsAndIsTheLink() {
    using var pool = MountedPool.Create(members: 1);
    _Succeed(pool, "ln", "-s", "a", "b");
    var stored = Path.Combine(pool.Root, "stored");
    File.WriteAllBytes(stored, pool.WaitForPhysicalCopies("b")[0].content);

    _Succeed(pool, "cp", "-p", stored, "c");

    MountedPool.WaitUntil(() => _Run(pool.MountPath, "readlink", "c").Output == "a", TimeSpan.FromSeconds(10)).Should().BeTrue(pool.MountLog);
  }

  [Test]
  [Category("ErrorHandling")]
  [Description("Only on Linux: a hard link is refused as file systems without them do (EPERM), and both files stay as they were.")]
  public void HardLink_ThenItIsRefusedAsNotPermitted() {
    using var pool = MountedPool.Create(members: 1);
    File.WriteAllText(pool.PathTo("a"), "1");

    // the call itself, not `ln`: the one of Ubuntu 26.04 words EPERM and EACCES alike
    var result = link(pool.PathTo("a"), pool.PathTo("b"));
    var error = Marshal.GetLastPInvokeError();

    result.Should().Be(-1);
    error.Should().Be(1, "EPERM, not '" + Marshal.GetPInvokeErrorMessage(error) + "'");
    File.ReadAllText(pool.PathTo("a")).Should().Be("1");
    File.Exists(pool.PathTo("b")).Should().BeFalse();
  }

  [Test]
  [Category("HappyPath")]
  [Description("Only on Linux: `fallocate` takes the room on every copy, and the file can then be written.")]
  public void Fallocate_GivenThereIsRoom_ThenEveryCopyHasItOnItsDisk() {
    const long size = 32L * 1024 * 1024;
    using var pool = MountedPool.Create(members: 2, poolDefaults: MountedPool.DuplicatedOnOneDisk);

    _Succeed(pool, "fallocate", "-l", size.ToString(), "f");

    new FileInfo(pool.PathTo("f")).Length.Should().Be(size);
    pool.WaitForPhysicalCopies("f", atLeast: 2).Should().HaveCount(2).And.OnlyContain(c => c.content.Length == size);
    foreach (var copy in pool.MemberPaths.SelectMany(m => Directory.EnumerateFiles(Path.GetFullPath(m) + "/", "f", SearchOption.AllDirectories)))
      (long.Parse(_Succeed(pool, "stat", "-c", "%b", copy)) * 512).Should().BeGreaterThanOrEqualTo(size, $"'{copy}' holds the room, not a hole");

    _Succeed(pool, "dd", "if=/dev/zero", "of=f", "bs=1M", "count=1", "conv=notrunc", "status=none");
    new FileInfo(pool.PathTo("f")).Length.Should().Be(size);
  }

  [Test]
  [Category("EdgeCase")]
  [Description("Only on Linux: `fallocate` inside a file with holes takes the room for them on every copy and leaves size and content alone.")]
  public void Fallocate_GivenAFileWithHoles_ThenEveryCopyHasTheRoomInside() {
    const long size = 32L * 1024 * 1024;
    using var pool = MountedPool.Create(members: 2, poolDefaults: MountedPool.DuplicatedOnOneDisk);
    _Succeed(pool, "truncate", "-s", size.ToString(), "f");
    string[] copies = [];
    MountedPool.WaitUntil(() => (copies = [.. pool.MemberPaths.SelectMany(m => Directory.EnumerateFiles(Path.GetFullPath(m) + "/", "f", SearchOption.AllDirectories))]).Length == 2,
      TimeSpan.FromSeconds(10)).Should().BeTrue(pool.MountLog);
    Func<string, long> _Allocated = copy => long.Parse(_Succeed(pool, "stat", "-c", "%b", copy)) * 512;
    copies.Should().OnlyContain(c => _Allocated(c) < size / 4, "the file begins as one hole");

    var (exitCode, _, error) = _Run(pool.MountPath, "fallocate", "-o", (size / 4).ToString(), "-l", (size / 2).ToString(), "f");
    if (error.Contains("not supported"))
      Assert.Ignore("The members' file system does not say where a file has holes");

    exitCode.Should().Be(0, error);
    copies.Should().OnlyContain(c => _Allocated(c) >= size / 2);
    new FileInfo(pool.PathTo("f")).Length.Should().Be(size);
  }

  [Test]
  [Category("ErrorHandling")]
  [Description("Only on Linux: `fallocate` of more than the disks have is refused for lack of space and leaves the file as it was.")]
  public void Fallocate_GivenTooLittleRoom_ThenItIsRefusedAndTheFileIsUnchanged() {
    using var pool = MountedPool.Create(members: 1);
    File.WriteAllText(pool.PathTo("f"), "kept");

    var (exitCode, _, error) = _Run(pool.MountPath, "fallocate", "-l", (1L << 46).ToString(), "f");

    exitCode.Should().NotBe(0);
    error.Should().Contain("No space left on device");
    File.ReadAllText(pool.PathTo("f")).Should().Be("kept");
  }

}
