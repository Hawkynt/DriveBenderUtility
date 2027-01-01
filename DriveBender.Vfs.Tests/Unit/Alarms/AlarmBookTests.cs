using DivisonM.Vfs.Alarms;
using FluentAssertions;
using NUnit.Framework;

namespace DivisonM.Vfs.Tests.Unit.Alarms;

/// <summary>Beginning, end, count and acknowledgement of alarms (FR-UI-ALARMS), and that they outlive the process.</summary>
[TestFixture]
[Category("Unit")]
public class AlarmBookTests {

  private static readonly DateTime _now = new(2027, 1, 1, 12, 0, 0, DateTimeKind.Utc);

  private static Finding _Found(AlarmLevel? level, string subject = "d", AlarmFacts? facts = null) => new(AlarmKind.DiskHealth, subject, level, "disk", Facts: facts);
  private static AlarmBook _Book(AlarmLevel level = AlarmLevel.Warning) => new AlarmBook().With([_Found(level)], _now);

  [Test]
  [Category("HappyPath")]
  public void With_GivenItComesAndGoesTenTimesInAnHour_ThenItIsOneEntryWithItsFirstBeginning() {
    var book = new AlarmBook();
    for (var i = 0; i < 10; ++i)
      book = book.With([_Found(AlarmLevel.Warning)], _now.AddMinutes(6 * i)).With([_Found(null)], _now.AddMinutes(6 * i + 3));

    var alarm = book.Alarms.Should().ContainSingle().Subject;
    (alarm.Count, alarm.Began, alarm.BeganLast, alarm.Ended).Should().Be((10, _now, _now.AddMinutes(54), _now.AddMinutes(57)));
  }

  [TestCase(23.9, 1)]
  [TestCase(24.1, 2)]
  [Category("EdgeCase")]
  public void With_GivenItBeginsAgain_ThenItIsANewEntryAfterADay(double hours, int entries)
    => _Book().With([_Found(null)], _now).With([_Found(AlarmLevel.Warning)], _now.AddHours(hours)).Alarms.Should().HaveCount(entries);

  [Test]
  [Category("EdgeCase")]
  public void With_GivenTwoDisks_ThenEachHasItsOwn()
    => _Book().With([_Found(AlarmLevel.Critical, "e"), _Found(null)], _now).Alarms.Select(a => (a.Subject, a.IsOpen)).Should().Equal(("d", false), ("e", true));

  [Test]
  [Category("HappyPath")]
  public void Acknowledge_GivenItGetsWorse_ThenItIsBack() {
    var quiet = _Book().Acknowledge(1, _now);
    quiet.Alarms[0].IsQuiet.Should().BeTrue();

    var worse = quiet.With([_Found(AlarmLevel.Critical)], _now.AddHours(1));

    worse.Alarms.Should().ContainSingle();
    (worse.Alarms[0].IsQuiet, worse.Alarms[0].Level).Should().Be((false, AlarmLevel.Critical));
  }

  [Test]
  [Category("EdgeCase")]
  public void Acknowledge_GivenItComesBackWithinADay_ThenItStaysQuietAndAfterADayItDoesNot() {
    var ended = _Book().Acknowledge(1, _now).With([_Found(null)], _now);

    ended.With([_Found(AlarmLevel.Warning)], _now.AddHours(2)).Alarms[^1].IsQuiet.Should().BeTrue();
    ended.With([_Found(AlarmLevel.Warning)], _now.AddHours(25)).Alarms[^1].IsQuiet.Should().BeFalse();
  }

  [Test]
  [Category("EdgeCase")]
  public void With_GivenNothingChanged_ThenItIsTheSameBookAndMovingNumbersAreKeptOnceAMinute() {
    var book = _Book();
    book.With([_Found(AlarmLevel.Warning)], _now.AddHours(1)).Should().BeSameAs(book);
    book.With([_Found(AlarmLevel.Warning, facts: new(5))], _now.AddSeconds(30)).Should().BeSameAs(book);
    book.With([_Found(AlarmLevel.Warning, facts: new(5))], _now.AddSeconds(61)).Alarms[0].Facts.Files.Should().Be(5);
    book.With([], _now).Should().BeSameAs(book, "what is not known neither begins nor ends one");
  }

  [Test]
  [Category("EdgeCase")]
  public void With_GivenThousandsOfEndedOnes_ThenTheOldestGoAndTheOpenOneStays() {
    var book = _Book();
    for (var i = 0; i < 1100; ++i)
      book = book.With([_Found(AlarmLevel.Warning, $"x{i}")], _now.AddSeconds(i)).With([_Found(null, $"x{i}")], _now.AddSeconds(i));

    book.Alarms.Should().HaveCount(1001);
    book.Open(AlarmKind.DiskHealth, "d").Should().NotBeNull();
    book.Alarms.Should().NotContain(a => a.Subject == "x99").And.Contain(a => a.Subject == "x100");
  }

  #region on disk

  private string _root = "";

  [SetUp]
  public void SetUp() => this._root = Directory.CreateTempSubdirectory("alarms-").FullName;

  [TearDown]
  public void TearDown() => Directory.Delete(this._root, true);

  [Test]
  [Category("HappyPath")]
  public void Store_GivenOpenEndedAndAcknowledgedAlarms_WhenReadByAnotherProcess_ThenAllAreAsTheyWere() {
    var written = _Book().Acknowledge(1, _now).With([_Found(AlarmLevel.Critical, "e", new(3, 4, _now, "why")), _Found(AlarmLevel.Warning, "f"), _Found(null, "f")], _now)
      .With([_Found(null, "f")], _now) with { Damaged = new Dictionary<string, string> { ["a/b.bin"] = "look" } };
    new AlarmStore(new RealHostEnvironment(), this._root).Update(_ => written).Should().BeTrue();

    var read = new AlarmStore(new RealHostEnvironment(), this._root).Read();

    read.Alarms.Should().Equal(written.Alarms);
    read.LastId.Should().Be(3);
    read.Damaged.Should().Equal(written.Damaged);
  }

  [Test]
  [Category("EdgeCase")]
  public void Store_GivenTwoProcessesChangeIt_ThenNeitherUndoesTheOther() {
    var (pool, daemon) = (new AlarmStore(new RealHostEnvironment(), this._root), new AlarmStore(new RealHostEnvironment(), this._root));
    pool.Update(b => b.With([_Found(AlarmLevel.Warning)], _now));
    pool.Read();
    daemon.Update(b => b.Acknowledge(1, _now));

    pool.Update(b => b.With([_Found(AlarmLevel.Warning, "e")], _now));

    daemon.Read().Alarms.Select(a => a.IsQuiet).Should().Equal(true, false);
    pool.Update(b => b).Should().BeFalse();
  }

  [Test]
  [Category("Exception")]
  public void Store_GivenADamagedFile_ThenTheAlarmsBeginAnewAndALaterVersionIsLeftAlone() {
    var store = new AlarmStore(new RealHostEnvironment(), this._root);
    store.Update(b => b.With([_Found(AlarmLevel.Warning)], _now));
    var path = Directory.GetFiles(this._root, "alarms.json", SearchOption.AllDirectories).Single();

    File.WriteAllText(path, "{\"Version\":1,\"Bo");
    store.Read().Alarms.Should().BeEmpty();

    File.WriteAllText(path, "{\"Version\":99}");
    store.Invoking(s => s.Update(b => b.With([_Found(AlarmLevel.Warning)], _now))).Should().Throw<IOException>();
    File.ReadAllText(path).Should().Contain("99");
  }

  #endregion
}
