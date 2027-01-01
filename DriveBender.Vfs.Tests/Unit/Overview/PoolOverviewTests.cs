using System.Text.Json;
using DivisonM.Mount;
using DivisonM.Vfs.History;
using DivisonM.Vfs.Overview;
using FluentAssertions;
using NUnit.Framework;

namespace DivisonM.Vfs.Tests.Unit.Overview;

/// <summary>What the overview tells an administrator to do, and that it never calls unknown good.</summary>
[TestFixture]
[Category("Unit")]
public class PoolOverviewTests {

  private const long _GB = 1_000_000_000;
  private static readonly DateTimeOffset _now = new(2026, 12, 31, 12, 0, 0, TimeSpan.Zero);
  private static readonly Guid _a = Guid.NewGuid(), _b = Guid.NewGuid();
  private static readonly TrendAnswer _steady = new(true, [], null);

  private static MemberNow _Member(Guid id, bool online = true, long free = 500 * _GB, string health = "ok")
    => new(id, id == _a ? "disk-a" : "disk-b", online, online ? free : 0, online ? 1000 * _GB : 0, health, health == "ok" ? null : "why");

  private static CopyCount _Count(params CopyClass[] classes)
    => new() { Utc = _now.UtcDateTime, Members = [new(_a, "disk-a", true), new(_b, "disk-b", true)], Classes = classes };

  private static CopyCount _AllTwice() => _Count(new CopyClass([_a, _b], 2, 3, 30, 10));

  private static JsonElement _Build(CopyCount? count, MemberNow[]? members = null, IReadOnlyDictionary<Guid, TrendAnswer>? trends = null, string pathB = "/mnt/b", bool mounted = true) {
    var manifest = new PoolManifest { PoolId = Guid.NewGuid(), Name = "p", Members = [new() { MemberId = _a, Path = "/mnt/a" }, new() { MemberId = _b, Path = pathB }] };
    var past = new MeasuredPast(new(3600, []), trends ?? new Dictionary<Guid, TrendAnswer> { [_a] = _steady, [_b] = _steady }, new Dictionary<Guid, (double, double)>());
    return JsonSerializer.SerializeToElement(PoolOverview.Build(manifest, new() { Duplication = 2 }, members ?? [_Member(_a), _Member(_b)], count, past, mounted, _now),
      new JsonSerializerOptions(JsonSerializerDefaults.Web));
  }

  private static string _Verdict(JsonElement overview) => overview.GetProperty("verdict").GetString()!;
  private static string[] _Attention(JsonElement overview) => [.. overview.GetProperty("attention").EnumerateArray().Select(a => $"{a.GetProperty("level")}:{a.GetProperty("what")}")];

  [Test]
  [Category("HappyPath")]
  public void Build_GivenEveryFileWholeAndHealthyDisks_ThenThereIsNothingToDo() {
    var overview = _Build(_AllTwice());

    _Attention(overview).Should().BeEmpty();
    _Verdict(overview).Should().Be("good");
    overview.GetProperty("protection").GetProperty("whole").GetProperty("files").GetInt64().Should().Be(3);
  }

  [Test]
  [Category("EdgeCase")]
  public void Build_GivenNothingWasCounted_ThenTheVerdictIsUnknown() {
    var overview = _Build(null);

    _Verdict(overview).Should().Be("unknown");
    _Attention(overview).Should().Equal("unknown:neverCounted");
  }

  [Test]
  [Category("EdgeCase")]
  public void Build_GivenHealthCannotBeReadNow_ThenLastWeeksIsNotTakenForIt() {
    var overview = _Build(_AllTwice(), [_Member(_a), _Member(_b, health: "unknown")]);

    _Verdict(overview).Should().Be("unknown");
    _Attention(overview).Should().Equal("unknown:healthUnknown");
  }

  [Test]
  [Category("HappyPath")]
  public void Build_GivenADiskGetsWorse_ThenItWarnsThoughItsStateIsGood() {
    var worse = new TrendAnswer(true, [new(HistoryMetric.ReallocatedSectors, 0, 8)], null);

    _Attention(_Build(_AllTwice(), trends: new Dictionary<Guid, TrendAnswer> { [_a] = worse, [_b] = _steady })).Should().Equal("warning:getsWorse");
  }

  [TestCase("warning", "warning:degraded")]
  [TestCase("failing", "critical:failing")]
  [Category("HappyPath")]
  public void Build_GivenAnIllDisk_ThenItsStateDecidesHowUrgentItIs(string health, string expected)
    => _Attention(_Build(_AllTwice(), [_Member(_a), _Member(_b, health: health)])).Should().Contain(expected);

  [Test]
  [Category("Exception")]
  public void Build_GivenAMemberWentAwayAfterTheCount_ThenItsCopiesNoLongerCount() {
    var overview = _Build(_Count(new CopyClass([_a, _b], 2, 3, 30, 10), new CopyClass([_b], 1, 1, 5, 5)), [_Member(_a), _Member(_b, online: false)]);

    _Verdict(overview).Should().Be("critical");
    _Attention(overview).Should().Equal("critical:unreachable", "warning:tooFew", "warning:offline");
  }

  [TestCase(true)]
  [TestCase(false)]
  [Category("EdgeCase")]
  public void Build_GivenADiskIsNotConnected_ThenItIsNotCalledSteady(bool mounted) {
    var disks = _Build(_AllTwice(), [_Member(_a), _Member(_b, online: false)], mounted: mounted).GetProperty("disks").EnumerateArray();

    disks.Select(d => d.GetProperty("trend").GetProperty("state").GetString()).Should().Equal("steady", "unknown");
  }

  [TestCase(5, "critical:full")]
  [TestCase(40, "warning:nearlyFull")]
  [Category("Boundary")]
  public void Build_GivenLittleRoom_ThenItSaysSoWithoutAnyHistory(long freeGb, string expected)
    => _Attention(_Build(_AllTwice(), [_Member(_a, free: freeGb * _GB), _Member(_b, free: freeGb * _GB)])).Should().Equal(expected);

  [TestCase("smb://admin:hunter2@nas")]
  [TestCase("https://admin:hunter2@nas/share")]
  [TestCase("https://nas/share?sig=hunter2")]
  [Category("Exception")]
  public void Build_GivenARemoteAddress_ThenItsSecretIsNotInTheAnswer(string address)
    => _Build(_AllTwice(), [_Member(_a), _Member(_b, online: false)], pathB: address).GetRawText().Should().NotContain("hunter2");
}
