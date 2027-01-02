using DivisonM.Mount;
using DivisonM.Vfs;
using DivisonM.Vfs.Tests.TestSupport;
using FluentAssertions;
using NUnit.Framework;

namespace DivisonM.Vfs.Tests.Unit;

[TestFixture]
[Category("Unit")]
public class SystemdFilesTests {

  private static readonly Guid _poolId = Guid.Parse("b1f20000-0000-0000-0000-00000000000a");

  private FakeHostEnvironment _host = null!;
  private ManifestStore _store = null!;
  private PoolProvider _provider = null!;
  private PoolManifest _manifest = null!;

  [SetUp]
  public void SetUp() {
    this._host = new();
    this._store = new(this._host);
    this._provider = new(this._host, this._store, [new JsonManifestSource(this._store)]);
    this._manifest = new() { PoolId = _poolId, Name = "My Pool", Members = [] };
  }

  private string? _Instance(string manifest) => SystemdFiles.Instance(manifest, this._host, this._store, this._provider);

  [TestCase("My Pool")]
  [TestCase("my pool")]
  [TestCase("b1f20000-0000-0000-0000-00000000000a")]
  [Category("HappyPath")]
  public void Instance_GivenARegisteredPool_ThenItIsTheNameOfItsFile(string manifest) {
    this._store.Save(this._manifest);

    var instance = this._Instance(manifest);

    this._host.FileExists(Path.Combine(this._store.RegistryDirectory, instance + ".json")).Should().BeTrue();
  }

  [Test]
  [Category("HappyPath")]
  public void Instance_GivenAManifestElsewhere_ThenItIsRegisteredFirst() {
    var file = Path.Combine(Path.GetTempPath(), "media.json");
    this._host.WriteAllTextAtomic(file, ManifestSerializer.Write(this._manifest));

    this._Instance(file).Should().Be(_poolId.ToString("D"));

    this._host.FileExists(this._store.RegistryPathFor(_poolId)).Should().BeTrue();
  }

  [Test]
  [Category("EdgeCase")]
  public void Instance_GivenANamedFileOfTheRegistry_ThenItKeepsItsName() {
    var file = Path.Combine(this._store.RegistryDirectory, "media.json");
    this._host.WriteAllTextAtomic(file, ManifestSerializer.Write(this._manifest));

    this._Instance(file).Should().Be("media");
  }

  [Test]
  [Category("HappyPath")]
  public void Instance_GivenNewerSettingsElsewhere_ThenTheServiceGetsThem() {
    var file = Path.Combine(Path.GetTempPath(), "media.json");
    this._host.WriteAllTextAtomic(file, ManifestSerializer.Write(this._manifest));
    this._Instance(file);
    this._host.WriteAllTextAtomic(file, ManifestSerializer.Write(this._manifest with { Name = "Renamed", Version = this._manifest.Version + 1 }));

    this._Instance(file);

    ManifestSerializer.Parse(this._host.ReadAllText(this._store.RegistryPathFor(_poolId))).Name.Should().Be("Renamed");
  }

  [Test]
  [Category("EdgeCase")]
  public void Instance_GivenOlderSettingsElsewhere_ThenTheServiceKeepsItsOwn() {
    this._store.Save(this._manifest with { Name = "Newer", Version = 7 });
    var file = Path.Combine(Path.GetTempPath(), "media.json");
    this._host.WriteAllTextAtomic(file, ManifestSerializer.Write(this._manifest));

    this._Instance(file);

    ManifestSerializer.Parse(this._host.ReadAllText(this._store.RegistryPathFor(_poolId))).Name.Should().Be("Newer");
  }

  [TestCase("My Pool")]
  [TestCase("B1F20000-0000-0000-0000-00000000000A")]
  [Category("HappyPath")]
  public void InstalledInstance_GivenThePool_ThenItIsFoundAndNothingIsRegistered(string manifest) {
    this._store.Save(this._manifest);

    SystemdFiles.InstalledInstance(manifest, this._host, this._store, this._provider, name => name == _poolId.ToString("D")).Should().Be(_poolId.ToString("D"));
  }

  [Test]
  [Category("EdgeCase")]
  public void InstalledInstance_GivenADeletedPool_ThenItsServiceIsStillFound()
    => SystemdFiles.InstalledInstance(_poolId.ToString(), this._host, this._store, this._provider, _ => true).Should().Be(_poolId.ToString("D"));

  [TestCase("../../evil")]
  [TestCase("My Pool")]
  [Category("Exception")]
  public void InstalledInstance_GivenNoService_ThenThereIsNone(string manifest)
    => SystemdFiles.InstalledInstance(manifest, this._host, this._store, this._provider, name => name.Contains("evil")).Should().BeNull();

  [Test]
  [Category("Exception")]
  public void Instance_GivenNoSuchPool_ThenThereIsNone() => this._Instance("Nothing").Should().BeNull();

  [TestCase("/opt/db/dbmount", "ExecStart=\"/opt/db/dbmount\" mount")]
  [TestCase("/home/a b/50%/$x/dbmount", "ExecStart=\"/home/a b/50%%/$$x/dbmount\" mount")]
  [Category("EdgeCase")]
  public void Unit_GivenAPlace_ThenItStartsTheProgramThere(string executable, string expected)
    => SystemdFiles.Unit("[Service]\nExecStart=/opt/drivebenderutility/dbmount mount --manifest x\n", executable).Should().Contain(expected);

  [TestCase("1000:100", 1000u, 100u)]
  [TestCase("0:0", 0u, 0u)]
  [Category("HappyPath")]
  public void Owner_GivenTwoNumbers_ThenTheyAreUserAndGroup(string text, uint uid, uint gid) => SystemdFiles.Owner(text).Should().Be((uid, gid));

  [TestCase(null)]
  [TestCase(":")]
  [TestCase("1000")]
  [TestCase("alice:users")]
  [TestCase("-1:0")]
  [TestCase("4294967295:0")]
  [TestCase("1:2:3")]
  [Category("Exception")]
  public void Owner_GivenAnythingElse_ThenThereIsNone(string? text) => SystemdFiles.Owner(text).Should().BeNull();

  [Test]
  [Category("EdgeCase")]
  public void Helper_GivenAPlaceWithAQuote_ThenTheShellReadsItAsOneWord()
    => SystemdFiles.Helper("command -v x || DBMOUNT=/opt/drivebenderutility/dbmount\n", "/home/it's/dbmount")
      .Should().Be("command -v x || DBMOUNT='/home/it'\\''s/dbmount'\n");

  [Test]
  [Category("HappyPath")]
  public void ShippedFiles_GivenAnotherPlace_ThenNeitherNamesTheOldOne() {
    var scripts = Path.Combine(AppContext.BaseDirectory, "scripts");
    if (!Directory.Exists(scripts))
      Assert.Ignore("the scripts are part of the Linux build");

    SystemdFiles.Unit(File.ReadAllText(Path.Combine(scripts, "drivebender-pool@.service")), "/srv/db/dbmount").Should().NotContain("/opt/").And.Contain("/srv/db/dbmount");
    SystemdFiles.Helper(File.ReadAllText(Path.Combine(scripts, "mount.drivebender")), "/srv/db/dbmount").Should().NotContain("/opt/").And.Contain("/srv/db/dbmount");
  }

}
