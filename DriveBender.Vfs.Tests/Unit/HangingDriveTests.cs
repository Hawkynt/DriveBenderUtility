using System.Diagnostics;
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
  [Category("HappyPath")]
  public void Latest_GivenARefreshHangs_ThenReadingAnswersAtOnceWithTheLastValue() {
    using var gate = new ManualResetEventSlim(true);
    var n = 0;
    var latest = new LatestKnown<int>(() => { gate.Wait(); return ++n; }, TimeSpan.Zero);
    latest.Read().Should().Be(1);
    gate.Reset();

    var watch = Stopwatch.StartNew();
    for (var i = 0; i < 50; ++i)
      latest.Read().Should().BeInRange(1, 2);

    watch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(1));
    gate.Set();
  }

  [Test]
  [Category("EdgeCase")]
  public void Latest_GivenItIsInvalidatedDuringARefresh_ThenThatRefreshIsNotTheLastWord() {
    using var started = new ManualResetEventSlim();
    using var gate = new ManualResetEventSlim(true);
    var setting = "old";
    var latest = new LatestKnown<string>(() => { var seen = Volatile.Read(ref setting); started.Set(); gate.Wait(); return seen; }, TimeSpan.FromHours(1));
    latest.Read().Should().Be("old");
    gate.Reset();
    started.Reset();
    latest.Invalidate();
    latest.Read();
    started.Wait(TimeSpan.FromSeconds(10)).Should().BeTrue();

    Volatile.Write(ref setting, "new"); // changed while the refresh that saw the old one is still running
    latest.Invalidate();
    gate.Set();

    var watch = Stopwatch.StartNew();
    while (latest.Read() != "new" && watch.Elapsed < TimeSpan.FromSeconds(10))
      Thread.Sleep(5);

    latest.Read().Should().Be("new");
  }
}
