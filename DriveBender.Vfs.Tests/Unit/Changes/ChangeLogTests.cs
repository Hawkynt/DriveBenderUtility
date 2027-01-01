using System.Text;
using DivisonM.Vfs.Changes;
using DivisonM.Vfs.Tests.TestSupport;
using FluentAssertions;
using NUnit.Framework;

namespace DivisonM.Vfs.Tests.Unit.Changes;

/// <summary>The change log on disk: several writers, a bounded size, and a torn line that costs itself only.</summary>
[TestFixture]
[Category("Unit")]
public class ChangeLogTests {

  private static readonly DateTime _now = new(2027, 1, 1, 12, 0, 0, DateTimeKind.Utc);
  private string _root = "";

  [SetUp]
  public void SetUp() => this._root = Directory.CreateTempSubdirectory("changes-").FullName;

  [TearDown]
  public void TearDown() => Directory.Delete(this._root, true);

  private static PoolChange _Change(string what, int second = 0) => new(_now.AddSeconds(second), new(ChangeKind.Setting, what, "1", "2", "disk", Guid.Empty), new(ChangedBy.CommandLine, "anna"));
  private string[] _Files() => [.. Directory.GetFiles(this._root, "*.jsonl").Order()];

  [Test]
  [Category("HappyPath")]
  public void Newest_GivenEntries_ThenTheyComeBackWholeTheNewestFirst() {
    new ChangeLog(this._root).Append([_Change("a \"ü\"\n🙂"), _Change("b", 1)]);
    new ChangeLog(this._root).Append([_Change("c", 2)]);

    new ChangeLog(this._root).Newest().Should().Equal(_Change("c", 2), _Change("b", 1), _Change("a \"ü\"\n🙂"));
  }

  [Test]
  [Category("EdgeCase")]
  public void Newest_GivenNothingWasLogged_ThenItIsEmpty() => new ChangeLog(Path.Combine(this._root, "none")).Newest().Should().BeEmpty();

  [TestCase("{\"T\":\"2027-01-01T12:00:00Z\",\"K\":\"Sett")]
  [TestCase("\0\0\0\0\0\0")] // what a power cut leaves on some filesystems
  [TestCase("{\"T\":\"2027-01-01T12:00:00Z\",\"K\":\"OfALaterVersion\",\"B\":\"Pool\"}\n")]
  [Category("Exception")]
  public void Append_GivenATornLine_ThenOnlyThatOneIsMissing(string torn) {
    var log = new ChangeLog(this._root);
    log.Append([_Change("a")]);
    File.AppendAllText(this._Files()[0], torn);

    log.Append([_Change("b", 1)]);

    log.Newest().Select(c => c.Note.What).Should().Equal("b", "a");
  }

  [Test]
  [Category("EdgeCase")]
  public void Append_GivenItIsFull_ThenTheOldestGoAndTheSizeStaysBounded() {
    var log = new ChangeLog(this._root, bytesPerFile: 1000, files: 3);
    for (var i = 0; i < 200; ++i)
      log.Append([_Change($"s{i}", i)]);

    this._Files().Should().HaveCount(3);
    this._Files().Sum(f => new FileInfo(f).Length).Should().BeLessThanOrEqualTo(3000);
    var kept = log.Newest().Select(c => c.Note.What).ToArray();
    kept.Should().HaveCountGreaterThan(10).And.Equal(Enumerable.Range(0, kept.Length).Select(i => $"s{199 - i}"));
  }

  [Test]
  [Category("EdgeCase")]
  public void Append_GivenManyWritersAtOnce_ThenNoEntryIsLostOrMixed() {
    Parallel.For(0, 8, new ParallelOptions { MaxDegreeOfParallelism = 8 }, w => {
      for (var i = 0; i < 25; ++i)
        new ChangeLog(this._root, bytesPerFile: 5000, files: 100).Append([_Change($"{w}/{i}")]);
    });

    new ChangeLog(this._root).Newest().Select(c => c.Note.What).Should().BeEquivalentTo(Enumerable.Range(0, 8).SelectMany(w => Enumerable.Range(0, 25).Select(i => $"{w}/{i}")));
  }

  [Test]
  [Category("EdgeCase")]
  public void Append_GivenAnEndlessValue_ThenItIsCut() {
    new ChangeLog(this._root).Append([new(_now, new(ChangeKind.Setting, "x", New: new string('x', 999) + "🙂" + new string('y', 100_000)), Actor.Dashboard)]);

    new ChangeLog(this._root).Newest().Single().Note.New.Should().Be(new string('x', 999) + "…");
  }

  [Test]
  [Category("Exception")]
  public void Record_GivenItCannotBeWritten_ThenNothingIsThrown() {
    File.WriteAllText(Path.Combine(this._root, "history"), "a file where the folder should be");

    var act = () => new ChangeRecorder(this._root, Actor.Dashboard).Record(Guid.NewGuid(), new ChangeNote(ChangeKind.Mounted));

    act.Should().NotThrow();
  }

  [Test]
  [Category("HappyPath")]
  public void Csv_GivenAwkwardTexts_ThenTheFieldsAreQuotedAndTimesAreUtc() {
    using var culture = new CultureScope("de-DE");
    var csv = ChangeCsv.Write("my, pool", [new(_now, new(ChangeKind.Setting, "a\"b", null, "x\ny"), new(ChangedBy.CommandLine, "anna"))]);

    csv.Should().Be("time (UTC),pool,change,about,member,old value,new value,by,account\r\n2027-01-01T12:00:00.000Z,\"my, pool\",Setting,\"a\"\"b\",,,\"x\ny\",CommandLine,anna\r\n");
  }

  private sealed class CultureScope : IDisposable {
    private readonly System.Globalization.CultureInfo _before = System.Globalization.CultureInfo.CurrentCulture;
    public CultureScope(string name) => System.Globalization.CultureInfo.CurrentCulture = new(name);
    public void Dispose() => System.Globalization.CultureInfo.CurrentCulture = this._before;
  }

  [Test]
  [Category("HappyPath")]
  public void Lifecycle_GivenAShareWithAPassword_WhenItsLimitIsChanged_ThenBothAreLoggedAndThePasswordIsInNoFile() {
    var host = new FakeHostEnvironment();
    var store = new ManifestStore(host);
    var lifecycle = new PoolLifecycle(host, store, new(this._root, new(ChangedBy.CommandLine, "anna")));
    var pool = lifecycle.Create("p", [new("/mnt/a")]);

    var extended = lifecycle.AddMember(pool, new("ftp://anna:geheim@nas/media"));
    lifecycle.SetMemberLimits(extended, extended.Members[1].MemberId, new() { MaxThroughput = 1 << 20 });

    var changes = ChangeLog.Of(this._root, pool.PoolId).Newest().ToArray();
    changes.Select(c => c.Note.Kind).Should().Equal(ChangeKind.Limit, ChangeKind.MemberAdded, ChangeKind.MemberAdded, ChangeKind.PoolCreated);
    changes.Should().OnlyContain(c => c.Actor == new Actor(ChangedBy.CommandLine, "anna"));
    ChangeCsv.Write("p", changes).Should().NotContain("geheim");
    foreach (var file in Directory.GetFiles(this._root, "*", SearchOption.AllDirectories))
      File.ReadAllText(file, Encoding.UTF8).Should().NotContain("geheim");
  }
}
