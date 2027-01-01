using DivisonM.Vfs.History;
using FluentAssertions;
using NUnit.Framework;

namespace DivisonM.Vfs.Tests.Unit.Analysis;

[TestFixture]
[Category("Unit")]
public class LatencyClassesTests {

  [TestCase(0, 0)]
  [TestCase(0.125, 0)]
  [TestCase(0.1251, 1)]
  [TestCase(1, 3)]
  [TestCase(1024, 13)]
  [TestCase(1024.1, 14)]
  [TestCase(1e9, 14)]
  [Category("Boundary")]
  public void IndexOf_GivenATime_ThenItsBoundIsIncluded(double milliseconds, int index)
    => LatencyClasses.IndexOf(milliseconds).Should().Be(index);

  [Test]
  [Category("HappyPath")]
  public void Metrics_ThenThereIsOnePerClassAndNoOther() {
    Enum.GetValues<HistoryMetric>().Where(LatencyClasses.IsClass).Should().Equal(Enumerable.Range(0, LatencyClasses.Count).Select(LatencyClasses.MetricOf));
    LatencyClasses.MetricOf(LatencyClasses.Count - 1).Should().Be(HistoryMetric.Over1024ms);
    LatencyClasses.MetricOf(LatencyClasses.IndexOf(8)).Should().Be(HistoryMetric.UpTo8ms);
  }

  [TestCase(0.5, 3)]
  [TestCase(0.95, 3)]
  [TestCase(0.99, 3)]
  [TestCase(0.995, 11)]
  [Category("HappyPath")]
  public void Percentile_Given990QuickOperationsAnd10SlowOnes_ThenItIsTheClassOfThatShare(double share, int index) {
    var operations = new double[LatencyClasses.Count];
    (operations[3], operations[11]) = (990, 10);

    LatencyClasses.Percentile(operations, share).Should().Be(index);
  }

  [Test]
  [Category("EdgeCase")]
  public void Percentile_GivenNoOperation_ThenThereIsNone()
    => LatencyClasses.Percentile(new double[LatencyClasses.Count], 0.5).Should().BeNull();
}
