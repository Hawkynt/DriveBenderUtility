using DivisonM.Vfs.Alarms;
using DivisonM.Vfs.Engine;
using DivisonM.Vfs.History;
using DivisonM.Vfs.Overview;
using FluentAssertions;
using NUnit.Framework;

namespace DivisonM.Vfs.Tests.Unit.Alarms;

/// <summary>When each alarm of the table in FR-UI-ALARMS begins and ends.</summary>
[TestFixture]
[Category("Unit")]
public class AlarmJudgeTests {

  private static readonly DateTime _start = new(2027, 1, 1, 12, 0, 0, DateTimeKind.Utc);
  private static readonly Guid _disk = Guid.NewGuid();
  private AlarmJudge _judge = null!;
  private AlarmBook _book = null!;
  private double _seconds;

  [SetUp]
  public void SetUp() => (this._judge, this._book, this._seconds) = (new(), new(), 0);

  /// <summary>Judges, and returns the level of the open alarm of this kind.</summary>
  private AlarmLevel? _Judge(AlarmKind kind, Seen seen, double after = 1) {
    this._seconds += after;
    var now = _start.AddSeconds(this._seconds);
    this._book = this._book.With(this._judge.Judge(seen, this._book, now, TimeSpan.FromSeconds(this._seconds)), now);
    return this._book.Alarms.SingleOrDefault(a => a.IsOpen && a.Kind == kind)?.Level;
  }

  private static Seen _Silent(double seconds) => new() { Members = [new(_disk, "d", TimeSpan.FromSeconds(seconds))] };

  [Test]
  [Category("HappyPath")]
  public void Offline_GivenNoAnswerForTenSeconds_ThenItBeganWithTheSilence() {
    this._Judge(AlarmKind.MemberOffline, _Silent(9), after: 9).Should().BeNull();
    this._Judge(AlarmKind.MemberOffline, _Silent(10)).Should().Be(AlarmLevel.Warning);
    this._book.Alarms.Single().Began.Should().Be(_start);
  }

  [Test]
  [Category("EdgeCase")]
  public void Offline_GivenItIsBack_ThenItEndsAfterAMinuteOfAnswersWithoutAGap() {
    this._Judge(AlarmKind.MemberOffline, _Silent(20));
    this._Judge(AlarmKind.MemberOffline, _Silent(0));
    this._Judge(AlarmKind.MemberOffline, _Silent(0), after: 50).Should().NotBeNull();
    this._Judge(AlarmKind.MemberOffline, _Silent(5), after: 5);
    this._Judge(AlarmKind.MemberOffline, _Silent(0));
    this._Judge(AlarmKind.MemberOffline, _Silent(0), after: 59).Should().NotBeNull();
    this._Judge(AlarmKind.MemberOffline, _Silent(0)).Should().BeNull();
  }

  [Test]
  [Category("EdgeCase")]
  public void Offline_GivenTheMemberLeftThePool_ThenItEnds() {
    this._Judge(AlarmKind.MemberOffline, _Silent(20)).Should().NotBeNull();
    this._Judge(AlarmKind.MemberOffline, new() { Members = [new(Guid.NewGuid(), "other", TimeSpan.Zero)] }).Should().BeNull();
  }

  private static Seen _Disk(DiskHealth health, int? temperature = null) => new() {
    Disks = [new(_disk, "d", new("sda", health, temperature, null, null, null, null, "detail"), null)],
  };

  [Test]
  [Category("HappyPath")]
  public void Health_GivenItFails_ThenItIsCriticalAtOnceAndEndsWithTheSecondBetterReading() {
    this._Judge(AlarmKind.DiskHealth, _Disk(DiskHealth.Aging)).Should().BeNull();
    this._Judge(AlarmKind.DiskHealth, _Disk(DiskHealth.Warning)).Should().Be(AlarmLevel.Warning);
    this._Judge(AlarmKind.DiskHealth, _Disk(DiskHealth.Failing)).Should().Be(AlarmLevel.Critical);
    var better = _Disk(DiskHealth.Healthy);
    this._Judge(AlarmKind.DiskHealth, better).Should().Be(AlarmLevel.Critical);
    this._Judge(AlarmKind.DiskHealth, better).Should().Be(AlarmLevel.Critical, "it is the same reading");
    this._Judge(AlarmKind.DiskHealth, _Disk(DiskHealth.Unknown)).Should().Be(AlarmLevel.Critical, "not known is not better");
    this._Judge(AlarmKind.DiskHealth, _Disk(DiskHealth.Healthy)).Should().BeNull();
  }

  [Test]
  [Category("EdgeCase")]
  public void Health_GivenItWasTooHot_ThenItHasToBeFiveDegreesCooler() {
    this._Judge(AlarmKind.DiskHealth, _Disk(DiskHealth.Warning, 55)).Should().NotBeNull();
    for (var i = 0; i < 3; ++i)
      this._Judge(AlarmKind.DiskHealth, _Disk(DiskHealth.Aging, 51)).Should().NotBeNull();
    this._Judge(AlarmKind.DiskHealth, _Disk(DiskHealth.Aging, 50)).Should().NotBeNull();
    this._Judge(AlarmKind.DiskHealth, _Disk(DiskHealth.Aging, 50)).Should().BeNull();
  }

  [Test]
  [Category("HappyPath")]
  public void Trend_GivenItHoldsAndNoLonger_ThenTheAlarmFollowsAndNotKnownChangesNothing() {
    Seen Of(TrendAnswer? trend) => new() { Disks = [new(_disk, "d", null, trend)] };
    this._Judge(AlarmKind.DiskGetsWorse, Of(new(true, [new(HistoryMetric.MediaErrors, 0, 1)], null))).Should().Be(AlarmLevel.Warning);
    this._Judge(AlarmKind.DiskGetsWorse, Of(new(false, [], null))).Should().NotBeNull();
    this._Judge(AlarmKind.DiskGetsWorse, Of(null)).Should().NotBeNull();
    this._Judge(AlarmKind.DiskGetsWorse, Of(new(true, [], null))).Should().BeNull();
  }

  private static Seen _Copies(long tooFew = 0, long unreachable = 0, bool repairing = false)
    => new() { Copies = new(default, new(tooFew, tooFew * 10), new(unreachable, unreachable * 10), default), RepairUnderWay = repairing };

  [Test]
  [Category("HappyPath")]
  public void Copies_GivenARepairIsUnderWay_ThenTooFewWaitsForItAndOutOfReachDoesNot() {
    this._Judge(AlarmKind.TooFewCopies, _Copies(tooFew: 3, unreachable: 1, repairing: true)).Should().BeNull();
    this._book.Open(AlarmKind.Unreachable, "")!.Level.Should().Be(AlarmLevel.Critical);
    this._Judge(AlarmKind.TooFewCopies, _Copies(tooFew: 3)).Should().Be(AlarmLevel.Warning);
    this._book.Open(AlarmKind.Unreachable, "").Should().BeNull();
    this._Judge(AlarmKind.TooFewCopies, _Copies(tooFew: 2, repairing: true)).Should().NotBeNull("only a count that finds none ends it");
    this._Judge(AlarmKind.TooFewCopies, new()).Should().NotBeNull("not counted is not none");
    this._Judge(AlarmKind.TooFewCopies, _Copies()).Should().BeNull();
  }

  private static Seen _Fill(double room, double? days = null)
    => new() { Fill = new((long)(room * 10), 1000, 1, 0, 0, NoForecast.None, days is { } d ? _start.AddDays(d) : null, null, null) };

  [Test]
  [Category("HappyPath")]
  public void Full_GivenTheRoomShrinksAndGrows_ThenEachLevelEndsAPointLater() {
    this._Judge(AlarmKind.NearlyFull, _Fill(5.5)).Should().BeNull();
    this._Judge(AlarmKind.NearlyFull, _Fill(4.9)).Should().Be(AlarmLevel.Warning);
    this._Judge(AlarmKind.NearlyFull, _Fill(5.5)).Should().Be(AlarmLevel.Warning);
    this._Judge(AlarmKind.NearlyFull, _Fill(0.9)).Should().Be(AlarmLevel.Critical);
    this._Judge(AlarmKind.NearlyFull, _Fill(1.5)).Should().Be(AlarmLevel.Critical);
    this._Judge(AlarmKind.NearlyFull, _Fill(2.1)).Should().Be(AlarmLevel.Warning);
    this._Judge(AlarmKind.NearlyFull, _Fill(6.1)).Should().BeNull();
  }

  [TestCase(29, true)]
  [TestCase(31, false)]
  [Category("EdgeCase")]
  public void Full_GivenADate_ThenAMonthBeforeItWarns(double days, bool warns)
    => (this._Judge(AlarmKind.NearlyFull, _Fill(50, days)) != null).Should().Be(warns);

  [Test]
  [Category("EdgeCase")]
  public void Full_GivenTheDisksDoNotSay_ThenThereIsNoAlarm()
    => this._Judge(AlarmKind.NearlyFull, new() { Fill = new(0, 0, 1, 0, 0, NoForecast.SpaceUnknown, null, null, null) }).Should().BeNull();

  [Test]
  [Category("HappyPath")]
  public void RepairFailed_GivenADamagedFile_ThenItLastsAsLongAsTheFile() {
    this._Judge(AlarmKind.RepairFailed, new() { Damaged = ["b", "a"] }).Should().Be(AlarmLevel.Critical);
    this._book.Alarms.Single().Facts.Should().Be(new AlarmFacts(2, Detail: "a"));
    this._Judge(AlarmKind.RepairFailed, new() { Damaged = [] }).Should().BeNull();
  }
}
