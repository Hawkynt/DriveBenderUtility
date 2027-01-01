using System.Diagnostics;
using DivisonM.Vfs.History;
using FluentAssertions;
using NUnit.Framework;

namespace DivisonM.Vfs.Tests.Unit;

/// <summary>The measurement history of a pool (FR-HISTORY, SAFE-HISTORY).</summary>
[TestFixture]
[Category("Unit")]
public class PoolHistoryTests {

  private const long _START = 1_800_000_000; // a full hour, so buckets begin where the tests do
  private static readonly Guid _DISK = Guid.Parse("11111111-2222-3333-4444-555555555555");

  private string _directory = "";

  [SetUp]
  public void CreateFolder() => this._directory = Path.Combine(Path.GetTempPath(), "dbhistory-" + Guid.NewGuid().ToString("N"));

  [TearDown]
  public void RemoveFolder() {
    if (Directory.Exists(this._directory))
      Directory.Delete(this._directory, true);
  }

  private static HistoryFrame _Frame(long time, double value, HistoryMetric metric = HistoryMetric.ReadRate)
    => new(time, 1, [Reading.Of(HistoryFrame.Pool, metric, value)]);

  private HistoryAnswer _Read(long from, long to, int points = HistoryQuery.MaxPoints)
    => HistoryReader.Read(this._directory, new(from, to, points));

  private string[] _Files(string level) => [.. Directory.GetFiles(this._directory, $"*.{level}.hist").Order(StringComparer.Ordinal)];

  private static readonly HistoryLevel[] _SMALL = [new("5s", 5, 10, 3, 1 << 20), new("1m", 60, 10, 3, 1 << 20)];

  [Test]
  [Category("HappyPath")]
  public void Read_GivenFramesWritten_ThenTheyComeBackExactly() {
    var history = new PoolHistory(this._directory);
    history.Append(new(_START, 1, [
      Reading.Of(HistoryFrame.Pool, HistoryMetric.WriteRate, 1234.5),
      Reading.Of(_DISK, HistoryMetric.Temperature, 41),
      Reading.Of(_DISK, HistoryMetric.LatencyMs, 0.25),
    ]));

    var answer = this._Read(_START - 10, _START + 10);

    answer.Step.Should().Be(5);
    answer.Series.Should().HaveCount(3);
    answer.Series.Single(s => s.Metric == HistoryMetric.WriteRate).Subject.Should().Be(HistoryFrame.Pool);
    answer.Series.Single(s => s.Metric == HistoryMetric.WriteRate).Points.Should().Equal(new HistoryPoint(_START, 1234.5f, 1234.5f, 1234.5f, 5));
    answer.Series.Single(s => s.Metric == HistoryMetric.Temperature).Subject.Should().Be(_DISK);
    answer.Series.Single(s => s.Metric == HistoryMetric.LatencyMs).Points.Single().Mean.Should().Be(0.25f);
  }

  [Test]
  [Category("HappyPath")]
  public void Condense_GivenAMinute_ThenItHasTheMeanAndKeepsThePeak() {
    var condenser = new Condenser(60);
    for (var i = 0; i < 12; ++i)
      condenser.Add(_Frame(_START + i * 5, i == 7 ? 1200 : 0)).Should().BeNull("the minute is not over");

    var minute = condenser.Add(_Frame(_START + 60, 5));

    minute!.Time.Should().Be(_START);
    minute.Samples.Should().Be(12);
    minute.Readings.Should().Equal(new Reading(HistoryFrame.Pool, HistoryMetric.ReadRate, 100, 0, 1200));
  }

  [Test]
  [Category("EdgeCase")]
  public void Condense_GivenAResponseTimeClass_ThenItsExtremesAreNotKept() {
    var condenser = new Condenser(60);
    condenser.Add(_Frame(_START, 0, HistoryMetric.UpTo1ms));
    condenser.Add(_Frame(_START + 5, 10, HistoryMetric.UpTo1ms));

    condenser.Add(_Frame(_START + 60, 0))!.Readings.Should().Equal(Reading.Of(HistoryFrame.Pool, HistoryMetric.UpTo1ms, 5));
  }

  [Test]
  [Category("HappyPath")]
  public void FirstTime_GivenTheFineLevelHasDroppedItsOldest_ThenTheCoarserOneTellsIt() {
    HistoryReader.FirstTime(this._directory, _SMALL).Should().BeNull();
    var history = new PoolHistory(this._directory, _SMALL);
    for (var i = 0; i < 100; ++i)
      history.Append(_Frame(_START + 5 * i, i));

    HistoryReader.FirstTime(this._directory, _SMALL).Should().Be(_START);
  }

  [Test]
  [Category("EdgeCase")]
  public void Condense_GivenUnevenMinutes_ThenEachCountsByItsSamples() {
    var condenser = new Condenser(3600);
    condenser.Add(new(_START, 12, [new(HistoryFrame.Pool, HistoryMetric.ReadRate, 10, 1, 20)]));
    condenser.Add(new(_START + 60, 4, [new(HistoryFrame.Pool, HistoryMetric.ReadRate, 50, 40, 90)]));

    condenser.Add(_Frame(_START + 3600, 0))!.Readings.Single().Should().Be(new Reading(HistoryFrame.Pool, HistoryMetric.ReadRate, 20, 1, 90));
  }

  [Test]
  [Category("EdgeCase")]
  public void Condense_GivenAMetricMissingForAWhile_ThenItsMeanIsNotPulledDown() {
    var condenser = new Condenser(60);
    condenser.Add(_Frame(_START, 40, HistoryMetric.Temperature));
    condenser.Add(new(_START + 5, 1, []));

    condenser.Add(_Frame(_START + 60, 0))!.Readings.Single().Mean.Should().Be(40);
  }

  [Test]
  [Category("EdgeCase")]
  public void Read_GivenAMemberThereForAPartOfTheTime_ThenEveryLevelKnowsForHowLong() {
    HistoryLevel[] levels = [.. _SMALL, new("1h", 3600, 10, 3, 1 << 20)];
    var history = new PoolHistory(this._directory, levels);
    for (var i = 0; i < 1440; ++i) // two hours; the disk is there for 90 s of the first, in two different minutes
      history.Append(new(_START + 5 * i, 1, i is < 12 or >= 24 and < 30
        ? [Reading.Of(HistoryFrame.Pool, HistoryMetric.ReadRate, 1), Reading.Of(_DISK, HistoryMetric.ReadRate, i < 12 ? 10 : 40)]
        : [Reading.Of(HistoryFrame.Pool, HistoryMetric.ReadRate, 1)]));

    var answer = HistoryReader.Read(this._directory, new(_START, _START + 3599, 1), levels);

    answer.Series.Single(s => s.Subject == _DISK).Points.Should().Equal(new HistoryPoint(_START, 20, 10, 40, 90));
    answer.Series.Single(s => s.Subject == HistoryFrame.Pool).Points.Should().Equal(new HistoryPoint(_START, 1, 1, 1, 3600));
  }

  [Test]
  [Category("HappyPath")]
  public void Append_GivenMoreThanTheRingHolds_ThenTheOldestGoesAndTheCondensedLevelStillReachesBack() {
    var history = new PoolHistory(this._directory, _SMALL);
    for (var i = 0; i < 240; ++i)
      history.Append(_Frame(_START + i * 5, i));

    this._Files("5s").Should().HaveCount(3, "the ring holds three segments");
    var answer = HistoryReader.Read(this._directory, new(_START, _START + 1200, HistoryQuery.MaxPoints), _SMALL);

    var points = answer.Series.Single().Points;
    points[0].Time.Should().Be(_START, "the minutes reach back further than the 5 s level");
    points[^1].Highest.Should().Be(239);
  }

  [Test]
  [Category("EdgeCase")]
  public void Append_GivenHugeFrames_ThenALevelNeverExceedsItsByteLimit() {
    const int limit = 60_000;
    var history = new PoolHistory(this._directory, [new("5s", 5, 1000, 3, limit)]);
    var readings = Enumerable.Range(0, 50).Select(_ => Reading.Of(Guid.NewGuid(), HistoryMetric.BytesFree, 1)).ToArray();
    for (var i = 0; i < 300; ++i)
      history.Append(new(_START + i * 5, 1, readings));

    this._Files("5s").Sum(f => new FileInfo(f).Length).Should().BeInRange(limit / 3, limit);
  }

  [Test]
  [Category("Exception")]
  public void Append_GivenATornEndAfterACrash_ThenNothingBeforeItIsLostAndWritingGoesOn([Values(1, 7, 20)] int missing) {
    var history = new PoolHistory(this._directory);
    for (var i = 0; i < 5; ++i)
      history.Append(_Frame(_START + i * 5, i));
    using (var file = File.OpenWrite(this._Files("5s").Single()))
      file.SetLength(file.Length - missing);

    new PoolHistory(this._directory).Append(_Frame(_START + 25, 5));

    this._Read(_START, _START + 60).Series.Single().Points.Select(p => p.Mean).Should().Equal(0, 1, 2, 3, 5);
    this._Files("5s").Should().ContainSingle("the torn end is cut off, the segment goes on");
  }

  [Test]
  [Category("Exception")]
  public void Append_GivenAZeroFilledEndAfterAPowerCut_ThenItIsCutOff() {
    new PoolHistory(this._directory).Append(_Frame(_START, 1));
    using (var file = new FileStream(this._Files("5s").Single(), FileMode.Append))
      file.Write(new byte[4096]);

    new PoolHistory(this._directory).Append(_Frame(_START + 5, 2));

    this._Read(_START, _START + 60).Series.Single().Points.Select(p => p.Mean).Should().Equal(1, 2);
  }

  [Test]
  [Category("Exception")]
  public void Read_GivenOneDamagedFrame_ThenOnlyThatFrameIsMissing() {
    var history = new PoolHistory(this._directory);
    for (var i = 0; i < 5; ++i)
      history.Append(_Frame(_START + i * 5, i));

    var file = this._Files("5s").Single();
    var bytes = File.ReadAllBytes(file);
    var frame = (bytes.Length - SegmentRing.HeaderLength) / 5;
    bytes[SegmentRing.HeaderLength + 2 * frame + frame - 3] ^= 0x40;
    File.WriteAllBytes(file, bytes);

    this._Read(_START, _START + 60).Series.Single().Points.Select(p => p.Mean).Should().Equal(0, 1, 3, 4);
    new PoolHistory(this._directory).Append(_Frame(_START + 25, 5));
    this._Read(_START, _START + 60).Series.Single().Points.Select(p => p.Mean).Should().Equal(0, 1, 3, 4, 5);
  }

  [Test]
  [Category("Exception")]
  public void Append_GivenARestartInTheMiddleOfAMinute_ThenThatMinuteIsWhole() {
    var history = new PoolHistory(this._directory);
    for (var i = 0; i < 7; ++i)
      history.Append(_Frame(_START + i * 5, i));

    history = new(this._directory); // no goodbye: the first process was killed
    for (var i = 7; i < 13; ++i)
      history.Append(_Frame(_START + i * 5, i));

    var minutes = SegmentRing.ReadAll(this._directory, HistoryLevel.All[1]).ToArray();
    minutes.Should().ContainSingle();
    minutes[0].Samples.Should().Be(12);
    minutes[0].Readings.Single().Should().Be(new Reading(HistoryFrame.Pool, HistoryMetric.ReadRate, 5.5f, 0, 11));
  }

  [Test]
  [Category("Exception")]
  public void Append_GivenManyRestarts_ThenTheCondensedLevelsAreTheSameAsWithoutAny() {
    var other = this._directory + "-steady";
    try {
      var steady = new PoolHistory(other);
      for (var i = 0; i < 2000; ++i) {
        steady.Append(_Frame(_START + i * 5, i % 97));
        new PoolHistory(this._directory).Append(_Frame(_START + i * 5, i % 97)); // a new process for every frame
      }

      foreach (var level in HistoryLevel.All)
        SegmentRing.ReadAll(this._directory, level).Should().BeEquivalentTo(SegmentRing.ReadAll(other, level), o => o.WithStrictOrdering(), level.Name);
    } finally {
      Directory.Delete(other, true);
    }
  }

  [Test]
  [Category("EdgeCase")]
  public void Append_GivenTheClockWasFarAhead_ThenNoHistoryIsLostWhenItIsSetRight() {
    var history = new PoolHistory(this._directory);
    for (var i = 0; i < 24; ++i)
      history.Append(_Frame(_START + i * 5, 1));
    for (var i = 0; i < 24; ++i)
      history.Append(_Frame(_START + 2_000_000_000 + i * 5, 2));
    for (var i = 24; i < 48; ++i)
      history.Append(_Frame(_START + i * 5, 3));

    var points = this._Read(_START, _START + 240).Series.Single().Points;
    points.Should().HaveCount(48);
    points.Should().BeInAscendingOrder(p => p.Time);

    points = HistoryReader.Read(this._directory, new(_START, _START + 239, 4)).Series.Single().Points;
    points.Select(p => p.Mean).Should().Equal(1, 1, 3, 3);
  }

  [Test]
  [Category("EdgeCase")]
  public void Append_GivenTheSegmentWasDeletedMeanwhile_ThenWritingGoesOn() {
    var history = new PoolHistory(this._directory);
    history.Append(_Frame(_START, 1));
    Directory.Delete(this._directory, true);

    history.Append(_Frame(_START + 5, 2));

    this._Read(_START, _START + 60).Series.Single().Points.Single().Mean.Should().Be(2);
  }

  [Test]
  [Category("EdgeCase")]
  public void Append_GivenASegmentOfALaterVersion_ThenItIsLeftAloneAndSkipped() {
    new PoolHistory(this._directory).Append(_Frame(_START, 1));
    var file = this._Files("5s").Single();
    var bytes = File.ReadAllBytes(file);
    bytes[6] = 99;
    File.WriteAllBytes(file, bytes);

    new PoolHistory(this._directory).Append(_Frame(_START + 5, 2));

    File.ReadAllBytes(file).Should().Equal(bytes);
    this._Read(_START, _START + 60).Series.Single().Points.Single().Mean.Should().Be(2);
  }

  [Test]
  [Category("HappyPath")]
  public void Read_GivenALongRange_ThenItIsCondensedToThePointsAskedForAndStaysCurrent() {
    var history = new PoolHistory(this._directory);
    const int frames = 3 * 720 + 7; // three hours and 35 s: the last part is in no condensed level yet
    for (var i = 0; i < frames; ++i)
      history.Append(_Frame(_START + i * 5, i));

    var answer = this._Read(_START, _START + frames * 5, 100);

    var points = answer.Series.Single().Points;
    answer.Step.Should().Be(120);
    points.Should().HaveCountLessThanOrEqualTo(101);
    points[0].Lowest.Should().Be(0);
    points[^1].Highest.Should().Be(frames - 1, "the minute under way comes from the 5 s level");
    points.Sum(p => (double)p.Mean).Should().BeGreaterThan(0);
  }

  [Test]
  [Category("EdgeCase")]
  public void Read_GivenAFilter_ThenOnlyThoseSeriesAreAnswered() {
    new PoolHistory(this._directory).Append(new(_START, 1, [
      Reading.Of(HistoryFrame.Pool, HistoryMetric.ReadRate, 1),
      Reading.Of(_DISK, HistoryMetric.ReadRate, 2),
      Reading.Of(_DISK, HistoryMetric.Temperature, 3),
    ]));

    var answer = HistoryReader.Read(this._directory, new(_START, _START + 5, 10) { Metrics = [HistoryMetric.ReadRate], Subject = _DISK });

    answer.Series.Single().Points.Single().Mean.Should().Be(2);
  }

  [Test]
  [Category("EdgeCase")]
  public void Read_GivenNoHistory_ThenTheAnswerIsEmpty() => this._Read(0, _START).Series.Should().BeEmpty();

  [Test]
  [Category("HappyPath")]
  public void Append_GivenAFourMemberPool_ThenSizeAndTimeStayWithinTheRequirement() {
    var members = Enumerable.Range(0, 4).Select(_ => Guid.NewGuid()).ToArray();
    var random = new Random(1);
    HistoryMetric[] moving = [HistoryMetric.ReadRate, HistoryMetric.WriteRate, HistoryMetric.LatencyMs, HistoryMetric.BytesFree, HistoryMetric.Operations];
    HistoryMetric[] still = [HistoryMetric.BytesTotal, HistoryMetric.Online, HistoryMetric.Temperature, HistoryMetric.ReallocatedSectors, HistoryMetric.PendingSectors];
    HistoryMetric[] load = [HistoryMetric.UnderWay, HistoryMetric.HeldBack, .. Enumerable.Range(0, LatencyClasses.Count).Select(LatencyClasses.MetricOf)];
    var history = new PoolHistory(this._directory);
    const int frames = 4320; // one whole segment, six hours; the levels are extrapolated from it
    var watch = Stopwatch.StartNew();
    for (var i = 0; i < frames; ++i)
      history.Append(new(_START + i * 5, 1, [
        .. members.Prepend(HistoryFrame.Pool).SelectMany(m => moving.Select(k => Reading.Of(m, k, random.Next()))),
        .. members.SelectMany(m => load.Select(k => Reading.Of(m, k, random.Next()))),
        .. members.SelectMany(m => still.Select(k => Reading.Of(m, k, 7))),
      ]));
    watch.Stop();

    var perFrame = watch.Elapsed.TotalMilliseconds / frames;
    var sizes = HistoryLevel.All.ToDictionary(l => l.Name, l => this._Files(l.Name).Sum(f => new FileInfo(f).Length));
    var query = Stopwatch.StartNew();
    HistoryReader.Read(this._directory, new(_START, _START + frames * 5, 600)).Series.Should().NotBeEmpty();
    HistoryReader.Read(this._directory, new(_START + frames * 5 - 3600, _START + frames * 5, 720)).Series.Should().NotBeEmpty();
    TestContext.Out.WriteLine($"{perFrame:F3} ms per frame; {string.Join(", ", sizes.Select(s => $"{s.Key} {s.Value:N0} bytes"))}; both queries {query.ElapsedMilliseconds} ms");

    perFrame.Should().BeLessThan(50, "1% of the 5 seconds between two frames");
    var whole = HistoryLevel.All.Sum(l => (double)sizes[l.Name] / (frames * 5 / l.Step) * l.FramesPerSegment * l.Segments);
    whole.Should().BeLessThan(130_000_000, "all levels full");
  }

}
