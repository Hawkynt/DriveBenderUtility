using System.Text.Json;
using DivisonM.EndToEnd.Tests.TestSupport;
using FluentAssertions;
using NUnit.Framework;

namespace DivisonM.EndToEnd.Tests;

/// <summary>The measurement history of a really mounted pool, read through the management API (FR-HISTORY).</summary>
[TestFixture]
[Category("EndToEnd")]
[Category("Driver")]
[Category("ManagementApi")]
[NonParallelizable]
public class HistoryEndToEndTests {

  private static JsonElement _History(ManagementDaemon daemon, string pool, string more = "") {
    // the last ten minutes: short enough for the 5 s level to be answered as it is
    var answer = daemon.GetJson($"api/pool/history?pool={pool}&from={DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 600}{more}");
    answer.GetProperty("ok").GetBoolean().Should().BeTrue($"{answer}");
    return answer.GetProperty("result");
  }

  private static double[][] _Points(JsonElement history, string metric, bool ofPool = true) => [.. history.GetProperty("series").EnumerateArray()
    .Where(s => s.GetProperty("metric").GetString() == metric && s.GetProperty("member").ValueKind == JsonValueKind.Null == ofPool)
    .SelectMany(s => s.GetProperty("points").EnumerateArray())
    .Select(p => p.EnumerateArray().Select(v => v.GetDouble()).ToArray())];

  [Test]
  [Category("Exception")]
  [Description("What a pool measured is still there after its process was killed and the pool mounted again, and measuring goes on; the history can be read while the pool is unmounted.")]
  public void History_GivenTheMountProcessIsKilled_ThenWhatWasMeasuredIsKeptAndItGoesOn() {
    using var daemon = ManagementDaemon.Start();
    using var pool = MountedPool.Create();
    File.WriteAllBytes(pool.PathTo("measured.bin"), new byte[8 << 20]);

    MountedPool.WaitUntil(() => _Points(_History(daemon, pool.PoolName), "writeRate").Any(p => p[3] > 0), TimeSpan.FromSeconds(40))
      .Should().BeTrue($"the write has to show in the history.{Environment.NewLine}{pool.MountLog}");
    var before = _History(daemon, pool.PoolName);
    before.GetProperty("stepSeconds").GetInt64().Should().Be(5);
    _Points(before, "writeRate", ofPool: false).Should().Contain(p => p[3] > 0, "the disks took what the pool was given");
    _Points(before, "online", ofPool: false).Should().OnlyContain(p => p[1] == 1);
    _Points(before, "bytesTotal").Should().OnlyContain(p => p[1] > 0);

    pool.CrashAndRemount();

    var last = _Points(before, "bytesFree")[^1][0];
    MountedPool.WaitUntil(() => _Points(_History(daemon, pool.PoolName), "bytesFree").Count(p => p[0] > last) >= 2, TimeSpan.FromSeconds(40))
      .Should().BeTrue($"measuring has to go on after the crash.{Environment.NewLine}{pool.MountLog}");
    var after = _History(daemon, pool.PoolName);
    _Points(after, "writeRate").Max(p => p[3]).Should().Be(_Points(before, "writeRate").Max(p => p[3]), "the peak from before the crash is kept");

    pool.WhileUnmounted(() => _Points(_History(daemon, pool.PoolName, "&metric=bytesFree&member=pool"), "bytesFree").Should().NotBeEmpty("an unmounted pool still has its history"));
  }

  [Test]
  [Category("Exception")]
  [Description("A history request that makes no sense is refused with a reason instead of an empty answer.")]
  public void History_GivenAnUnknownMetric_ThenTheReasonIsAnswered() {
    using var daemon = ManagementDaemon.Start();
    using var pool = MountedPool.Create();

    var answer = daemon.GetJson($"api/pool/history?pool={pool.PoolName}&metric=speed");

    answer.GetProperty("ok").GetBoolean().Should().BeFalse();
    answer.GetProperty("error").GetString().Should().Contain("speed");
  }

}
