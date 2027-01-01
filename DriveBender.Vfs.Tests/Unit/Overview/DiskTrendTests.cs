using DivisonM.Vfs.History;
using DivisonM.Vfs.Overview;
using FluentAssertions;
using NUnit.Framework;

namespace DivisonM.Vfs.Tests.Unit.Overview;

/// <summary>FR-UI-TREND: whether a disk gets worse, which is not the same as how it is.</summary>
[TestFixture]
[Category("Unit")]
public class DiskTrendTests {

  private static readonly DateTimeOffset _now = new(2026, 12, 31, 12, 0, 0, TimeSpan.Zero);

  /// <param name="value">By the days before now.</param>
  private static HistorySeries _Series(HistoryMetric metric, double days, Func<double, double> value, long seconds = 3600) => new(Guid.NewGuid(), metric, [..
    Enumerable.Range(0, (int)(days * 24)).Select(hour => days - hour / 24.0).Select(ago => {
      var v = (float)value(ago);
      return new HistoryPoint(_now.AddDays(-ago).ToUnixTimeSeconds(), v, v, v, seconds);
    })]);

  private static TrendAnswer _Trend(params HistorySeries[] series) => DiskTrend.Of(series, _now);

  [Test]
  [Category("HappyPath")]
  public void Trend_GivenSectorsReallocatedLongAgo_ThenItDoesNotGetWorse() {
    var trend = _Trend(_Series(HistoryMetric.ReallocatedSectors, 90, _ => 8));

    trend.GetsWorse.Should().BeFalse();
    trend.Known.Should().BeTrue();
  }

  [TestCase(HistoryMetric.ReallocatedSectors, 8, 9)]
  [TestCase(HistoryMetric.PendingSectors, 0, 1)]
  [TestCase(HistoryMetric.MediaErrors, 2, 40)]
  [TestCase(HistoryMetric.SparePercent, 100, 99)]
  [Category("HappyPath")]
  public void Trend_GivenAValueGotWorseThisMonth_ThenItSaysWhichAndFromWhatToWhat(HistoryMetric metric, double from, double to)
    => _Trend(_Series(metric, 90, ago => ago > 12 ? from : to)).Reasons.Should().Equal(new TrendReason(metric, from, to));

  [Test]
  [Category("Boundary")]
  public void Trend_GivenItGotWorseMoreThanAMonthAgo_ThenItNoLongerDoes()
    => _Trend(_Series(HistoryMetric.ReallocatedSectors, 90, ago => ago > 31 ? 0 : 8)).GetsWorse.Should().BeFalse();

  [TestCase(HistoryMetric.UpTo8ms, 1, false)]
  [TestCase(HistoryMetric.UpTo16ms, 1, true)]
  [TestCase(HistoryMetric.UpTo16ms, 0.001, false)] // 600 operations in a week say nothing
  [Category("Boundary")]
  public void Trend_GivenASlowerWeek_ThenTwoClassesAndAThousandOperationsCount(HistoryMetric slower, double perSecond, bool worse) {
    var trend = _Trend(
      _Series(HistoryMetric.UpTo4ms, 40, ago => ago >= 7 ? 1 : 0),
      _Series(slower, 40, ago => ago >= 7 ? 0 : perSecond));

    trend.Reasons.Should().Equal(worse ? [new TrendReason(HistoryMetric.LatencyMs, 4, 16)] : []);
    trend.Known.Should().BeFalse("its health was not read");
  }

  [TestCase(60, false)] // 168 hours with 60 operations each look like 168 * 3600 of them
  [TestCase(3600, true)]
  [Category("EdgeCase")]
  public void Trend_GivenADiskMeasuredForAPartOfEachHour_ThenOnlyItsOwnOperationsCount(long seconds, bool worse)
    => _Trend(
      _Series(HistoryMetric.UpTo4ms, 40, ago => ago >= 7 ? 0.05 : 0, seconds),
      _Series(HistoryMetric.UpTo64ms, 40, ago => ago >= 7 ? 0 : 0.05, seconds)).GetsWorse.Should().Be(worse);

  [TestCase(4.9, false)]
  [TestCase(5, true)]
  [Category("Boundary")]
  public void Trend_GivenAWarmerWeek_ThenFiveDegreesCount(double warmer, bool worse)
    => _Trend(_Series(HistoryMetric.Temperature, 60, ago => ago >= 7 ? 35 : 35 + warmer)).GetsWorse.Should().Be(worse);

  [Test]
  [Category("EdgeCase")]
  public void Trend_GivenADiskAddedDaysAgo_ThenItsWarmingUpIsNoTrend()
    => _Trend(_Series(HistoryMetric.Temperature, 9, ago => ago >= 7 ? 20 : 40)).GetsWorse.Should().BeFalse("two days are too few to compare with");

  [Test]
  [Category("EdgeCase")]
  public void Trend_GivenNothingCouldBeRead_ThenItIsNotKnown() {
    _Trend().Known.Should().BeFalse();
    _Trend(_Series(HistoryMetric.Online, 90, _ => 1)).Known.Should().BeFalse("being reachable says nothing about its health");
  }

  [Test]
  [Category("HappyPath")]
  public void Wear_GivenItsPace_ThenTheDateItIsSpent() {
    // 10% in 90 days, 80% used: 180 days to go
    var trend = _Trend(_Series(HistoryMetric.WearUsedPercent, 90, ago => 80 - ago / 9));

    (trend.WornOut!.Value - _now.UtcDateTime).TotalDays.Should().BeApproximately(180, 1);
    trend.GetsWorse.Should().BeFalse("wear is expected; it is answered with a date");
  }

  [TestCase(90, 0)]
  [TestCase(10, 0.1)]
  [Category("EdgeCase")]
  public void Wear_GivenNoPaceOrTooFewDays_ThenNoDate(int days, double perDay)
    => _Trend(_Series(HistoryMetric.WearUsedPercent, days, ago => 50 - ago * perDay)).WornOut.Should().BeNull();
}
