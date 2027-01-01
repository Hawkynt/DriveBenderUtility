using DivisonM.Vfs.History;
using DivisonM.Vfs.Overview;
using FluentAssertions;
using NUnit.Framework;

namespace DivisonM.Vfs.Tests.Unit.Overview;

/// <summary>FR-UI-FORECAST, on growth recorded into history files the way a mounted pool does it.</summary>
[TestFixture]
[Category("Unit")]
public class FillForecastTests {

  private const long _GB = 1_000_000_000;
  private static readonly DateTimeOffset _now = new(2026, 12, 31, 12, 0, 0, TimeSpan.Zero);
  private static readonly Guid _member = Guid.NewGuid(), _other = Guid.NewGuid();
  private string _directory = "";

  [SetUp]
  public void SetUp() => this._directory = Path.Combine(Path.GetTempPath(), "dbfill-" + Guid.NewGuid().ToString("N"));

  [TearDown]
  public void TearDown() {
    if (Directory.Exists(this._directory))
      Directory.Delete(this._directory, true);
  }

  /// <summary>Records an hourly history; <paramref name="used"/> is given the days since it began.</summary>
  private HistoryAnswer _Record(double days, Func<double, long> used, Func<double, Guid[]>? online = null, Func<double, Guid[]>? offline = null, Func<double, bool>? mounted = null) {
    var history = new SegmentRing(this._directory, HistoryLevel.All.Single(l => l.Step == 3600));
    const long total = 100_000 * _GB;
    var begin = _now.AddDays(-days);
    for (var hour = 0; hour <= days * 24; ++hour) {
      var day = hour / 24.0;
      if (mounted?.Invoke(day) == false)
        continue;

      history.Append(new HistoryFrame(begin.AddHours(hour).ToUnixTimeSeconds(), 1, [
        Reading.Of(HistoryFrame.Pool, HistoryMetric.BytesFree, total - used(day)),
        Reading.Of(HistoryFrame.Pool, HistoryMetric.BytesTotal, total),
        .. (online?.Invoke(day) ?? [_member]).Select(m => Reading.Of(m, HistoryMetric.Online, 1)),
        .. (offline?.Invoke(day) ?? []).Select(m => Reading.Of(m, HistoryMetric.Online, 0)),
      ]), toDisk: false);
    }

    return HistoryReader.Read(this._directory, new(_now.AddDays(-FillForecast.Days - 1).ToUnixTimeSeconds(), _now.ToUnixTimeSeconds(), (FillForecast.Days + 1) * 24));
  }

  private static FillAnswer _Forecast(HistoryAnswer history, long freeGb, int copies = 1, int disks = 1)
    => FillForecast.Of(history, [.. Enumerable.Repeat(new DiskRoom(freeGb * _GB, 100_000 * _GB, 1), disks)], copies, _now);

  private static double _DaysTo(DateTime? date) => (date!.Value - _now.UtcDateTime).TotalDays;

  [Test]
  [Category("HappyPath")]
  public void Forecast_GivenSteadyGrowth_ThenTheDateHasNoRange() {
    var answer = _Forecast(this._Record(60, day => (long)(1000 * _GB + day * 10 * _GB)), freeGb: 600);

    _DaysTo(answer.Full).Should().BeApproximately(60, 0.1);
    _DaysTo(answer.Earliest).Should().BeApproximately(60, 0.1);
    _DaysTo(answer.Latest).Should().BeApproximately(60, 0.1);
    answer.MeasuredDays.Should().Be(28);
  }

  [TestCase(1)]
  [TestCase(5)]
  [TestCase(8)]
  [Category("HappyPath")]
  public void Forecast_GivenGrowthByLeaps_ThenTheMeanGivesTheDateAndTheLatestIsOpen(int firstLeap) {
    // 200 GB on every tenth day, three times within the 28 days
    var answer = _Forecast(this._Record(28, day => 1000 * _GB + 200 * _GB * new[] { 0, 10, 20 }.Count(leap => day > firstLeap + leap - 0.5)), freeGb: 2000);

    _DaysTo(answer.Full).Should().BeApproximately(93.3, 0.1);
    _DaysTo(answer.Earliest).Should().BeApproximately(70, 0.1);
    answer.Latest.Should().BeNull("there were weeks without any growth");
  }

  [Test]
  [Category("EdgeCase")]
  public void Forecast_GivenOneLeapLongAgo_ThenTheRangeStillHoldsTheDate() {
    var answer = _Forecast(this._Record(28, day => 1000 * _GB + (day > 0.5 ? 280 * _GB : 0)), freeGb: 1000);

    _DaysTo(answer.Full).Should().BeApproximately(100, 0.1);
    answer.Earliest.Should().Be(answer.Full);
    answer.Latest.Should().BeNull();
  }

  [Test]
  [Category("EdgeCase")]
  public void Forecast_GivenAShrinkingPool_ThenThereIsNoDate() {
    var answer = _Forecast(this._Record(40, day => (long)(5000 * _GB - day * 10 * _GB)), freeGb: 600);

    answer.Full.Should().BeNull();
    answer.Why.Should().Be(NoForecast.NotGrowing);
  }

  [TestCase(13, NoForecast.TooFewDays)]
  [TestCase(14, NoForecast.None)]
  [Category("Boundary")]
  public void Forecast_GivenFewDays_ThenItNeedsFourteen(int days, NoForecast why)
    => _Forecast(this._Record(days, day => (long)(1000 * _GB + day * 10 * _GB)), freeGb: 600).Why.Should().Be(why);

  [Test]
  [Category("Boundary")]
  public void Forecast_GivenGrowthSoSlowThatItTakesMoreThanFiveYears_ThenThereIsNoDate()
    => _Forecast(this._Record(28, day => (long)(1000 * _GB + day * _GB)), freeGb: 2000).Why.Should().Be(NoForecast.BeyondFiveYears);

  [Test]
  [Category("EdgeCase")]
  public void Forecast_GivenAMemberJoinedAndAnotherWasAway_ThenThoseDaysDoNotCount() {
    // what the new disk already held, and what the missing one took with it, is no growth of the pool
    var history = this._Record(28,
      day => (long)(1000 * _GB + day * 10 * _GB + (day >= 10.5 ? 3000 * _GB : 0) - (day is >= 20.2 and < 21.4 ? 900 * _GB : 0)),
      online: day => day >= 10.5 && day is not (>= 20.2 and < 21.4) ? [_member, _other] : [_member],
      offline: day => day is >= 20.2 and < 21.4 ? [_other] : []);

    var answer = _Forecast(history, freeGb: 600);

    _DaysTo(answer.Full).Should().BeApproximately(60, 0.1);
    answer.MeasuredDays.Should().Be(25, "the day it joined and the two days one was away are left out");
  }

  [Test]
  [Category("EdgeCase")]
  public void Forecast_GivenAPoolMountedOnWorkdaysOnly_ThenTheDaysBetweenCountWithoutGrowth() {
    // it grows by 14 GB on five days a week: 10 GB a day
    var history = this._Record(28, day => (long)(1000 * _GB + (Math.Floor(day / 7) * 5 + Math.Min(day % 7, 5)) * 14 * _GB), mounted: day => day == 0 || day % 7 is > 0 and <= 5);

    var answer = _Forecast(history, freeGb: 600);

    _DaysTo(answer.Full).Should().BeApproximately(60, 0.5);
    answer.MeasuredDays.Should().Be(20);
  }

  [Test]
  [Category("HappyPath")]
  public void Forecast_GivenTwoCopies_ThenTheGrowthOfTheDisksIsHalvedForTheFiles()
    => _DaysTo(_Forecast(this._Record(28, day => (long)(1000 * _GB + day * 20 * _GB)), freeGb: 600, copies: 2, disks: 2).Full).Should().BeApproximately(60, 0.1);

  [Test]
  [Category("EdgeCase")]
  public void Forecast_GivenAFullPool_ThenItIsFullNowHoweverLittleWasMeasured() {
    var answer = _Forecast(this._Record(2, _ => 1000 * _GB), freeGb: 0);

    answer.Full.Should().Be(_now.UtcDateTime);
  }

  [TestCase(2, 1, new long[] { 4000, 1000 }, 1000, TestName = "Room_GivenTwoCopiesOnUnequalDisks_ThenTheSmallerDecides")]
  [TestCase(2, 1, new long[] { 4000, 1000, 1000 }, 2000, TestName = "Room_GivenTwoCopiesAndThreeDisks_ThenTheSmallOnesShareTheSecondCopy")]
  [TestCase(2, 1, new long[] { 1000, 1000, 1000 }, 1500, TestName = "Room_GivenTwoCopiesOnThreeEqualDisks_ThenHalfOfAll")]
  [TestCase(1, 1, new long[] { 4000, 1000 }, 5000, TestName = "Room_GivenOneCopy_ThenAllOfIt")]
  [TestCase(3, 1, new long[] { 4000, 1000 }, 1000, TestName = "Room_GivenFewerDisksThanCopies_ThenTheDisksDecide")]
  [TestCase(2, 2, new long[] { 1000 }, 500, TestName = "Room_GivenTwoCopiesMayShareTheDisk_ThenHalfOfIt")]
  [TestCase(2, 1, new long[0], 0, TestName = "Room_GivenNoDisk_ThenNone")]
  [Category("Boundary")]
  public void Room(int copies, int membersPerDisk, long[] free, long expected)
    => FillForecast.RoomFor([.. free.Select(f => (f * _GB, membersPerDisk))], copies).Should().BeCloseTo(expected * _GB, 1);
}
