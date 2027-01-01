using System.Text.Json;
using DivisonM.EndToEnd.Tests.TestSupport;
using FluentAssertions;
using NUnit.Framework;

namespace DivisonM.EndToEnd.Tests;

/// <summary>The analysis of a really mounted pool, as the dashboard asks for it (FR-UI-CHARTS, FR-UI-BOTTLENECK).</summary>
[TestFixture]
[Category("EndToEnd")]
[Category("Driver")]
[Category("ManagementApi")]
[NonParallelizable]
public class AnalysisEndToEndTests {

  private const int _KIB = 1024;

  private static JsonElement _Analysis(ManagementDaemon daemon, string pool, string more = "&from=first") {
    var answer = daemon.GetJson($"api/pool/analysis?pool={pool}{more}");
    answer.GetProperty("ok").GetBoolean().Should().BeTrue($"{answer}");
    return answer.GetProperty("result");
  }

  private static double?[] _Line(JsonElement lines, string name) => lines.TryGetProperty(name, out var line)
    ? [.. line.GetProperty("mean").EnumerateArray().Select(v => v.ValueKind == JsonValueKind.Null ? (double?)null : v.GetDouble())]
    : [];

  [Test]
  [Category("HappyPath")]
  [Description("Files are copied to a pool whose second disk is held to 32 KiB/s: the analysis names that limit as the bottleneck, shows the response times, and marks the change of a setting.")]
  public void Analysis_GivenADiskHeldToALimit_WhenFilesAreCopied_ThenTheLimitIsNamed() {
    using var daemon = ManagementDaemon.Start();
    using var pool = MountedPool.Create(poolDefaults: MountedPool.DuplicatedOnOneDisk,
      storageKinds: [null, new("32 KiB/s", null, 0, 32 * _KIB)]); // less than any disk does, however busy
    daemon.PostJson($"api/pool/config?pool={pool.PoolName}", new { json = MountedPool.DuplicatedOnOneDisk.Replace("{ \"dup", "{ \"verifyReads\": \"after\", \"dup") });

    var stop = DateTime.UtcNow.AddSeconds(25);
    for (var i = 0; DateTime.UtcNow < stop; ++i)
      using (var file = File.Create(pool.PathTo($"copied{i}.bin"))) // WriteAllBytes reserves the room first, in tiny writes of their own
        file.Write(new byte[256 * _KIB]);

    var analysis = _Analysis(daemon, pool.PoolName);
    var members = analysis.GetProperty("members").EnumerateArray().ToArray();
    analysis.GetProperty("bottleneck").GetProperty("kind").GetString().Should().Be("limit", $"{analysis}");
    analysis.GetProperty("bottleneck").GetProperty("members").EnumerateArray().Select(m => m.GetString()).Should().Equal(members[1].GetProperty("id").GetString());
    _Line(members[1].GetProperty("lines"), "median").Should().Contain(v => v > 0);
    _Line(analysis.GetProperty("pool"), "percentile95").Should().Contain(v => v > 0);
    analysis.GetProperty("marks").EnumerateArray().Should().Contain(m => m.GetProperty("kind").GetString() == "setting");
  }

  [Test]
  [Category("EdgeCase")]
  [Description("A pool that was never mounted has an analysis without values: nothing is shown as zero, and the bottleneck is not known.")]
  public void Analysis_GivenAPoolThatWasNeverMounted_ThenNothingIsKnown() {
    var root = Path.Combine(Path.GetTempPath(), "dbe2e-analysis-" + Guid.NewGuid().ToString("N"));
    var member = Directory.CreateDirectory(Path.Combine(root, "m0")).FullName;
    var name = "e2e" + Guid.NewGuid().ToString("N")[..10];
    using var daemon = ManagementDaemon.Start();
    DbMount.RunExpectingSuccess(TimeSpan.FromMinutes(2), "pool-create", "-n", name, "-m", member);
    try {
      var analysis = _Analysis(daemon, name);

      analysis.GetProperty("times").GetArrayLength().Should().Be(0);
      analysis.GetProperty("bottleneck").GetProperty("kind").GetString().Should().Be("unknown");
      daemon.GetJson($"api/pool/analysis?pool={name}&from=yesterday").GetProperty("ok").GetBoolean().Should().BeFalse();
    } finally {
      DbMount.ForgetPool(name);
      Directory.Delete(root, true);
    }
  }
}
