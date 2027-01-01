using DivisonM.Mount;
using FluentAssertions;
using NUnit.Framework;

namespace DivisonM.Vfs.Tests.Unit;

/// <summary>The boot service on Linux (FR-MOUNT-BOOT), on a folder in place of the root and with a systemctl that only notes.</summary>
[TestFixture]
[Category("Unit")]
public class BootServiceTests {

  private const string _POOL = "b1f20000-0000-0000-0000-00000000000a";
  private const string _OTHER = "b1f20000-0000-0000-0000-00000000000b";

  private string _root = null!;
  private List<string> _calls = null!;
  private Func<string, (int, string)> _answer = null!;
  private BootService _service = null!;

  private string _Path(string path) => Path.Combine(this._root, path);
  private string _Unit => this._Path("etc/systemd/system/drivebender-pool@.service");
  private string _Helper => this._Path("sbin/mount.drivebender");
  private string _Settings(string pool) => this._Path($"etc/systemd/system/drivebender-pool@{pool}.service.d");

  [SetUp]
  public void SetUp() {
    this._root = Path.Combine(Path.GetTempPath(), "dbboot-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(this._Path("etc/systemd/system"));
    Directory.CreateDirectory(this._Path("sbin"));
    this._calls = [];
    this._answer = _ => (0, "");
    this._service = new(this._root, arguments => {
      var call = string.Join(' ', arguments);
      this._calls.Add(call);
      return this._answer(call);
    });
  }

  [TearDown]
  public void TearDown() => Directory.Delete(this._root, true);

  private void _Install(string pool, (uint, uint)? owner = null) => this._service.Install(pool, owner, "[Unit]\n", "#!/bin/sh\n");

  [Test]
  [Category("HappyPath")]
  public void Install_GivenAnOwner_ThenUnitHelperAndSettingsAreThereAndSystemdReadsThem() {
    this._Install(_POOL, (1000, 100));

    File.Exists(this._Unit).Should().BeTrue();
    File.Exists(this._Helper).Should().BeTrue();
    File.ReadAllText(Path.Combine(this._Settings(_POOL), "owner.conf")).Should().Contain("--owner 1000:100");
    this._calls.Should().Equal("daemon-reload");
    this._service.IsInstalled(_POOL).Should().BeTrue();
  }

  [Test]
  [Category("EdgeCase")]
  public void Install_GivenNoOwnerAfterOne_ThenTheFormerOwnerIsGone() {
    this._Install(_POOL, (1000, 100));

    this._Install(_POOL);

    this._service.IsInstalled(_POOL).Should().BeTrue();
    Directory.GetFiles(this._Settings(_POOL)).Select(File.ReadAllText).Should().NotContain(text => text.Contains("--owner"));
  }

  [Test]
  [Category("HappyPath")]
  public void Uninstall_GivenTheLastPool_ThenNothingIsLeft() {
    this._Install(_POOL, (1000, 100));
    this._calls.Clear();

    this._service.Uninstall(_POOL).Should().Be(new BootService.Removal(UnitRemoved: true, HelperRemoved: true));

    Directory.Exists(this._Settings(_POOL)).Should().BeFalse();
    File.Exists(this._Unit).Should().BeFalse();
    Directory.GetFileSystemEntries(this._Path("sbin")).Should().BeEmpty();
    this._calls.Should().ContainInOrder($"stop drivebender-pool@{_POOL}.service", $"disable drivebender-pool@{_POOL}.service", "daemon-reload");
  }

  [Test]
  [Category("EdgeCase")]
  public void Uninstall_GivenAnotherPool_ThenTheSharedFilesStay() {
    this._Install(_POOL);
    this._Install(_OTHER);

    this._service.Uninstall(_POOL).Should().Be(new BootService.Removal(false, false));

    File.Exists(this._Unit).Should().BeTrue();
    File.Exists(this._Helper).Should().BeTrue();
    this._service.IsInstalled(_OTHER).Should().BeTrue();
  }

  [Test]
  [Category("EdgeCase")]
  public void Uninstall_GivenAnotherPoolEnabledByAnEarlierVersion_ThenTheUnitStays() {
    this._Install(_POOL);
    Directory.CreateDirectory(this._Path("etc/systemd/system/multi-user.target.wants"));
    File.WriteAllText(this._Path("etc/systemd/system/multi-user.target.wants/drivebender-pool@media.service"), "");

    this._service.Uninstall(_POOL).UnitRemoved.Should().BeFalse();
  }

  [TestCase("/etc/drivebenderutility/pools/x.json /mnt/x fuse.drivebender defaults 0 0", false)]
  [TestCase("x\t/mnt/x\tdrivebender\tdefaults", false)]
  [TestCase("# x /mnt/x fuse.drivebender defaults 0 0", true)]
  [TestCase("UUID=1 / ext4 defaults 0 1", true)]
  [Category("EdgeCase")]
  public void Uninstall_GivenAnFstab_ThenTheHelperStaysWhileALineNeedsIt(string line, bool removed) {
    this._Install(_POOL);
    File.WriteAllText(this._Path("etc/fstab"), line + "\n");

    this._service.Uninstall(_POOL).Should().Be(new BootService.Removal(true, removed));

    File.Exists(this._Helper).Should().Be(!removed);
  }

  [Test]
  [Category("Exception")]
  public void Uninstall_GivenAServiceThatDoesNotStop_ThenNothingIsRemoved() {
    this._Install(_POOL);
    this._answer = call => call.StartsWith("stop") ? (1, "Job failed") : (0, "");

    FluentActions.Invoking(() => this._service.Uninstall(_POOL)).Should().Throw<IOException>().WithMessage("*Job failed*");

    this._service.IsInstalled(_POOL).Should().BeTrue();
    File.Exists(this._Unit).Should().BeTrue();
  }

  [Test]
  [Category("Exception")]
  public void Enable_GivenSystemdRefuses_ThenItsReasonIsReported() {
    this._answer = _ => (1, "Unit is masked");

    FluentActions.Invoking(() => this._service.Enable(_POOL, now: true)).Should().Throw<IOException>().WithMessage("*masked*");
  }

  [TestCase(true, "enable", "restart")]
  [TestCase(false, "enable")]
  [Category("HappyPath")]
  public void Enable_ThenItStartsOnlyWhenAskedAndReadsNewSettings(bool now, params string[] verbs) {
    this._service.Enable(_POOL, now);

    this._calls.Should().Equal(verbs.Select(verb => $"{verb} drivebender-pool@{_POOL}.service"));
  }

  [TestCase("active", "running", "enabled", "success", true, true, false)]
  [TestCase("inactive", "dead", "enabled", "success", true, false, false)]
  [TestCase("activating", "auto-restart", "enabled", "exit-code", true, false, true)]
  [TestCase("failed", "failed", "disabled", "exit-code", false, false, true)]
  [Category("HappyPath")]
  public void State_GivenWhatSystemdSays_ThenItIsTold(string active, string sub, string file, string result, bool enabled, bool running, bool failing) {
    this._Install(_POOL);
    this._answer = _ => (0, $"Result={result}\nActiveState={active}\nSubState={sub}\nUnitFileState={file}\n");

    this._service.State(_POOL).Should().Be(new BootService.Status(true, enabled, running, failing));
  }

  [Test]
  [Category("EdgeCase")]
  public void State_GivenNoService_ThenSystemdIsNotAsked() {
    this._service.State(_POOL).Should().Be(new BootService.Status(false, false, false, false));

    this._calls.Should().BeEmpty();
  }

}
