using DivisonM.Vfs.History;
using DivisonM.Vfs.Overview;
using FluentAssertions;
using NUnit.Framework;

namespace DivisonM.Vfs.Tests.Unit.Overview;

/// <summary>The speed a repair is reckoned with.</summary>
[TestFixture]
[Category("Unit")]
public class MeasuredSpeedTests {

  [Test]
  [Category("HappyPath")]
  public void FastestMinutes_GivenIdleAndBusyMinutes_ThenTheBusiestOfTheAskedTimeCounts() {
    var directory = Path.Combine(Path.GetTempPath(), "dbspeed-" + Guid.NewGuid().ToString("N"));
    var member = Guid.NewGuid();
    try {
      var minutes = new SegmentRing(directory, HistoryLevel.All.Single(l => l.Step == 60));
      const long begin = 1_800_000_000;
      foreach (var (minute, read, write) in new[] { (0, 900f, 900f), (100, 0f, 10f), (101, 80f, 0f), (102, 5f, 40f) })
        minutes.Append(new HistoryFrame(begin + minute * 60, 1, [
          Reading.Of(member, HistoryMetric.ReadRate, read), Reading.Of(member, HistoryMetric.WriteRate, write),
          Reading.Of(HistoryFrame.Pool, HistoryMetric.ReadRate, 5000),
        ]), toDisk: false);

      var speeds = MeasuredSpeed.FastestMinutes(directory, begin + 100 * 60);

      speeds.Should().ContainSingle("the pool is no disk").Which.Should().Be(new KeyValuePair<Guid, (double, double)>(member, (80, 40)));
    } finally {
      if (Directory.Exists(directory))
        Directory.Delete(directory, true);
    }
  }

  [Test]
  [Category("EdgeCase")]
  public void FastestMinutes_GivenNoHistory_ThenNoSpeedIsKnown()
    => MeasuredSpeed.FastestMinutes(Path.Combine(Path.GetTempPath(), "dbspeed-none"), 0).Should().BeEmpty();
}
