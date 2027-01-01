using System.Text.Json;
using DivisonM.Vfs.Changes;
using FluentAssertions;
using NUnit.Framework;

namespace DivisonM.Vfs.Tests.Unit.Changes;

/// <summary>What the change log says about an edited pool: each setting with its old and new value, and no secret.</summary>
[TestFixture]
[Category("Unit")]
public class ManifestChangesTests {

  private static readonly Guid _a = Guid.NewGuid(), _b = Guid.NewGuid();

  private static PoolManifest _Pool(string? defaults = null, params PoolMemberDefinition[] members) => new() {
    PoolId = Guid.NewGuid(), Name = "p",
    Defaults = defaults == null ? null : JsonSerializer.Deserialize<JsonElement>(defaults),
    Members = members.Length > 0 ? members : [new() { MemberId = _a, Path = "/mnt/a" }],
  };

  private static string[] _Between(PoolManifest old, PoolManifest now)
    => [.. ManifestChanges.Between(old, now).Select(n => $"{n.Kind} {n.What}{(n.Member == null ? "" : "@" + n.Member)}: {n.Old ?? "-"} > {n.New ?? "-"}")];

  [Test]
  [Category("HappyPath")]
  public void Between_GivenChangedSettings_ThenEachIsNamedWithBothValues()
    => _Between(
      _Pool("""{"duplication":1,"write":{"policy":"write-back","striping":true},"folders":{"a/**":{"duplication":3}}}"""),
      _Pool("""{"duplication":2,"write":{"policy":"deferred","striping":true},"trash":{"enabled":true}}"""))
      .Should().BeEquivalentTo("Setting duplication: 1 > 2", "Setting write.policy: write-back > deferred", "Setting folders.a/**.duplication: 3 > -", "Setting trash.enabled: - > true");

  [Test]
  [Category("EdgeCase")]
  public void Between_GivenTheSameInAnotherOrder_ThenThereIsNothing()
    => _Between(_Pool("""{"a":1,"b":{"c":[1, 2]}}"""), _Pool("""{ "b": {"c":[1,2]}, "a": 1 }""")).Should().BeEmpty();

  [Test]
  [Category("EdgeCase")]
  public void Between_GivenAValueBecomesAnObject_ThenBothAreNamed()
    => _Between(_Pool("""{"cache":"4GiB"}"""), _Pool("""{"cache":{"size":"8GiB"}}""")).Should().BeEquivalentTo("Setting cache: 4GiB > -", "Setting cache.size: - > 8GiB");

  [Test]
  [Category("Exception")]
  public void Between_GivenSecretsInTheSettings_ThenTheirValuesAreHidden() {
    var notes = _Between(
      _Pool("""{"remote":{"password":"alt"}}"""),
      _Pool("""{"remote":{"password":"geheim"},"credentials":{"x":"geheim"},"list":[{"token":"geheim"}],"url":"ftp://u:geheim@h/x","urls":["ftp://u:geheim@h/x"]}"""));

    notes.Should().HaveCount(5).And.NotContain(n => n.Contains("geheim") || n.Contains("alt"));
    notes.Should().Contain("Setting remote.password: (hidden) > (hidden)", "that it changed is worth an entry");
  }

  [Test]
  [Category("HappyPath")]
  public void Between_GivenAShareWithAPassword_WhenAddedLimitedAndRemoved_ThenThePasswordIsNowhere() {
    var share = new PoolMemberDefinition { MemberId = _b, Path = "ftp://anna:geheim@nas/media", Credential = "cred-ref:nas", Network = true };
    var (without, with) = (_Pool(), _Pool(null, new() { MemberId = _a, Path = "/mnt/a" }, share));
    var limited = with with { Members = [with.Members[0], share with { Limits = new() { MaxThroughput = 20 << 20 }, MaxThroughput = 20 << 20, ReserveBytes = 5 }] };

    _Between(without, with).Should().Equal("MemberAdded @media: - > ftp://nas/media (capacity, credential nas)");
    _Between(with, limited).Should().BeEquivalentTo("Limit maxThroughput@media: - > 20971520", "Limit reserveBytes@media: - > 5");
    _Between(with, without).Should().Equal("MemberRemoved @media: ftp://nas/media > -");
  }

  [Test]
  [Category("Exception")]
  public void Between_GivenAnOldManifestHoldsTheSecretAsReference_ThenItIsHidden()
    => _Between(_Pool(), _Pool(null, new() { MemberId = _a, Path = "/mnt/a" }, new() { MemberId = _b, Path = "ftp://nas/x", Credential = "geheim" }))
      .Should().Equal("MemberAdded @x: - > ftp://nas/x (capacity, credential (hidden))");

  [Test]
  [Category("HappyPath")]
  public void Between_GivenAMemberTookAnothersPlace_ThenItIsOneEntry() {
    PoolMemberDefinition old = new() { MemberId = _a, Path = "/mnt/a" }, fresh = new() { MemberId = _b, Path = "/mnt/b" };

    ManifestChanges.Between(_Pool(null, old, fresh), _Pool(null, fresh), replacedBy: _b)
      .Should().Equal(new ChangeNote(ChangeKind.MemberReplaced, Old: "/mnt/a", New: "/mnt/b", Member: "a", MemberId: _a));
  }

  [Test]
  [Category("EdgeCase")]
  public void Between_GivenAHugeDocument_ThenTheRestIsSummedUp() {
    var settings = JsonSerializer.Serialize(Enumerable.Range(0, 1000).ToDictionary(i => $"s{i}", i => i));

    var notes = ManifestChanges.Between(_Pool(), _Pool(settings));

    notes.Should().HaveCount(201);
    notes[^1].What.Should().Be("800 more");
  }
}
