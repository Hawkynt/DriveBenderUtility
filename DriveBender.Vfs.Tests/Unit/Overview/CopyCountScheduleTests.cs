using DivisonM.Vfs.Overview;
using FluentAssertions;
using NUnit.Framework;

namespace DivisonM.Vfs.Tests.Unit.Overview;

/// <summary>When the copies are counted (§6.13.1).</summary>
[TestFixture]
[Category("Unit")]
public class CopyCountScheduleTests {

  private static TimeSpan _S(double seconds) => TimeSpan.FromSeconds(seconds);

  private static CopyCountSchedule _Counted(double from = 60, double took = 6, bool counted = true) {
    var schedule = new CopyCountSchedule();
    schedule.TryBegin(_S(from)).Should().BeTrue();
    schedule.Ended(_S(from + took), counted);
    return schedule;
  }

  [Test]
  [Category("Boundary")]
  public void Begin_GivenAFreshMount_ThenAfterAMinute() {
    var schedule = new CopyCountSchedule();
    schedule.TryBegin(_S(59)).Should().BeFalse();
    schedule.TryBegin(_S(60)).Should().BeTrue();
  }

  [Test]
  [Category("Boundary")]
  public void Begin_GivenNothingHappens_ThenOnceADay() {
    var schedule = _Counted();
    schedule.TryBegin(_S(66 + 86_399)).Should().BeFalse();
    schedule.TryBegin(_S(66 + 86_400)).Should().BeTrue();
  }

  [Test]
  [Category("Boundary")]
  public void Begin_GivenAMemberWasLost_ThenAfterTenTimesTheLastDuration() {
    var schedule = _Counted();
    schedule.Changed();
    schedule.TryBegin(_S(66 + 59)).Should().BeFalse();
    schedule.TryBegin(_S(66 + 60)).Should().BeTrue();
  }

  [Test]
  [Category("HappyPath")]
  public void Begin_GivenARequest_ThenAtOnceAndOnlyOnce() {
    var schedule = _Counted();
    schedule.Request();
    schedule.TryBegin(_S(67)).Should().BeTrue();
    schedule.Ended(_S(68), true);
    schedule.TryBegin(_S(100)).Should().BeFalse();
  }

  [Test]
  [Category("EdgeCase")]
  public void Request_GivenACountIsUnderWay_ThenTheOneAfterItAnswers() {
    var schedule = new CopyCountSchedule();
    schedule.TryBegin(_S(60));
    var number = schedule.Request();
    schedule.Ended(_S(61), true);
    schedule.HasEnded(number).Should().BeFalse();
    schedule.TryBegin(_S(61)).Should().BeTrue();
    schedule.HasEnded(number).Should().BeFalse();
    schedule.Ended(_S(62), true);
    schedule.HasEnded(number).Should().BeTrue();
  }

  [Test]
  [Category("EdgeCase")]
  public void Begin_GivenAMemberLeftDuringTheCount_ThenAgainAfterwards() {
    var schedule = new CopyCountSchedule();
    schedule.TryBegin(_S(60)).Should().BeTrue();
    schedule.Changed();
    schedule.Ended(_S(61), counted: false);
    schedule.TryBegin(_S(71)).Should().BeTrue();
  }

  [Test]
  [Category("Exception")]
  public void Begin_GivenTheCountFailed_ThenAgainAfterAMinute() {
    var schedule = _Counted(took: 1, counted: false);
    schedule.TryBegin(_S(61 + 59)).Should().BeFalse();
    schedule.TryBegin(_S(61 + 60)).Should().BeTrue();
  }
}
