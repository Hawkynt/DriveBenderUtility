using DivisonM.Vfs.Analysis;
using DivisonM.Vfs.History;
using FluentAssertions;
using NUnit.Framework;

namespace DivisonM.Vfs.Tests.Unit.Analysis;

/// <summary>What the charts of the analysis show (FR-UI-CHARTS), and where the bottleneck is (FR-UI-BOTTLENECK).</summary>
[TestFixture]
[Category("Unit")]
public class PoolAnalysisTests {

  private static readonly Guid _A = Guid.NewGuid(), _B = Guid.NewGuid(), _C = Guid.NewGuid();

  private static HistorySeries _Series(Guid subject, HistoryMetric metric, params (long Time, float Value)[] points)
    => new(subject, metric, [.. points.Select(p => new HistoryPoint(p.Time, p.Value, p.Value, p.Value, 60))]);

  private static HistorySeries _For(HistorySeries series, long seconds) => series with { Points = [.. series.Points.Select(p => p with { Seconds = seconds })] };

  private static PoolAnalysis _Of(params HistorySeries[] series) => PoolAnalysis.Of(new(60, series), m => m.ToString());

  private static IEnumerable<HistorySeries> _Load(Guid member, float underWay, float heldBack, int points = 3) => [
    _Series(member, HistoryMetric.UnderWay, [.. Enumerable.Range(0, points).Select(i => (i * 60L, underWay))]),
    _Series(member, HistoryMetric.HeldBack, [.. Enumerable.Range(0, points).Select(i => (i * 60L, heldBack))]),
  ];

  private static Bottleneck _Bottleneck(params IEnumerable<HistorySeries>[] loads) => _Of([.. loads.SelectMany(l => l)]).Bottleneck;

  [Test]
  [Category("HappyPath")]
  public void Lines_GivenAMemberSilentForAWhile_ThenItsLineHasAGapAndNoZero() {
    var analysis = _Of(
      _Series(_A, HistoryMetric.Temperature, (0, 30), (60, 31), (120, 32)),
      _Series(_B, HistoryMetric.Temperature, (0, 40), (120, 42)));

    analysis.Times.Should().Equal(0, 60, 120);
    analysis.Subjects[_B][AnalysisLine.Temperature].Mean.Should().Equal(40f, null, 42f);
    analysis.Subjects[HistoryFrame.Pool][AnalysisLine.Temperature].Mean.Should().Equal([40f, 31f, 42f], "the pool shows its hottest disk");
  }

  [Test]
  [Category("EdgeCase")]
  public void Lines_GivenNothingWasMeasuredForAWhile_ThenOneEmptyPointStandsForIt() {
    var analysis = _Of(_Series(HistoryFrame.Pool, HistoryMetric.ReadRate, (0, 1), (60, 2), (180, 3), (6000, 4)));

    analysis.Times.Should().Equal(0, 60, 180, 240, 6000); // one frame late is no gap
    analysis.Subjects[HistoryFrame.Pool][AnalysisLine.ReadRate].Mean.Should().Equal(1f, 2f, 3f, null, 4f);
  }

  [Test]
  [Category("HappyPath")]
  public void Lines_GivenCondensedPoints_ThenTheirExtremesAreKept() {
    var analysis = _Of(new HistorySeries(HistoryFrame.Pool, HistoryMetric.ReadRate, [new(0, 10, 1, 90, 60)]));

    var line = analysis.Subjects[HistoryFrame.Pool][AnalysisLine.ReadRate];
    (line.Lowest![0], line.Highest![0]).Should().Be((1f, 90f));
  }

  [Test]
  [Category("HappyPath")]
  public void ResponseTime_GivenTwoDisks_ThenThePoolsIsThatOfAllOperations() {
    var analysis = _Of(
      _Series(_A, HistoryMetric.UpTo1ms, (0, 90)), _Series(_A, HistoryMetric.UpTo256ms, (0, 0)),
      _Series(_B, HistoryMetric.UpTo1ms, (0, 0)), _Series(_B, HistoryMetric.UpTo256ms, (0, 10)));

    analysis.Subjects[_A][AnalysisLine.Percentile95].Mean.Should().Equal(1f);
    analysis.Subjects[_B][AnalysisLine.Median].Mean.Should().Equal(256f);
    analysis.Subjects[HistoryFrame.Pool][AnalysisLine.Median].Mean.Should().Equal(1f);
    analysis.Subjects[HistoryFrame.Pool][AnalysisLine.Percentile95].Mean.Should().Equal(256f);
  }

  [Test]
  [Category("EdgeCase")]
  public void ResponseTime_GivenASlowDiskThereForASecondOfAMinute_ThenOnlyTheOperationsOfThatSecondCount() {
    var analysis = _Of(
      _Series(_A, HistoryMetric.UpTo1ms, (0, 100)),
      _For(_Series(_B, HistoryMetric.UpTo256ms, (0, 100)), 1));

    analysis.Subjects[HistoryFrame.Pool][AnalysisLine.Percentile95].Mean.Should().Equal([1f], "1 operation of 61 was slow");
    analysis.Subjects[_B][AnalysisLine.Percentile95].Mean.Should().Equal(256f);
  }

  [Test]
  [Category("EdgeCase")]
  public void ResponseTime_GivenADiskNobodyUsed_ThenThereIsNone()
    => _Of(_Series(_A, HistoryMetric.UpTo1ms, (0, 0), (60, 5))).Subjects[_A][AnalysisLine.Median].Mean.Should().Equal(null, 1f);

  [Test]
  [Category("HappyPath")]
  public void Shares_GivenHitsAndSpace_ThenTheyArePercentagesAndUnknownWithoutAny() {
    var analysis = _Of(
      _Series(HistoryFrame.Pool, HistoryMetric.CacheHits, (0, 30), (60, 0)), _Series(HistoryFrame.Pool, HistoryMetric.CacheMisses, (0, 10), (60, 0)),
      _Series(HistoryFrame.Pool, HistoryMetric.BytesFree, (0, 250), (60, 200)), _Series(HistoryFrame.Pool, HistoryMetric.BytesTotal, (0, 1000), (60, 1000)));

    analysis.Subjects[HistoryFrame.Pool][AnalysisLine.CacheHits].Mean.Should().Equal(75f, null);
    analysis.Subjects[HistoryFrame.Pool][AnalysisLine.Fill].Mean.Should().Equal(75f, 80f);
  }

  [Test]
  [Category("HappyPath")]
  public void Bottleneck_GivenOneDiskTenTimesSlower_ThenItIsNamed() {
    var found = _Bottleneck(_Load(_A, 0.2f, 0), _Load(_B, 2, 0), _Load(_C, 0.2f, 0));

    found.Kind.Should().Be(BottleneckKind.Disk);
    found.Members.Should().Equal(_B);
    found.Share.Should().BeApproximately(2 / 2.4, 1e-3);
  }

  [Test]
  [Category("HappyPath")]
  public void Bottleneck_GivenItsLimitHeldItBackForLongerThanItWorked_ThenTheLimitIsNamed() {
    var found = _Bottleneck(_Load(_A, 0.1f, 0), _Load(_B, 0.3f, 3));

    found.Kind.Should().Be(BottleneckKind.Limit);
    found.Members.Should().Equal(_B);
  }

  [TestCase(0.6f, BottleneckKind.Limit)]
  [TestCase(0.4f, BottleneckKind.None)]
  [Category("Boundary")]
  public void Bottleneck_GivenASingleProgramCopyingToALimitedDisk_ThenHalfAnOperationOnAverageIsEnough(float heldBack, BottleneckKind kind)
    => _Bottleneck(_Load(_A, 0.01f, 0), _Load(_B, 0.01f, heldBack)).Kind.Should().Be(kind);

  [Test]
  [Category("EdgeCase")]
  public void Bottleneck_GivenTwoMembersOnOneDisk_ThenTheyCountTogether() {
    var found = PoolAnalysis.Of(new(60, [.. _Load(_A, 1, 0), .. _Load(_B, 1, 0), .. _Load(_C, 1.5f, 0)]), m => m == _C ? "2" : "1").Bottleneck;

    found.Kind.Should().Be(BottleneckKind.Disk);
    found.Members.Should().BeEquivalentTo([_A, _B]);
  }

  [Test]
  [Category("EdgeCase")]
  public void Bottleneck_GivenALimitedMemberBesideABusyOneOnTheSameDisk_ThenItsLimitIsHeldAgainstItsOwnWork() {
    // measured: two copies of every file on one disk, the second member held to 256 KiB/s, each file took as long as the limit says
    var found = PoolAnalysis.Of(new(60, [.. _Load(_A, 0.6f, 0), .. _Load(_B, 0.6f, 1)]), _ => "1").Bottleneck;

    found.Kind.Should().Be(BottleneckKind.Limit);
    found.Members.Should().Equal(_B);
  }

  [Test]
  [Category("EdgeCase")]
  public void Bottleneck_GivenABusierMemberHeldBackMoreBesideALimitedOne_ThenTheLimitThatOutweighsItsWorkIsNamed() {
    var found = PoolAnalysis.Of(new(60, [.. _Load(_A, 3, 2), .. _Load(_B, 0.1f, 1)]), _ => "1").Bottleneck;

    found.Kind.Should().Be(BottleneckKind.Limit);
    found.Members.Should().Equal(_B);
  }

  [Test]
  [Category("EdgeCase")]
  public void Bottleneck_GivenADiskThereForASecondOfEachMinute_ThenItCountsForThatSecond()
    => _Bottleneck(_Load(_A, 8, 0).Select(s => _For(s, 1)), _Load(_B, 2, 0)).Members.Should().Equal(_B);

  [Test]
  [Category("EdgeCase")]
  public void Bottleneck_GivenTwoDisksAlikeOrAnIdlePool_ThenNoneHoldsThePoolBack() {
    _Bottleneck(_Load(_A, 4, 0), _Load(_B, 4, 0)).Kind.Should().Be(BottleneckKind.None);
    _Bottleneck(_Load(_A, 0.1f, 0), _Load(_B, 0, 0)).Kind.Should().Be(BottleneckKind.None);
  }

  [Test]
  [Category("EdgeCase")]
  public void Bottleneck_GivenADiskThatWasThereForAMomentOnly_ThenItCountsForThatMoment()
    => _Bottleneck(_Load(_A, 4, 0, points: 1), _Load(_B, 2, 0, points: 10)).Members.Should().Equal(_B);

  [Test]
  [Category("EdgeCase")]
  public void Bottleneck_GivenAHistoryFromBeforeItWasMeasured_ThenItIsNotKnown()
    => _Of(_Series(_A, HistoryMetric.ReadRate, (0, 5))).Bottleneck.Kind.Should().Be(BottleneckKind.Unknown);
}
