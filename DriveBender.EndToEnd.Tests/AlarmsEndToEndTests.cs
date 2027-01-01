using System.Text.Json;
using DivisonM.EndToEnd.Tests.TestSupport;
using FluentAssertions;
using NUnit.Framework;

namespace DivisonM.EndToEnd.Tests;

/// <summary>Alarms and change log of a really mounted pool: what happens to it is in them, and stays after every restart.</summary>
[TestFixture]
[Category("EndToEnd")]
[Category("Driver")]
[Category("ManagementApi")]
[NonParallelizable]
public class AlarmsEndToEndTests {

  private sealed record Alarm(long Id, string Kind, string Level, int Count, bool Quiet, bool Open);
  private sealed record Change(string Kind, string? What, string? Member, string? Old, string? New, string By, string? Account);

  private static JsonElement _Result(JsonElement answer) {
    answer.GetProperty("ok").GetBoolean().Should().BeTrue($"{answer}");
    return answer.GetProperty("result");
  }

  private static Alarm[] _Alarms(ManagementDaemon daemon, string pool)
    => [.. _Result(daemon.GetJson($"api/pool/alarms?pool={pool}")).GetProperty("alarms").EnumerateArray().Select(a => new Alarm(
      a.GetProperty("id").GetInt64(), a.GetProperty("kind").GetString()!, a.GetProperty("level").GetString()!, a.GetProperty("count").GetInt32(),
      a.GetProperty("quiet").GetBoolean(), _Text(a, "ended") == null))];

  private static Change[] _Changes(ManagementDaemon daemon, string pool, string kind = "")
    => [.. _Result(daemon.GetJson($"api/pool/changes?pool={pool}&kind={kind}")).GetProperty("changes").EnumerateArray().Select(c => new Change(
      c.GetProperty("kind").GetString()!, _Text(c, "what"), _Text(c, "member"), _Text(c, "old"), _Text(c, "new"), c.GetProperty("by").GetString()!, _Text(c, "account")))];

  private static string? _Text(JsonElement parent, string name)
    => parent.TryGetProperty(name, out var value) && value.ValueKind != JsonValueKind.Null ? value.ToString() : null;

  private static Change[] _WaitForChange(ManagementDaemon daemon, string pool, string kind, int count = 1) {
    Change[] found = [];
    MountedPool.WaitUntil(() => (found = _Changes(daemon, pool, kind)).Length >= count, TimeSpan.FromSeconds(20)).Should().BeTrue($"{kind} has to be logged {count} time(s), there are {found.Length}");
    return found;
  }

  [Test]
  [Category("Exception")]
  [Description("A member drops out: a warning that can be acknowledged, and an entry in the log. Both are as they were after the pool and the dashboard are started again, and the alarm ends when the member is back.")]
  public void Alarm_GivenAMemberDropsOut_ThenItIsRaisedAcknowledgedKeptAcrossRestartsAndEnded() {
    var daemon = ManagementDaemon.Start();
    try {
      using var pool = MountedPool.Create(poolDefaults: MountedPool.DuplicatedOnOneDisk);
      Alarm? Offline() => _Alarms(daemon, pool.PoolName).SingleOrDefault(a => a.Kind == "memberOffline");
      Offline().Should().BeNull();

      pool.Eject(1);
      MountedPool.WaitUntil(() => Offline() != null, TimeSpan.FromSeconds(30)).Should().BeTrue("ten seconds of silence are an alarm");
      var raised = Offline()!;
      (raised.Level, raised.Quiet, raised.Open).Should().Be(("warning", false, true));
      _WaitForChange(daemon, pool.PoolName, "memberLost").Should().ContainSingle(c => c.By == "pool");

      _Result(daemon.PostJson($"api/pool/alarms/acknowledge?pool={pool.PoolName}&id={raised.Id}"));
      Offline()!.Quiet.Should().BeTrue();

      pool.Remount();
      daemon.Dispose();
      daemon = ManagementDaemon.Start();
      Thread.Sleep(3000); // judged again a few times
      Offline().Should().Be(raised with { Quiet = true });

      pool.Restore(1);
      pool.Remount(); // a pool mounted without the member does not take it back by itself
      MountedPool.WaitUntil(() => Offline() is { Open: false }, TimeSpan.FromSeconds(90)).Should().BeTrue("a minute of answers ends it");
      _Changes(daemon, pool.PoolName, "mounted").Should().HaveCount(3);
      _Changes(daemon, pool.PoolName, "unmounted").Should().HaveCount(2).And.OnlyContain(c => c.By == "commandLine" && c.Account != null);
    } finally {
      daemon.Dispose();
    }
  }

  [Test]
  [Category("Exception")]
  [Description("The process of a mounted pool is killed: a critical alarm although nobody is left to judge the pool, ended by the next mount.")]
  public void Alarm_GivenTheMountIsKilled_ThenItIsCriticalUntilThePoolIsMountedAgain() {
    using var daemon = ManagementDaemon.Start();
    using var pool = MountedPool.Create(poolDefaults: MountedPool.DuplicatedOnOneDisk);

    pool.Crash();

    MountedPool.WaitUntil(() => _Alarms(daemon, pool.PoolName).Any(a => a is { Kind: "stopped", Level: "critical", Open: true }), TimeSpan.FromSeconds(20)).Should().BeTrue();
    _WaitForChange(daemon, pool.PoolName, "stopped").Should().ContainSingle(c => c.By == "unknown");

    pool.MountAgain();

    MountedPool.WaitUntil(() => _Alarms(daemon, pool.PoolName).Single(a => a.Kind == "stopped") is { Open: false }, TimeSpan.FromSeconds(20)).Should().BeTrue();
    _Changes(daemon, pool.PoolName, "stopped").Should().ContainSingle();
  }

  [Test]
  [Category("HappyPath")]
  [Description("A setting is changed in the dashboard: old and new value are in the log and in the export.")]
  public void Changes_GivenASettingIsSaved_ThenOldAndNewValueAreLoggedAndExported() {
    using var daemon = ManagementDaemon.Start();
    using var pool = MountedPool.Create(poolDefaults: """{ "duplication": 1 }""");

    _Result(daemon.PostJson($"api/pool/config?pool={pool.PoolName}", new { json = """{ "duplication": 2 }""" }));

    _WaitForChange(daemon, pool.PoolName, "setting").Should().ContainEquivalentOf(new Change("setting", "duplication", null, "1", "2", "dashboard", null));
    using var export = daemon.Get($"api/pool/changes/export?pool={pool.PoolName}&kind=setting");
    export.Content.Headers.ContentType!.MediaType.Should().Be("text/csv");
    var csv = export.Content.ReadAsStringAsync().GetAwaiter().GetResult();
    csv.Should().StartWith("time (UTC),pool,change,about,member,old value,new value,by,account\r\n").And.Contain($",{pool.PoolName},Setting,duplication,,1,2,Dashboard,\r\n");
    daemon.GetJson($"api/pool/changes?pool={pool.PoolName}&kind=nonsense").GetProperty("ok").GetBoolean().Should().BeFalse();
  }

  [Test]
  [Category("Exception")]
  [Description("A share is added with the password in its address: neither the log, the alarms, the export nor the answers of the dashboard's log hold it.")]
  public void Changes_GivenAPasswordInAnAddress_ThenItIsInNoFileOfTheLogAndNotInTheExport() {
    const string secret = "Gehe/im@4711";
    using var daemon = ManagementDaemon.Start();
    using var pool = MountedPool.Create(poolDefaults: MountedPool.DuplicatedOnOneDisk);
    var id = DbMount.PoolIdOf(pool.PoolName);

    DbMount.Run(TimeSpan.FromMinutes(1), "pool-add-member", pool.PoolName, "--member", $"ftp://anna:{secret}@127.0.0.1:1/share");
    _Result(daemon.PostJson($"api/pool/config?pool={pool.PoolName}", new { json = JsonSerializer.Serialize(new { duplication = 2, remote = new { password = secret } }) }));

    var history = Path.Combine(Path.GetDirectoryName(DbMount.PoolRegistryDirectory)!, "history", id.ToString());
    var texts = Directory.GetFiles(history, "*.json*").Select(File.ReadAllText)
      .Append(daemon.Get($"api/pool/changes/export?pool={pool.PoolName}").Content.ReadAsStringAsync().GetAwaiter().GetResult())
      .Append(daemon.GetJson($"api/pool/changes?pool={pool.PoolName}").ToString()).ToArray();

    texts.Should().HaveCountGreaterThan(2);
    texts.Should().Contain(t => t.Contains("127.0.0.1"), "premise: the share was added and logged");
    texts.Should().Contain(t => t.Contains("remote.password"), "premise: so was the setting");
    texts.Should().NotContain(t => t.Contains("4711") || t.Contains("Gehe"));
  }
}
