using System.Diagnostics;
using System.Text.Json;
using DivisonM.EndToEnd.Tests.TestSupport;
using FluentAssertions;
using NUnit.Framework;

namespace DivisonM.EndToEnd.Tests;

/// <summary>
/// A drive that stops answering, as the dashboard meets it (NFR-UI-STEADY, NFR-UI-APPLY).
///
/// The hung drive is real: a mounted pool whose process is stopped, so every call on its mount point
/// blocks in the kernel, like a share whose server went away. Another pool has a member on it.
/// </summary>
[TestFixture]
[Category("EndToEnd")]
[Category("Driver")]
[Category("ManagementApi")]
[NonParallelizable]
public class HangingDriveEndToEndTests {

  private static readonly TimeSpan _CLI = TimeSpan.FromMinutes(1);

  private readonly string _suffix = Guid.NewGuid().ToString("N")[..8];
  private string _root = "";
  private string _mount = "";
  private Process? _mounting;
  private ManagementDaemon? _daemon;

  private string _Hung => "e2ehung" + this._suffix;
  private string _Nested => "e2enest" + this._suffix;

  [SetUp]
  public void MountAPoolAndPutAMemberOnIt() {
    if (!OperatingSystem.IsLinux())
      Assert.Ignore("stopping a process with SIGSTOP, so that its mount hangs, exists on Linux only");

    DriverPrerequisite.RequireAvailable();
    this._root = Path.Combine(Path.GetTempPath(), "dbe2e-hang-" + this._suffix);
    string[] folders = ["h0", "h1", "n1", "mnt"];
    foreach (var folder in folders)
      Directory.CreateDirectory(Path.Combine(this._root, folder));

    this._mount = Path.Combine(this._root, "mnt");
    DbMount.RunExpectingSuccess(_CLI, "pool-create", "-n", this._Hung, "-m", Path.Combine(this._root, "h0"), "-m", Path.Combine(this._root, "h1"));
    this._mounting = DbMount.Start(["mount", "--manifest", this._Hung, "--target", this._mount, "--foreground"], out var stdout, out var stderr);
    var watch = Stopwatch.StartNew();
    while (!File.ReadAllText("/proc/mounts").Contains(this._mount, StringComparison.Ordinal)) {
      if (this._mounting.HasExited || watch.Elapsed > TimeSpan.FromSeconds(60))
        Assert.Fail($"the pool did not mount:{Environment.NewLine}{DbMount.Snapshot(stdout)}{Environment.NewLine}{DbMount.Snapshot(stderr)}");

      Thread.Sleep(100);
    }

    var part = Path.Combine(this._mount, "part");
    Directory.CreateDirectory(part);
    DbMount.RunExpectingSuccess(_CLI, "pool-create", "-n", this._Nested, "-m", part, "-m", Path.Combine(this._root, "n1"));
    this._daemon = ManagementDaemon.Start();
  }

  [TearDown]
  public void Tidy() {
    if (this._mounting is { HasExited: false }) {
      this._Signal("CONT"); // first, or nothing below can look at the mount
      DbMount.Run(_CLI, "unmount", this._mount);
      this._mounting.WaitForExit(20_000);
    }

    this._daemon?.Dispose();
    if (this._mounting != null) {
      DbMount.KillTree(this._mounting);
      this._mounting.Dispose();
    }

    if (this._root.Length == 0)
      return;

    DbMount.ForgetPool(this._Hung);
    DbMount.ForgetPool(this._Nested);
    try {
      Directory.Delete(this._root, true);
    } catch (Exception) {
      // best effort
    }
  }

  private void _Signal(string name) {
    using var kill = Process.Start("kill", [$"-{name}", this._mounting!.Id.ToString()]);
    kill.WaitForExit();
    kill.ExitCode.Should().Be(0);
  }

  private JsonElement _Frame() => this._daemon!.GetJson("api/pools");

  private static JsonElement _Pool(JsonElement frame, string name)
    => frame.GetProperty("pools").EnumerateArray().SingleOrDefault(p => p.GetProperty("name").GetString() == name);

  private static JsonElement[] _Members(JsonElement pool)
    => pool.ValueKind == JsonValueKind.Undefined ? [] : [.. pool.GetProperty("members").EnumerateArray()];

  private JsonElement _FrameWhere(Func<JsonElement, bool> wanted, string what) {
    var watch = Stopwatch.StartNew();
    while (watch.Elapsed < TimeSpan.FromSeconds(30)) {
      var frame = this._Frame();
      if (wanted(frame))
        return frame;

      Thread.Sleep(200);
    }

    throw new TimeoutException($"{what}; last frame: {this._Frame()}{Environment.NewLine}{this._daemon!.Log}");
  }

  [Test]
  [Category("Exception")]
  [Description("A drive stops answering: the dashboard keeps its pace, only that member is reported as not answering, settings are still saved at once, and the member is back when the drive is.")]
  public void Dashboard_GivenADriveStopsAnswering_ThenOnlyItsMemberIsLost() {
    this._FrameWhere(f => _Members(_Pool(f, this._Nested)) is { Length: 2 } m && m.All(x => x.GetProperty("online").GetBoolean() && x.GetProperty("bytesTotal").GetInt64() > 0)
                          && _Pool(f, this._Hung).GetProperty("metrics").ValueKind == JsonValueKind.Object, "both pools must be up first");
    using var stream = this._daemon!.WatchStream();
    this._Signal("STOP");

    var stamps = new HashSet<string>();
    for (var i = 0; i < 16; ++i) {
      stamps.Add(this._Frame().GetProperty("stampUtc").GetString()!);
      Thread.Sleep(500);
    }

    stamps.Count.Should().BeGreaterThanOrEqualTo(6, "eight seconds with a hung drive are about eight frames");

    var frame = this._FrameWhere(f => _Members(_Pool(f, this._Nested)).Any(m => m.GetProperty("state").GetString() == "silent"), "the member on the hung drive must be reported");
    var silent = _Members(_Pool(frame, this._Nested)).Single(m => m.GetProperty("state").GetString() == "silent");
    silent.GetProperty("lastSeenUtc").GetDateTime().Should().BeBefore(frame.GetProperty("stampUtc").GetDateTime());
    silent.GetProperty("bytesTotal").GetInt64().Should().BePositive("its last known space is still shown");
    _Members(_Pool(frame, this._Nested)).Count(m => m.GetProperty("online").GetBoolean()).Should().Be(1, "the other member is untouched");
    var age = frame.GetProperty("stampUtc").GetDateTime() - _Pool(frame, this._Hung).GetProperty("metrics").GetProperty("stampUtc").GetDateTime();
    age.Should().BeGreaterThan(TimeSpan.FromSeconds(5), "the stopped pool's statistics say how old they are");

    var watch = Stopwatch.StartNew();
    foreach (var pool in new[] { this._Nested, this._Hung }) {
      var saved = this._daemon.PostJson($"api/pool/duplication?pool={pool}", new { level = 2 });
      saved.GetProperty("ok").GetBoolean().Should().BeTrue($"the save must be accepted: {saved}");
    }

    watch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(10), "a save does not wait for a drive that is known to be silent");
    this._FrameWhere(f => _Pool(f, this._Nested).GetProperty("duplication").GetInt32() == 2, "the saved value must show although the drive hangs");

    this._Signal("CONT");
    this._FrameWhere(f => _Members(_Pool(f, this._Nested)).All(m => m.GetProperty("online").GetBoolean()), "the member must be back once its drive answers");
    stream.Drops.Should().Be(0, $"the live connection stays up throughout; last error: {stream.LastError}");
  }
}
