using DivisonM.Mount;
using DivisonM.Vfs.History;
using DivisonM.Vfs.Engine;
using DivisonM.Vfs.Tests.TestSupport;
using FluentAssertions;
using NUnit.Framework;

namespace DivisonM.Vfs.Tests.Unit;

/// <summary>What a mounted pool's statistics become in its history (FR-HISTORY).</summary>
[TestFixture]
[Category("Unit")]
public class HistoryRecorderTests {

  private static readonly Guid _DISK = Guid.NewGuid();
  private static readonly DateTime _NOW = new(2026, 12, 31, 12, 0, 0, DateTimeKind.Utc);

  private static MetricsSnapshot _Snapshot(long read = 0, long hits = 0, long misses = 0, long diskRead = 0, long samples = 0, bool online = true,
    long total = 1000, MemberHealthRow? health = null) => new() {
      PoolId = Guid.NewGuid(), Name = "p", Target = "/mnt", StampUtc = "",
      ReadBytes = read, CacheHits = hits, CacheMisses = misses, BytesFree = 400, BytesTotal = 1000,
      MemberLatencies = [new(_DISK, 2.5, samples)],
      MemberTraffic = [new(_DISK, diskRead, 0)],
      MemberSpace = [new(_DISK, online, online ? 300 : 0, online ? total : 0)],
      MemberHealth = health == null ? [] : [health],
    };

  private static float? _Value(HistoryFrame? frame, HistoryMetric metric, Guid? subject = null) {
    var found = frame!.Readings.Where(r => r.Metric == metric && r.Subject == (subject ?? HistoryFrame.Pool)).ToArray();
    return found.Length == 0 ? null : found.Single().Mean;
  }

  [Test]
  [Category("HappyPath")]
  public void Sample_GivenTwoSnapshots_ThenCountersBecomeRates() {
    var sampler = new MeasurementSampler();
    var first = sampler.Sample(_Snapshot(read: 1000, hits: 10, diskRead: 500), _NOW, TimeSpan.Zero);
    _Value(first, HistoryMetric.ReadRate).Should().BeNull("one reading of a counter is no rate");
    _Value(first, HistoryMetric.BytesFree).Should().Be(400);

    var frame = sampler.Sample(_Snapshot(read: 6000, hits: 60, misses: 5, diskRead: 1500), _NOW.AddSeconds(5), TimeSpan.FromSeconds(5));

    frame!.Time.Should().Be(new DateTimeOffset(_NOW.AddSeconds(5)).ToUnixTimeSeconds());
    _Value(frame, HistoryMetric.ReadRate).Should().Be(1000);
    _Value(frame, HistoryMetric.CacheHits).Should().Be(10);
    _Value(frame, HistoryMetric.CacheMisses).Should().Be(1);
    _Value(frame, HistoryMetric.ReadRate, _DISK).Should().Be(200);
  }

  [Test]
  [Category("HappyPath")]
  public void Sample_GivenTheCopiesWereCounted_ThenTheShortFilesAreKept() {
    var sampler = new MeasurementSampler();
    _Value(sampler.Sample(_Snapshot(), _NOW, TimeSpan.Zero), HistoryMetric.ShortFiles).Should().BeNull("nobody counted yet, which is not none");

    var frame = sampler.Sample(_Snapshot() with { ShortFiles = 3, ShortBytes = 4096 }, _NOW.AddSeconds(5), TimeSpan.FromSeconds(5));

    _Value(frame, HistoryMetric.ShortFiles).Should().Be(3);
    _Value(frame, HistoryMetric.ShortBytes).Should().Be(4096);
  }

  [Test]
  [Category("EdgeCase")]
  public void Sample_GivenLessThanFiveSeconds_ThenThereIsNoFrame() {
    var sampler = new MeasurementSampler();
    sampler.Sample(_Snapshot(), _NOW, TimeSpan.Zero);

    sampler.Sample(_Snapshot(), _NOW.AddSeconds(3), TimeSpan.FromSeconds(3)).Should().BeNull();
  }

  [Test]
  [Category("EdgeCase")]
  public void Sample_GivenACounterStartedOver_ThenTheRateIsNotNegative() {
    var sampler = new MeasurementSampler();
    sampler.Sample(_Snapshot(hits: 1000), _NOW, TimeSpan.Zero);

    _Value(sampler.Sample(_Snapshot(hits: 50), _NOW, TimeSpan.FromSeconds(5)), HistoryMetric.CacheHits).Should().Be(10);
  }

  [Test]
  [Category("EdgeCase")]
  public void Sample_GivenAnUnreachableMember_ThenOnlyThatIsSaid() {
    var sampler = new MeasurementSampler();
    sampler.Sample(_Snapshot(), _NOW, TimeSpan.Zero);

    var frame = sampler.Sample(_Snapshot(online: false), _NOW, TimeSpan.FromSeconds(5))!;

    frame.Readings.Where(r => r.Subject == _DISK).Should().Equal(Reading.Of(_DISK, HistoryMetric.Online, 0));
  }

  [Test]
  [Category("EdgeCase")]
  public void Sample_GivenARemoteThatReportsNoSpace_ThenItsSpaceIsLeftOut() {
    var frame = new MeasurementSampler().Sample(_Snapshot(total: 0), _NOW, TimeSpan.Zero);

    _Value(frame, HistoryMetric.Online, _DISK).Should().Be(1);
    _Value(frame, HistoryMetric.BytesFree, _DISK).Should().BeNull();
  }

  [Test]
  [Category("HappyPath")]
  public void Sample_GivenOperationsOnTwoMembers_ThenEachHasItsRateAndThePoolTheirSum() {
    var other = Guid.NewGuid();
    MetricsSnapshot Used(long disk, long second) => _Snapshot() with {
      MemberLatencies = [new(_DISK, 2.5, disk), new(other, 1, second)],
      MemberSpace = [new(_DISK, true, 300, 1000), new(other, true, 300, 1000)],
    };
    var sampler = new MeasurementSampler();
    var first = sampler.Sample(Used(100, 7), _NOW, TimeSpan.Zero);
    _Value(first, HistoryMetric.Operations, _DISK).Should().BeNull("one reading of a counter is no rate");
    _Value(first, HistoryMetric.Operations).Should().BeNull();

    var frame = sampler.Sample(Used(150, 7), _NOW.AddSeconds(5), TimeSpan.FromSeconds(5));

    _Value(frame, HistoryMetric.Operations, _DISK).Should().Be(10);
    _Value(frame, HistoryMetric.Operations, other).Should().Be(0, "a member nobody used did nothing, which is known");
    _Value(frame, HistoryMetric.Operations).Should().Be(10);
  }

  [Test]
  [Category("HappyPath")]
  public void Sample_GivenLoadOnAMember_ThenItsClassesAreRatesAndItsTimesAverages() {
    static long[] Classes(long upTo1ms) => [.. Enumerable.Range(0, LatencyClasses.Count).Select(i => i == 3 ? upTo1ms : 0)];
    var sampler = new MeasurementSampler();
    var first = sampler.Sample(_Snapshot() with { MemberLoad = [new(_DISK, Classes(100), 1000, 0)] }, _NOW, TimeSpan.Zero);
    _Value(first, HistoryMetric.UnderWay, _DISK).Should().BeNull();

    var frame = sampler.Sample(_Snapshot() with { MemberLoad = [new(_DISK, Classes(150), 11_000, 2500)] }, _NOW.AddSeconds(5), TimeSpan.FromSeconds(5));

    _Value(frame, HistoryMetric.UpTo1ms, _DISK).Should().Be(10);
    _Value(frame, HistoryMetric.UpTo2ms, _DISK).Should().Be(0, "without the zeros an hour could not be averaged");
    _Value(frame, HistoryMetric.UnderWay, _DISK).Should().Be(2);
    _Value(frame, HistoryMetric.HeldBack, _DISK).Should().Be(0.5f);
  }

  [Test]
  [Category("EdgeCase")]
  public void Sample_GivenAMemberNobodyUsed_ThenItsOldResponseTimeIsNotRepeated() {
    var sampler = new MeasurementSampler();
    sampler.Sample(_Snapshot(samples: 3), _NOW, TimeSpan.Zero);

    _Value(sampler.Sample(_Snapshot(samples: 3), _NOW, TimeSpan.FromSeconds(5)), HistoryMetric.LatencyMs, _DISK).Should().BeNull();
    _Value(sampler.Sample(_Snapshot(samples: 4), _NOW, TimeSpan.FromSeconds(10)), HistoryMetric.LatencyMs, _DISK).Should().Be(2.5f);
  }

  [Test]
  [Category("HappyPath")]
  public void Sample_GivenSmartValues_ThenKnownOnesAreKeptAndUnknownOnesLeftOut() {
    var health = new MemberHealthRow(_DISK, "Healthy", null, 38, null, null, 2, 0, null, 100, "X");
    var frame = new MeasurementSampler().Sample(_Snapshot(health: health), _NOW, TimeSpan.Zero);

    _Value(frame, HistoryMetric.Temperature, _DISK).Should().Be(38);
    _Value(frame, HistoryMetric.ReallocatedSectors, _DISK).Should().Be(2);
    _Value(frame, HistoryMetric.PendingSectors, _DISK).Should().Be(0);
    _Value(frame, HistoryMetric.WearUsedPercent, _DISK).Should().BeNull();
  }

  [Test]
  [Category("Exception")]
  public void Record_GivenAFolderThatCannotBeWritten_ThenNothingIsThrownAndItIsRetried() {
    var root = Path.Combine(Path.GetTempPath(), "dbrecorder-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(root);
    try {
      File.WriteAllText(Path.Combine(root, "history"), "in the way");
      var time = new ManualTime();
      var recorder = new HistoryRecorder(root, time);
      var snapshot = _Snapshot();
      recorder.Record(snapshot);

      File.Delete(Path.Combine(root, "history"));
      time.Advance(TimeSpan.FromSeconds(5));
      recorder.Record(snapshot);

      Directory.GetFiles(PoolHistory.DirectoryOf(root, snapshot.PoolId)).Should().ContainSingle();
    } finally {
      Directory.Delete(root, true);
    }
  }

  [Test]
  [Category("HappyPath")]
  public void Traffic_GivenReadsAndWrites_ThenTheMemberCountsItsBytes() {
    var measured = new MeasuredVolumeIO(new FakeVolumeIO(Guid.NewGuid(), "d", "PHYS-1"));
    using (var stream = measured.OpenWrite("a.bin", false, true)) {
      stream.Write(new byte[100], 0, 100);
      stream.Write(new byte[20].AsSpan());
    }

    using (var stream = measured.OpenRead("a.bin", false)) {
      stream.Read(new byte[200], 0, 70).Should().Be(70);
      stream.Read(new byte[200].AsSpan()).Should().Be(50, "only what was there counts, not what was asked for");
    }

    measured.BytesWritten.Should().Be(120);
    measured.BytesRead.Should().Be(120);
  }

  private static HistoryQuery _Parse(string query) => HistoryRequest.Parse(System.Web.HttpUtility.ParseQueryString(query), new(_NOW));

  [Test]
  [Category("HappyPath")]
  public void Request_GivenParameters_ThenTheyAreUnderstood() {
    var day = _Parse("");
    (day.To - day.From).Should().Be(86400);
    day.Metrics.Should().BeNull();
    day.Subject.Should().BeNull();

    var query = _Parse($"from=2026-12-31T10:00:00Z&to=1798714800&points=50&metric=readRate, temperature&member={_DISK}");
    query.From.Should().Be(1798711200);
    query.To.Should().Be(1798714800);
    query.Points.Should().Be(50);
    query.Metrics.Should().Equal(HistoryMetric.ReadRate, HistoryMetric.Temperature);
    query.Subject.Should().Be(_DISK);
    _Parse("member=pool").Subject.Should().Be(HistoryFrame.Pool);
  }

  [TestCase(1_700_000_000L, 1_700_000_000L)]
  [TestCase(1_798_714_790L, 1_798_714_200L)] // begun ten seconds ago: ten minutes are shown
  [TestCase(null, 1_798_714_200L)]
  [Category("Boundary")]
  public void Request_GivenFromFirst_ThenItBeginsWithTheHistory(long? first, long from)
    => HistoryRequest.Parse(System.Web.HttpUtility.ParseQueryString("from=first&to=1798714800"), new(_NOW), () => first).From.Should().Be(from);

  [TestCase("from=yesterday")]
  [TestCase("from=20&to=10")]
  [TestCase("to=99999999999999999")]
  [TestCase("points=0")]
  [TestCase("points=5001")]
  [TestCase("metric=speed")]
  [TestCase("metric=1")]
  [TestCase("member=disk1")]
  [Category("Exception")]
  public void Request_GivenNonsense_ThenItIsRefused(string query)
    => FluentActions.Invoking(() => _Parse(query)).Should().Throw<ManifestException>();

  private sealed class ManualTime : TimeProvider {
    private DateTimeOffset _now = new(_NOW);
    public void Advance(TimeSpan by) => this._now += by;
    public override DateTimeOffset GetUtcNow() => this._now;
    public override long GetTimestamp() => this._now.Ticks;
    public override long TimestampFrequency => TimeSpan.TicksPerSecond;
  }

}
