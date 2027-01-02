using System.Diagnostics;
using System.Text.Json;
using DivisonM.EndToEnd.Tests.TestSupport;
using FluentAssertions;
using NUnit.Framework;

namespace DivisonM.EndToEnd.Tests;

/// <summary>
/// Mounting at boot on Linux as its users meet it: the unit and the helper of mount(8) set up in the real systemd, the
/// pool used by a normal user (FR-MOUNT-BOOT, FR-MOUNT-OWNER, FR-MOUNT-ONE, FR-MOUNT-FSTAB).
///
/// It writes to /etc and needs sudo without a password, so it runs on the machines of the CI, and elsewhere only where
/// DBE2E_BOOT_SERVICE=1 says that the machine is there for it.
/// </summary>
[TestFixture]
[Category("EndToEnd")]
[Category("Driver")]
[NonParallelizable]
[Platform("Linux")]
public class BootServiceEndToEndTests {

  private const string _MACHINE_CONFIG = "/etc/drivebenderutility";
  private const string _UNITS = "/etc/systemd/system";

  private bool _hadConfig;
  private string _fstab = "", _path = "", _user = "", _root = "", _pool = "", _target = "", _manifest = "";
  private Guid _id;
  private string[] _members = [];

  private string _Unit => $"drivebender-pool@{this._id:D}.service";

  [SetUp]
  public void SetUp() {
    this._root = "";
    if (!Directory.Exists("/run/systemd/system"))
      Assert.Ignore("needs systemd");
    if (Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true" && Environment.GetEnvironmentVariable("DBE2E_BOOT_SERVICE") != "1")
      Assert.Ignore("changes /etc; set DBE2E_BOOT_SERVICE=1 on a machine that is there for it");
    if (!_Run("sudo", "-n", "true").Succeeded)
      Assert.Ignore("needs sudo without a password");

    this._hadConfig = Directory.Exists(_MACHINE_CONFIG);
    this._fstab = File.ReadAllText("/etc/fstab");
    this._path = Environment.GetEnvironmentVariable("PATH")!;
    this._user = _Run("id", "-u").StandardOutput.Trim() + ":" + _Run("id", "-g").StandardOutput.Trim();
    this._root = Path.Combine(Path.GetTempPath(), "dbe2e boot-" + Guid.NewGuid().ToString("N")); // with a blank, as people have them
    this._members = [Path.Combine(this._root, "m0"), Path.Combine(this._root, "m1")];
    this._target = Path.Combine(this._root, "pool");
    foreach (var folder in (string[])[.. this._members, this._target])
      Directory.CreateDirectory(folder);

    this._pool = "e2eboot" + Guid.NewGuid().ToString("N")[..8];
    DbMount.RunExpectingSuccess(TimeSpan.FromMinutes(1),
      "pool-create", "-n", this._pool, "-m", this._members[0], "-m", this._members[1], "--mount", this._target);
    DbMount.SetPoolDefaults(this._pool, MountedPool.DuplicatedOnOneDisk);
    this._id = DbMount.PoolIdOf(this._pool);
    this._manifest = Path.Combine(DbMount.PoolRegistryDirectory, $"{this._id:D}.json");
  }

  [TearDown]
  public void TearDown() {
    if (this._root.Length == 0)
      return;

    Environment.SetEnvironmentVariable("PATH", this._path);
    if (Directory.Exists($"{_UNITS}/{this._Unit}.d"))
      _Sudo(DbMount.Executable, "uninstall-systemd", "--manifest", this._id.ToString());
    if (_IsMounted(this._target))
      _Sudo("umount", "-l", this._target);
    if (File.ReadAllText("/etc/fstab") != this._fstab)
      this._WriteFstab(this._fstab);
    _Sudo("rm", "-f", "/sbin/mount.drivebender", "/sbin/mount.fuse.drivebender");
    if (!this._hadConfig)
      _Sudo("rm", "-rf", _MACHINE_CONFIG);

    DbMount.ForgetPool(this._pool);
    _Sudo("rm", "-rf", this._root);
  }

  private static CliResult _Run(string file, params string[] arguments) {
    using var process = Process.Start(new ProcessStartInfo(file, arguments) { RedirectStandardOutput = true, RedirectStandardError = true })!;
    var output = process.StandardOutput.ReadToEndAsync();
    var errors = process.StandardError.ReadToEndAsync();
    if (!process.WaitForExit(TimeSpan.FromMinutes(2))) {
      process.Kill(true);
      throw new TimeoutException($"{file} {string.Join(' ', arguments)} did not end");
    }

    return new(process.ExitCode, output.Result, errors.Result);
  }

  private static CliResult _Sudo(params string[] arguments) => _Run("sudo", ["-n", .. arguments]);

  private void _WriteFstab(string text) {
    var file = Path.Combine(this._root, "fstab");
    File.WriteAllText(file, text);
    _Sudo("cp", file, "/etc/fstab").Succeeded.Should().BeTrue();
  }

  /// <summary>Asks the kernel: mountpoint(1) also says no to a mount whose process is gone, which is what must not be left.</summary>
  private static bool _IsMounted(string target) => File.ReadLines("/proc/mounts").Any(l => l.Split(' ')[1] == target.Replace(" ", @"\040"));

  private static void _Until(Func<bool> condition, string what, Func<string> evidence) {
    var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(60);
    while (!condition()) {
      if (DateTime.UtcNow > deadline)
        Assert.Fail($"{what} did not happen within a minute.{Environment.NewLine}{evidence()}");
      Thread.Sleep(200);
    }
  }

  private string _ServiceLog() => _Sudo("journalctl", "--no-pager", "-n", "40", "-u", this._Unit).Output;

  /// <summary>Writes as the user of the pool and looks whose the copies on the disks are.</summary>
  private void _UseAndCheckOwners(string folder) {
    Directory.CreateDirectory(Path.Combine(this._target, folder));
    File.WriteAllText(Path.Combine(this._target, folder, "file.txt"), "mine");
    File.ReadAllText(Path.Combine(this._target, folder, "file.txt")).Should().Be("mine");

    string[] Copies() => [.. _Sudo(["find", .. this._members, "-name", "file.txt", "-path", $"*{folder}*"]).StandardOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries)];
    _Until(() => Copies().Length == 2, "a copy on both disks", () => string.Join('\n', Copies()));
    foreach (var path in Copies().Concat(Copies().Select(p => Path.GetDirectoryName(p)!)))
      _Sudo("stat", "-c", "%u:%g", path).StandardOutput.Trim().Should().Be(this._user, $"'{path}' was made for that user");
  }

  [Test]
  [Category("HappyPath")]
  [Description("A user's pool mounted by the boot service is that user's on the disks too, cannot be mounted twice, and the service leaves nothing behind. Only on Linux: the service is a systemd unit, which Windows does not have.")]
  public void BootService_GivenAUsersPool_ThenItIsUsedByThatUserAndRemovedWithoutATrace() {
    var install = _Sudo(DbMount.Executable, "install-systemd", "--manifest", this._manifest, "--owner", this._user, "--enable", "--now");
    install.Succeeded.Should().BeTrue(install.Output);
    _Until(() => _IsMounted(this._target), "the mount", this._ServiceLog);
    _Run("systemctl", "is-enabled", this._Unit).StandardOutput.Trim().Should().Be("enabled");

    this._UseAndCheckOwners("folder");

    var second = Path.Combine(this._root, "second");
    Directory.CreateDirectory(second);
    var again = DbMount.Run(TimeSpan.FromMinutes(1), "mount", "--manifest", this._manifest, "--target", second);
    again.Succeeded.Should().BeFalse("two engines over the same disks corrupt each other");
    again.Output.Should().Contain("already mounted");

    var removed = _Sudo(DbMount.Executable, "uninstall-systemd", "--manifest", this._pool);
    removed.Succeeded.Should().BeTrue(removed.Output);

    _IsMounted(this._target).Should().BeFalse();
    _Run("systemctl", "is-active", this._Unit).Succeeded.Should().BeFalse();
    Directory.GetFileSystemEntries(_UNITS, "*drivebender*", SearchOption.AllDirectories).Should().BeEmpty();
    File.Exists("/sbin/mount.drivebender").Should().BeFalse();
    _Sudo(["find", .. this._members, "-name", "file.txt"]).StandardOutput.Should().NotBeEmpty("the files stay");
  }

  [Test]
  [Category("EdgeCase")]
  [Description("A service that is stopped, as at every shutdown, writes what it still holds and unmounts, also with a file open. Only on Linux: the service is a systemd unit, which Windows does not have.")]
  public void BootService_GivenAnOpenFile_WhenStopped_ThenWhatWasWrittenIsOnTheDisksAndTheMountIsGone() {
    _Sudo(DbMount.Executable, "install-systemd", "--manifest", this._manifest, "--owner", this._user, "--enable", "--now").Succeeded.Should().BeTrue();
    _Until(() => _IsMounted(this._target), "the mount", this._ServiceLog);
    var content = new byte[3_000_000];
    new Random(1).NextBytes(content);

    using (var open = new FileStream(Path.Combine(this._target, "open.bin"), FileMode.CreateNew, FileAccess.ReadWrite)) {
      open.Write(content);
      open.Flush();
      var watch = Stopwatch.StartNew();
      _Sudo("systemctl", "stop", this._Unit).Succeeded.Should().BeTrue(this._ServiceLog());
      watch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(45), "systemd kills what has not stopped after 90 s");

      _IsMounted(this._target).Should().BeFalse(this._ServiceLog());
      _Run("systemctl", "show", "-P", "Result", this._Unit).StandardOutput.Trim().Should().Be("success", this._ServiceLog());
      var copies = this._members.Select(m => Path.Combine(m, "open.bin")).Where(File.Exists).ToArray();
      copies.Should().NotBeEmpty();
      File.ReadAllBytes(copies[0]).Should().Equal(content);
      try {
        open.Dispose();
      } catch (IOException) {
        // the filesystem under it is gone
      }
    }
  }

  [Test]
  [Category("HappyPath")]
  [Description("The line install-systemd prints, put into /etc/fstab, mounts the pool with mount -a; umount ends the process and the files are on the disks. Only on Linux: Windows has no /etc/fstab.")]
  public void Fstab_GivenThePrintedLine_ThenMountAllMountsAndUmountEndsIt() {
    var install = _Sudo(DbMount.Executable, "install-systemd", "--manifest", this._manifest, "--owner", this._user);
    install.Succeeded.Should().BeTrue(install.Output);
    var line = install.StandardOutput.Split('\n').Single(l => l.Contains("/etc/fstab: ")).Split("/etc/fstab: ")[1]
      .Replace("<mountpoint>", this._target.Replace(" ", @"\040"));
    this._WriteFstab($"{this._fstab.TrimEnd()}\n{line}\n");

    var mount = _Sudo("mount", "-a");
    mount.Succeeded.Should().BeTrue(mount.Output);
    _IsMounted(this._target).Should().BeTrue("mount answers once the pool is there");
    this._UseAndCheckOwners("by fstab");

    _Sudo("umount", this._target).Succeeded.Should().BeTrue();
    _IsMounted(this._target).Should().BeFalse();
    _Until(() => !_Run("pgrep", "-f", $"{this._id:D}.json").Succeeded, "the end of the process", () => _Run("ps", "-ef").Output);
  }

  [Test]
  [Category("Exception")]
  [Description("A pool that cannot mount makes mount fail with the reason, without waiting for its limit. Only on Linux: Windows has no /etc/fstab.")]
  public void Fstab_GivenAPoolWithoutItsDisks_ThenMountFailsAtOnceWithTheReason() {
    _Sudo(DbMount.Executable, "install-systemd", "--manifest", this._manifest).Succeeded.Should().BeTrue();
    foreach (var member in this._members)
      Directory.Delete(member, true);
    this._WriteFstab($"{this._fstab.TrimEnd()}\n{_MACHINE_CONFIG}/pools/{this._id:D}.json {this._target.Replace(" ", @"\040")} fuse.drivebender defaults 0 0\n");

    var watch = Stopwatch.StartNew();
    var mount = _Sudo("mount", "-a");

    mount.Succeeded.Should().BeFalse();
    mount.Output.Should().Contain("no online member");
    watch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(45), "the limit for a pool that is still coming up is 90 s");
    _IsMounted(this._target).Should().BeFalse();
  }

  /// <summary>Puts a pkexec before the real one, which would ask a person for a password.</summary>
  private void _PretendPkexec(string script) {
    var folder = Path.Combine(this._root, "bin");
    Directory.CreateDirectory(folder);
    var file = Path.Combine(folder, "pkexec");
    File.WriteAllText(file, "#!/bin/sh\n" + script);
    if (!OperatingSystem.IsWindows())
      File.SetUnixFileMode(file, (UnixFileMode)0b111_101_101);
    Environment.SetEnvironmentVariable("PATH", folder + ":" + this._path);
  }

  private static JsonElement _Finished(ManagementDaemon daemon, JsonElement started) {
    started.GetProperty("ok").GetBoolean().Should().BeTrue(started.ToString());
    var id = started.GetProperty("result").GetProperty("jobId").GetString();
    JsonElement job = default;
    _Until(() => (job = daemon.PostJson($"api/job?id={id}").GetProperty("result")).GetProperty("state").GetString() == "done", "the end of the job", () => job.ToString());
    return job.GetProperty("completed");
  }

  [Test]
  [Category("HappyPath")]
  [Description("The dashboard of a normal user sets up the boot service with the administrator's rights, shows that it runs, and removes it again. Only on Linux: the service is a systemd unit, which Windows does not have.")]
  public void Dashboard_GivenTheRights_ThenItSetsUpTheServiceShowsItAndRemovesIt() {
    this._PretendPkexec("shift\nexec sudo -n \"$@\"\n"); // without --disable-internal-agent
    using var daemon = ManagementDaemon.Start();
    var url = $"api/pool/boot?pool={this._id:D}";
    _Until(() => this._Card(daemon) is { Installed: false }, "the card without a service", () => daemon.Log);
    daemon.GetJson(url).GetProperty("result").GetProperty("installed").GetBoolean().Should().BeFalse();

    var enabled = _Finished(daemon, daemon.PostJson(url, new { enabled = true }));
    enabled.GetProperty("ok").GetBoolean().Should().BeTrue(enabled.ToString());
    _Until(() => _IsMounted(this._target), "the mount", this._ServiceLog);
    daemon.GetJson(url).GetProperty("result").GetProperty("running").GetBoolean().Should().BeTrue();
    _Until(() => this._Card(daemon) is { Running: true }, "the card that says so", () => daemon.GetJson("api/pools").ToString());
    this._UseAndCheckOwners("dashboard");
    foreach (var verb in (string[])["delete", "purge", "forget"])
      daemon.PostJson($"api/pool/{verb}?pool={this._id:D}").GetProperty("ok").GetBoolean().Should().BeFalse($"{verb} must not touch a pool the service has mounted");
    File.ReadAllText(Path.Combine(this._target, "dashboard", "file.txt")).Should().Be("mine");

    DbMount.SetPoolDefaults(this._pool, MountedPool.DuplicatedOnOneDisk); // counts the version up, as every change does
    daemon.GetJson(url).GetProperty("result").GetProperty("outdated").GetBoolean().Should().BeTrue();
    _Finished(daemon, daemon.PostJson(url, new { enabled = true })).GetProperty("ok").GetBoolean().Should().BeTrue();
    daemon.GetJson(url).GetProperty("result").GetProperty("outdated").GetBoolean().Should().BeFalse();
    _Until(() => _IsMounted(this._target), "the mount with the new settings", this._ServiceLog);

    var disabled = _Finished(daemon, daemon.PostJson(url, new { enabled = false }));
    disabled.GetProperty("ok").GetBoolean().Should().BeTrue(disabled.ToString());
    _IsMounted(this._target).Should().BeFalse();
    daemon.GetJson(url).GetProperty("result").GetProperty("installed").GetBoolean().Should().BeFalse();
  }

  /// <summary>What the card of the pool says; <see langword="null"/> while the first look at the disks or at systemd still runs.</summary>
  private (bool Installed, bool Running)? _Card(ManagementDaemon daemon) {
    foreach (var pool in daemon.GetJson("api/pools").GetProperty("pools").EnumerateArray())
      if (pool.GetProperty("id").GetGuid() == this._id && pool.GetProperty("boot") is { ValueKind: JsonValueKind.Object } boot)
        return (boot.GetProperty("installed").GetBoolean(), boot.GetProperty("running").GetBoolean());

    return null;
  }

  [Test]
  [Category("Exception")]
  [Description("Where nobody gives the rights, the dashboard shows the command that does the same, and that command works. Only on Linux: the service is a systemd unit, which Windows does not have.")]
  public void Dashboard_GivenNoRights_ThenItShowsTheCommandAndTheCommandWorks() {
    this._PretendPkexec("exit 127\n");
    using var daemon = ManagementDaemon.Start();

    var refused = _Finished(daemon, daemon.PostJson($"api/pool/boot?pool={this._id:D}", new { enabled = true }));

    refused.GetProperty("ok").GetBoolean().Should().BeFalse();
    var command = refused.GetProperty("command").GetString()!;
    command.Should().StartWith("sudo ");
    var typed = _Run("sh", "-c", command);
    typed.Succeeded.Should().BeTrue(typed.Output);
    _Until(() => _IsMounted(this._target), "the mount", this._ServiceLog);
  }

}
