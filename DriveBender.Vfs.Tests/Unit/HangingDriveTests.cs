using System.Diagnostics;
using DivisonM.Backends;
using DivisonM.Mount;
using DivisonM.Vfs;
using DivisonM.Vfs.Tests.TestSupport;
using FluentAssertions;
using NUnit.Framework;

namespace DivisonM.Vfs.Tests.Unit;

/// <summary>One drive that stops answering must cost the manager that drive, not the dashboard and not the other pools.</summary>
[TestFixture]
[Category("Unit")]
public class HangingDriveTests {

  private static readonly TimeSpan _PATIENCE = TimeSpan.FromMilliseconds(150);

  private FakeHostEnvironment _fake = null!;
  private HangingHostEnvironment _hanging = null!;
  private PatientHostEnvironment _host = null!;
  private ManifestStore _store = null!;
  private PoolManifest _pool = null!;

  [SetUp]
  public void SetUp() {
    this._fake = new FakeHostEnvironment();
    foreach (var root in new[] { @"C:\", @"D:\", @"E:\" })
      this._fake.AddVolume(root);

    this._fake.CreateDirectory(@"D:\pool");
    this._fake.CreateDirectory(@"E:\pool");
    this._hanging = new(this._fake, @"E:\");
    this._host = new(this._hanging, _PATIENCE, static path => path[..3].ToUpperInvariant());
    this._store = new(this._host);
    this._pool = new ManifestStore(this._fake).Save(new() {
      PoolId = Guid.NewGuid(),
      Name = "films",
      Members = [
        new() { MemberId = Guid.NewGuid(), Path = @"D:\pool" },
        new() { MemberId = Guid.NewGuid(), Path = @"E:\pool" },
      ],
    });
  }

  [TearDown]
  public void TearDown() => this._hanging.Dispose();

  private PoolProvider _Provider() => new(this._host, this._store, [new JsonManifestSource(this._store), new NativeScanSource(this._host)]);

  [Test]
  [Category("Exception")]
  public void Inspect_GivenOneMemberHangs_ThenItIsReportedAndTheOtherStaysOnline() {
    this._hanging.Hang();
    var provider = this._Provider();

    var health = provider.Inspect(provider.Discover().Single());

    health.Members.Select(m => (m.Online, m.Answers)).Should().Equal((true, true), (false, false));
    health.Warnings.Should().ContainSingle(w => w.Contains("does not answer"));
  }

  [Test]
  [Category("Performance")]
  public void Inspect_GivenADriveKeepsHanging_ThenOnlyTheFirstLookWaitsForIt() {
    this._hanging.Hang();
    var provider = this._Provider();
    provider.Inspect(provider.Discover().Single());
    var calls = this._hanging.Calls;

    var watch = Stopwatch.StartNew();
    for (var i = 0; i < 20; ++i)
      provider.Inspect(provider.Discover().Single());

    watch.Elapsed.Should().BeLessThan(20 * _PATIENCE);
    this._hanging.Calls.Should().Be(calls, "a drive that has not answered yet is not asked again");
  }

  [Test]
  [Category("HappyPath")]
  public void Inspect_GivenTheDriveAnswersAgain_ThenTheMemberIsOnlineAgain() {
    this._hanging.Hang();
    var provider = this._Provider();
    provider.Inspect(provider.Discover().Single());

    this._hanging.Release();

    var watch = Stopwatch.StartNew();
    while (watch.Elapsed < TimeSpan.FromSeconds(10) && provider.Inspect(provider.Discover().Single()).IsDegraded)
      Thread.Sleep(10);

    provider.Inspect(provider.Discover().Single()).Members.Should().OnlyContain(m => m.Online && m.Answers);
  }

  [Test]
  [Category("Exception")]
  public void Save_GivenOneMemberHangs_ThenTheRegistryAndTheOtherMemberHaveTheNewVersion() {
    this._hanging.Hang();

    var saved = this._store.Save(this._pool with { Name = "series" });

    this._store.TryLoadRegistry(this._pool.PoolId)!.Name.Should().Be("series");
    this._store.TryLoadMemberMirror(@"D:\pool")!.Version.Should().Be(saved.Version);
  }

  [Test]
  [Category("Exception")]
  public void Save_GivenTheMarkerCannotBeRead_ThenThatMemberIsNotStamped() {
    // an unread marker may be another pool's: "no answer" must never be taken for "no marker"
    var foreign = new MemberMarker { PoolId = Guid.NewGuid(), MemberId = Guid.NewGuid(), Name = "other" };
    this._fake.WriteAllTextAtomic(ManifestStore.MarkerPathFor(@"E:\pool"), ManifestSerializer.WriteMarker(foreign));
    this._hanging.Hang();

    this._store.Save(this._pool);
    this._hanging.Release();
    Thread.Sleep(_PATIENCE);

    new ManifestStore(this._fake).TryLoadMarker(@"E:\pool")!.PoolId.Should().Be(foreign.PoolId);
  }

  [Test]
  [Category("Exception")]
  public void Host_GivenTheCallItselfFails_ThenItsOwnErrorArrives() {
    var act = () => this._host.ReadAllText(@"D:\none.txt");
    var direct = () => this._fake.ReadAllText(@"D:\none.txt");
    act.Should().Throw<Exception>().Which.GetType().Should().Be(direct.Should().Throw<Exception>().Which.GetType());
  }

  [Test]
  [Category("EdgeCase")]
  public void Host_GivenTwoCallsHangAndOneReturns_ThenTheDriveIsStillLeftAlone() {
    using var first = new ManualResetEventSlim();
    using var second = new ManualResetEventSlim();
    var patience = new Patience(_PATIENCE);
    Task.WaitAll([.. new[] { first, second }.Select(gate => Task.Run(() => {
      var ask = () => patience.Ask("drive", () => { gate.Wait(); return 1; });
      ask.Should().Throw<DriveSilentException>();
    }))]);

    first.Set();
    Thread.Sleep(_PATIENCE);
    var asked = false;
    var third = () => patience.Ask("drive", () => asked = true);

    third.Should().Throw<DriveSilentException>("a write still out could land after a newer one");
    asked.Should().BeFalse();
    second.Set();
  }

  [Test]
  [Category("Performance")]
  public void Roll_GivenSeveralDrivesHang_ThenTheyCostOneWaitAndAreNotAskedAgain() {
    using var gate = new ManualResetEventSlim();
    var calls = 0;
    var roll = new DriveRoll(name => {
      if (!name.StartsWith("hung", StringComparison.Ordinal))
        return name != "empty";

      Interlocked.Increment(ref calls);
      gate.Wait();
      return true;
    }, TimeSpan.FromMilliseconds(400));
    string[] drives = ["a", "hung1", "hung2", "hung3", "hung4", "hung5", "empty", "b"];

    var watch = Stopwatch.StartNew();
    roll.Call(drives).Should().Equal("a", "b");
    watch.Elapsed.Should().BeLessThan(TimeSpan.FromMilliseconds(1600), "five hung drives cost one wait, not five");

    roll.Call(drives).Should().Equal("a", "b");
    calls.Should().Be(5, "a drive whose probe is still out is not asked again");

    gate.Set();
    watch.Restart();
    while (roll.Call(drives).Count < 7 && watch.Elapsed < TimeSpan.FromSeconds(10))
      Thread.Sleep(10);
    roll.Call(drives).Should().Equal("a", "hung1", "hung2", "hung3", "hung4", "hung5", "b");
  }

  [Test]
  [Category("Exception")]
  public void Roll_GivenADriveFails_ThenItIsLeftOutAndTheOthersAreNot()
    => new DriveRoll(name => name == "bad" ? throw new IOException("gone") : true, _PATIENCE).Call(["a", "bad", "b"]).Should().Equal("a", "b");

  private sealed class SlowRemote(ManualResetEventSlim gate) : IVolumeIOBackend, IRemoteMemberResolver {
    private readonly FakeVolumeIO _volume = new(Guid.NewGuid(), "remote", "REMOTE", 1L << 20);
    public int Calls;
    public string Scheme => "ftp";
    public BackendCaps Caps => this._volume.Caps;

    public IVolumeIO Open(MemberDescriptor member, ICredentialResolver? credentials) {
      Interlocked.Increment(ref this.Calls);
      if (member.DisplayName == "slow")
        gate.Wait();

      return this._volume;
    }

    public bool CanResolve(PoolMemberDefinition definition) => MemberSchemes.IsRemoteMember(definition);
    public PoolMember Resolve(PoolManifest manifest, PoolMemberDefinition definition) {
      this.Open(new(definition.MemberId, definition.Label!, definition.Path, null), null);
      return new(definition.MemberId, definition.Path, "REMOTE", definition.Role, true, 0) { Network = true };
    }
  }

  private static PoolMemberDefinition _Remote(string label) => new() { MemberId = Guid.NewGuid(), Path = $"ftp://{label}/pool", Label = label };

  [Test]
  [Category("Exception")]
  public void Resolve_GivenARemoteDoesNotAnswer_ThenOnlyItIsSilentAndItIsAskedOnce() {
    using var gate = new ManualResetEventSlim();
    var remote = new SlowRemote(gate);
    var resolver = new MemberResolver(this._host, this._store, remoteResolver: new PatientRemoteResolver(remote, _PATIENCE));
    var pool = this._pool with { Members = [_Remote("slow"), _Remote("quick")] };

    for (var round = 0; round < 3; ++round)
      resolver.ResolveAll(pool).Select(m => (m.Online, m.Answers, m.Network)).Should().Equal((false, false, true), (true, true, true));

    remote.Calls.Should().Be(1 + 3, "the silent one is left alone until its first call is back");
    gate.Set();
  }

  [Test]
  [Category("Exception")]
  public void OpenVolume_GivenOneRemoteIsStillConnecting_ThenAnotherOneOpens() {
    using var gate = new ManualResetEventSlim();
    var registry = new BackendRegistry();
    registry.Register(new SlowRemote(gate));
    using var resolver = new BackendMemberResolver(registry, new CredentialStore(this._fake));
    var connecting = Task.Run(() => resolver.OpenVolume(_Remote("slow")));
    Thread.Sleep(_PATIENCE);

    Task.Run(() => resolver.OpenVolume(_Remote("quick"))).Wait(TimeSpan.FromSeconds(10)).Should().BeTrue("a slow remote holds up nobody else");

    gate.Set();
    connecting.Wait(TimeSpan.FromSeconds(10)).Should().BeTrue();
  }

  private static T _Await<T>(LatestKnown<T> latest, Func<T, bool> wanted) where T : notnull {
    var watch = Stopwatch.StartNew();
    while (watch.Elapsed < TimeSpan.FromSeconds(10)) {
      if (latest.TryRead(out var value) && wanted(value))
        return value;

      Thread.Sleep(5);
    }

    throw new TimeoutException("the value never came");
  }

  [Test]
  [Category("HappyPath")]
  public void Latest_GivenTheFirstLookOrARefreshHangs_ThenReadingStillAnswersAtOnce() {
    using var gate = new ManualResetEventSlim();
    var n = 0;
    var latest = new LatestKnown<int>(() => { gate.Wait(); return ++n; }, TimeSpan.Zero);

    var watch = Stopwatch.StartNew();
    for (var i = 0; i < 50; ++i)
      latest.TryRead(out _).Should().BeFalse("nothing is known yet");

    gate.Set();
    _Await(latest, v => v >= 1);
    gate.Reset();
    for (var i = 0; i < 50; ++i)
      latest.TryRead(out _).Should().BeTrue();

    watch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(5));
    gate.Set();
  }

  [Test]
  [Category("Exception")]
  public void Latest_GivenALookFails_ThenTheLastValueStaysAndTheNextLookCounts() {
    var n = 0;
    var latest = new LatestKnown<int>(() => ++n is 1 or 3 ? throw new IOException("no") : n, TimeSpan.Zero);
    _Await(latest, v => v == 2).Should().Be(2);
    _Await(latest, v => v >= 4).Should().BeGreaterThanOrEqualTo(4);
  }

  [Test]
  [Category("EdgeCase")]
  public void Latest_GivenItIsInvalidatedDuringARefresh_ThenThatRefreshIsNotTheLastWord() {
    using var started = new ManualResetEventSlim();
    using var gate = new ManualResetEventSlim(true);
    var setting = "old";
    var latest = new LatestKnown<string>(() => { var seen = Volatile.Read(ref setting); started.Set(); gate.Wait(); return seen; }, TimeSpan.FromHours(1));
    _Await(latest, v => v == "old");
    gate.Reset();
    started.Reset();
    latest.Invalidate();
    latest.TryRead(out _);
    started.Wait(TimeSpan.FromSeconds(10)).Should().BeTrue();

    Volatile.Write(ref setting, "new"); // changed while the refresh that saw the old one is still running
    latest.Invalidate();
    gate.Set();

    _Await(latest, v => v == "new").Should().Be("new");
  }

  [Test]
  [Category("Exception")]
  public void Metrics_GivenAPublishFails_ThenTheNextOneStillComesAndNoneAfterTheStop() {
    var published = 0;
    using (var loop = new MetricsLoop(() => {
      if (Interlocked.Increment(ref published) == 1)
        throw new IOException("a member is gone");
    }, TimeSpan.FromMilliseconds(10)))
      SpinWait.SpinUntil(() => Volatile.Read(ref published) >= 3, TimeSpan.FromSeconds(10)).Should().BeTrue();

    var atStop = published;
    Thread.Sleep(100);
    published.Should().Be(atStop, "the snapshot is removed after the stop and must not come back");
  }

  [Test]
  [Category("EdgeCase")]
  public void Sightings_GivenAnUnknownSpaceOrAnOlderSighting_ThenTheLastKnownOneStays() {
    var sightings = new MemberSightings();
    var id = Guid.NewGuid();
    var noon = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
    sightings.Last(id).Should().BeNull();

    sightings.Saw(id, noon, 40, 100);
    sightings.Saw(id, noon.AddSeconds(5), 0, 0);
    sightings.Saw(id, noon.AddSeconds(-5), 1, 2);

    sightings.Last(id).Should().Be(new MemberSightings.Sighting(noon.AddSeconds(5), 40, 100));
  }
}
