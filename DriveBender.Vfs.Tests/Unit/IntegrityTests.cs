using DivisonM.Vfs;
using DivisonM.Vfs.Caching;
using DivisonM.Vfs.Engine;
using DivisonM.Vfs.Tests.TestSupport;
using FluentAssertions;
using NUnit.Framework;

namespace DivisonM.Vfs.Tests.Unit;

/// <summary>Checksum DB, bit-rot repair and out-of-band reconciliation (§6.15, SAFE-OOB).</summary>
[TestFixture]
[Category("Unit")]
public class IntegrityTests {

  private static readonly Guid _pool = Guid.Parse("efefefef-0000-0000-0000-000000000009");

  private FakeVolumeIO _volume1 = null!;
  private FakeVolumeIO _volume2 = null!;
  private PoolFileSystem _fs = null!;

  [SetUp]
  public void SetUp() {
    this._volume1 = new(Guid.NewGuid(), "v1", "PHYS-1", capacity: 1L << 20);
    this._volume2 = new(Guid.NewGuid(), "v2", "PHYS-2", capacity: 1L << 20);
    var cache = new CacheInstance("i" + Guid.NewGuid().ToString("N"), new() { Size = "262144", BlockSize = "16", MetadataEntries = 1000, MetadataTtl = "1m" });
    this._fs = new(_pool, [new(this._volume1), new(this._volume2)], cache, TestConfig.Resolve("""{ "duplication": 2 }"""));
    this._fs.Mount(new(@"X:\"));
  }

  private void _CreateWithContent(string path, byte[] content) {
    var handle = this._fs.Create(path, NodeKind.File, CreateFlags.None);
    this._fs.Write(handle, content, 0, WriteMode.Normal);
    this._fs.Close(handle);
    this._fs.RunScrub(); // baseline the checksum DB
  }

  private (FakeVolumeIO holder, bool shadow) _PrimaryHolder(string path) {
    var holder = new[] { this._volume1, this._volume2 }.Single(v => v.FileExists(path, false));
    return (holder, false);
  }


  [Test]
  [Category("EdgeCase")]
  public void Scrub_GivenACopyChangedBehindThePool_ThenItsRecordedChecksumIsFlaggedNotLeftLookingFresh() {
    // The hole this closes: the engine flags a checksum when IT performs a write, but an external
    // edit happens without the engine ever being told. The entry then looks perfectly fresh while
    // its hash describes content that no longer exists, and anything reading the database later
    // would take it as authoritative.
    var content = new byte[512];
    Array.Fill(content, (byte)0x11);
    this._CreateWithContent("edited.bin", content);

    var (holder, shadow) = this._PrimaryHolder("edited.bin");
    var database = new ChecksumDatabase(holder);
    var key = PoolPaths.ToPhysical("edited.bin", shadow);
    database.Get(key).Should().NotBeNull("the baseline scrub records a checksum");
    database.Get(key)!.Stale.Should().BeFalse("nothing has happened to it yet");

    // edited on the member, behind the pool's back — size and mtime move, as any real editor does
    var replacement = new byte[600];
    Array.Fill(replacement, (byte)0x22);
    using (var stream = holder.OpenWrite("edited.bin", shadow, false)) {
      stream.SetLength(0);
      stream.Write(replacement, 0, replacement.Length);
    }

    this._fs.RunScrub();

    // whatever the scrub decided to DO about the edit, the stored checksum must no longer claim to
    // describe this file: either it was re-baselined to the new content, or it is flagged
    var after = new ChecksumDatabase(holder).Get(key);
    (after == null || after.Stale || after.Size == replacement.Length).Should().BeTrue(
      $"a checksum whose size/mtime no longer match the file must not be left looking authoritative "
      + $"— found {(after == null ? "no entry" : $"size {after.Size}, stale {after.Stale}")} for a "
      + $"{replacement.Length}-byte file");
  }
  [Test]
  [Category("HappyPath")]
  public void Scrub_GivenCleanPool_WhenScrubbed_ThenNoIssues() {
    this._CreateWithContent("clean.bin", [1, 2, 3]);
    this._fs.RunScrub().Should().BeEmpty("driver writes must never read as corruption or edits");
  }

  [Test]
  [Category("HappyPath")]
  public void Scrub_GivenSilentBitFlip_WhenScrubbed_ThenRepairedFromGoodCopyAndQuarantined() {
    this._CreateWithContent("f.bin", [1, 2, 3]);
    var (holder, shadow) = this._PrimaryHolder("f.bin");

    // content changes, (size, mtime) do not — the definition of silent corruption (SAFE-OOB case 1)
    holder.CorruptSilently("f.bin", shadow, content => content[1] = 99);

    var issues = this._fs.RunScrub();

    issues.Should().ContainSingle().Which.Kind.Should().Be(IntegrityIssueKind.BitRotRepaired);
    holder.GetContent("f.bin", shadow).Should().Equal(new byte[] { 1, 2, 3 }, "the corrupt copy is repaired from a checksum-verified copy");
    holder.FilePaths.Should().Contain(path => path.Contains("conflicts/f.bin.bitrot"), "the corrupt content is quarantined, never destroyed");

    var handle = this._fs.Open("f.bin", AccessMode.Read, ShareMode.Read);
    var buffer = new byte[3];
    this._fs.Read(handle, buffer, 0);
    buffer.Should().Equal(new byte[] { 1, 2, 3 });
    this._fs.Close(handle);
  }

  [Test]
  [Category("EdgeCase")]
  public void Scrub_GivenAllCopiesRotten_WhenScrubbed_ThenUnrecoverableAndNothingOverwritten() {
    this._CreateWithContent("f.bin", [1, 2, 3]);
    this._volume1.CorruptSilently("f.bin", this._volume1.FileExists("f.bin", false) == false, c => c[0] = 77);
    this._volume2.CorruptSilently("f.bin", this._volume2.FileExists("f.bin", false) == false, c => c[0] = 88);

    var issues = this._fs.RunScrub();

    issues.Should().ContainSingle().Which.Kind.Should().Be(IntegrityIssueKind.BitRotUnrecoverable);
    this._volume1.FilePaths.Concat(this._volume2.FilePaths).Should().NotContain(p => p.Contains("conflicts/"),
      "when no good copy exists the last data is never overwritten or moved (SAFE-OOB)");
  }

  [Test]
  [Category("HappyPath")]
  public void Scrub_GivenExternalEdit_WhenScrubbed_ThenAcceptedAndRePropagated([Values(1, -1)] int daysFromNow) {
    this._CreateWithContent("doc.txt", [1, 1, 1]);
    var (holder, shadow) = this._PrimaryHolder("doc.txt");

    // edited on another machine, or an older version restored with its time: content AND mtime are others (SAFE-OOB case 2)
    holder.CorruptSilently("doc.txt", shadow, content => content[0] = 42);
    holder.SetTimestamps("doc.txt", shadow, null, DateTime.UtcNow.AddDays(daysFromNow));

    var issues = this._fs.RunScrub();

    issues.Should().ContainSingle().Which.Kind.Should().Be(IntegrityIssueKind.ExternalEditAccepted);
    var other = new[] { this._volume1, this._volume2 }.Single(v => v != holder);
    other.GetContent("doc.txt", other.FileExists("doc.txt", true)).Should().Equal(new byte[] { 42, 1, 1 },
      "the external edit is authoritative and re-propagated (never mistaken for corruption)");

    this._fs.RunScrub().Should().BeEmpty("after acceptance the DB is refreshed — a second scrub is clean");
  }

  [Test]
  [Category("EdgeCase")]
  public void Scrub_GivenDivergentEditsOnBothCopies_WhenScrubbed_ThenConflictKeepsAllVersions() {
    this._CreateWithContent("both.txt", [5, 5]);
    var holder1 = new[] { this._volume1, this._volume2 }.Single(v => v.FileExists("both.txt", false));
    var holder2 = new[] { this._volume1, this._volume2 }.Single(v => v.FileExists("both.txt", true));

    holder1.CorruptSilently("both.txt", false, c => c[0] = 11);
    holder1.SetTimestamps("both.txt", false, null, new DateTime(2099, 1, 2, 0, 0, 0, DateTimeKind.Utc));
    holder2.CorruptSilently("both.txt", true, c => c[0] = 22);
    holder2.SetTimestamps("both.txt", true, null, new DateTime(2099, 1, 3, 0, 0, 0, DateTimeKind.Utc));

    var issues = this._fs.RunScrub();

    issues.Should().ContainSingle().Which.Kind.Should().Be(IntegrityIssueKind.Conflict);
    holder1.FilePaths.Concat(holder2.FilePaths).Should().Contain(p => p.Contains("conflicts/both.txt.conflict"),
      "divergent versions are preserved for user resolution, never auto-destroyed (SAFE-OOB case 3)");
  }

  [Test]
  [Category("EdgeCase")]
  public void Scrub_GivenAmbiguousEqualMtimeDivergence_WhenScrubbed_ThenConservativelyAConflict() {
    this._CreateWithContent("amb.txt", [7]);
    var sameTime = new DateTime(2099, 2, 1, 0, 0, 0, DateTimeKind.Utc);
    var holder1 = new[] { this._volume1, this._volume2 }.Single(v => v.FileExists("amb.txt", false));
    var holder2 = new[] { this._volume1, this._volume2 }.Single(v => v.FileExists("amb.txt", true));
    holder1.CorruptSilently("amb.txt", false, c => c[0] = 1);
    holder1.SetTimestamps("amb.txt", false, null, sameTime);
    holder2.CorruptSilently("amb.txt", true, c => c[0] = 2);
    holder2.SetTimestamps("amb.txt", true, null, sameTime);

    var issues = this._fs.RunScrub();

    issues.Should().ContainSingle().Which.Kind.Should().Be(IntegrityIssueKind.Conflict,
      "mtime can be spoofed or skewed — when unsure the scrubber keeps everything (SAFE-OOB)");
  }

  [Test]
  [Category("HappyPath")]
  public void QuickScan_GivenUnchangedFiles_WhenScanned_ThenNothingHashedOrReported() {
    this._CreateWithContent("static.bin", [3, 3]);

    this._fs.Integrity.QuickScan().Should().BeEmpty("(size, mtime) match the DB — the quick pass skips hashing (FR-OOB-MOUNT)");
  }

  [Test]
  [Category("HappyPath")]
  public void MountTimeScan_GivenMemberEditedWhileUnmounted_WhenRemounted_ThenReconciledBeforeServing() {
    this._CreateWithContent("roam.txt", [9, 9]);
    this._fs.Integrity.SaveAll();
    this._fs.Unmount();

    // the member was used elsewhere while unmounted
    var (holder, shadow) = this._PrimaryHolder("roam.txt");
    holder.CorruptSilently("roam.txt", shadow, c => c[0] = 1);
    holder.SetTimestamps("roam.txt", shadow, null, new DateTime(2099, 3, 1, 0, 0, 0, DateTimeKind.Utc));

    var cache = new CacheInstance("i2" + Guid.NewGuid().ToString("N"), new() { Size = "262144", BlockSize = "16", MetadataEntries = 1000, MetadataTtl = "1m" });
    var remounted = new PoolFileSystem(_pool, [new(this._volume1), new(this._volume2)], cache, TestConfig.Resolve("""{ "duplication": 2 }"""));
    remounted.Mount(new(@"X:\"));

    var other = new[] { this._volume1, this._volume2 }.Single(v => v != holder);
    other.GetContent("roam.txt", other.FileExists("roam.txt", true)).Should().Equal(new byte[] { 1, 9 },
      "the mount-time delta scan reconciles external edits before serving stale data (FR-OOB-MOUNT)");
  }

  [Test]
  [Category("HappyPath")]
  public void ChecksumDb_GivenPersistedDatabase_WhenReloaded_ThenSurvivesRestart() {
    this._CreateWithContent("persist.bin", [4]);
    this._fs.Integrity.SaveAll();

    this._volume1.FilePaths.Concat(this._volume2.FilePaths)
      .Should().Contain(p => p.Equals(ChecksumDatabase.DbPath, StringComparison.OrdinalIgnoreCase),
        "the checksum DB is a self-contained sidecar (SAFE-COMPAT)");

    var reloaded = new IntegrityService([this._volume1, this._volume2]);
    reloaded.ScrubAll().Should().BeEmpty("a fresh service sees the persisted baselines");
  }

  /// <summary>Whether a member holds a path as a shadow copy rather than the primary.</summary>
  private static bool _ShadowOn(FakeVolumeIO volume, string path) => !volume.FileExists(path, false);

  /// <summary>Every preserve under conflicts/ fails, as on a member whose utility folder cannot be written.</summary>
  private static void _QuarantineFailsOn(params FakeVolumeIO[] volumes) {
    foreach (var volume in volumes)
      volume.BeforeOperation = (_, path) => {
        if (path.Contains($"{PoolPaths.UtilityFolderName}/conflicts", StringComparison.OrdinalIgnoreCase))
          throw new PoolFsException(PoolFsError.IoError, "Injected: conflicts/ cannot be written");
      };
  }

  [Test]
  [Category("EdgeCase")]
  public void Scrub_GivenAStaleCopyThatCannotBeQuarantined_ThenItIsNotOverwritten() {
    // no baseline yet, so neither copy deviates from a DB entry — they only deviate from each other
    var handle = this._fs.Create("lag.txt", NodeKind.File, CreateFlags.None);
    this._fs.Write(handle, new byte[] { 1, 2, 3 }, 0, WriteMode.Normal);
    this._fs.Close(handle);
    var newer = this._volume1;
    var stale = this._volume2;
    stale.CorruptSilently("lag.txt", _ShadowOn(stale, "lag.txt"), c => c[0] = 77);
    stale.SetTimestamps("lag.txt", _ShadowOn(stale, "lag.txt"), null, new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc));
    newer.SetTimestamps("lag.txt", _ShadowOn(newer, "lag.txt"), null, new DateTime(2099, 1, 1, 0, 0, 0, DateTimeKind.Utc));
    _QuarantineFailsOn(this._volume1, this._volume2);

    var issues = this._fs.RunScrub();

    stale.GetContent("lag.txt", _ShadowOn(stale, "lag.txt")).Should().Equal(new byte[] { 77, 2, 3 },
      "a copy whose replaced content could not be preserved is not overwritten — the clock that picked the winner may be wrong (SAFE-NOLOSS)");
    issues.Should().Contain(i => i.Kind == IntegrityIssueKind.RepairDeferred, "the skipped repair is reported, not silent");
  }

  [Test]
  [Category("EdgeCase")]
  public void Scrub_GivenAnAcceptedEditWhoseReplacedCopyCannotBeQuarantined_ThenThatCopyIsNotOverwritten() {
    this._CreateWithContent("doc.txt", [1, 1, 1]);
    var (holder, shadow) = this._PrimaryHolder("doc.txt");
    holder.CorruptSilently("doc.txt", shadow, content => content[0] = 42);
    holder.SetTimestamps("doc.txt", shadow, null, new DateTime(2099, 1, 1, 0, 0, 0, DateTimeKind.Utc));
    var other = new[] { this._volume1, this._volume2 }.Single(v => v != holder);
    _QuarantineFailsOn(other);

    var issues = this._fs.RunScrub();

    other.GetContent("doc.txt", _ShadowOn(other, "doc.txt")).Should().Equal(new byte[] { 1, 1, 1 });
    issues.Should().Contain(i => i.Kind == IntegrityIssueKind.RepairDeferred);
  }

  [Test]
  [Category("EdgeCase")]
  public void Scrub_GivenTwoDifferingEditsAndAnUntouchedThirdCopy_ThenTheThirdIsQuarantinedBeforeBeingOverwritten() {
    // the untouched copy still matches its checksum, so it is no "edit" — yet the newest edit is
    // propagated over it, and the version it held is the one the other two copies replaced
    var volumes = new[] {
      new FakeVolumeIO(Guid.NewGuid(), "t1", "PHYS-T1", capacity: 1L << 20),
      new FakeVolumeIO(Guid.NewGuid(), "t2", "PHYS-T2", capacity: 1L << 20),
      new FakeVolumeIO(Guid.NewGuid(), "t3", "PHYS-T3", capacity: 1L << 20),
    };
    var cache = new CacheInstance("i3" + Guid.NewGuid().ToString("N"), new() { Size = "262144", BlockSize = "16", MetadataEntries = 1000, MetadataTtl = "1m" });
    using var fs = new PoolFileSystem(_pool, [.. volumes.Select(v => new EngineMember(v))], cache, TestConfig.Resolve("""{ "duplication": 3 }"""));
    fs.Mount(new(@"X:"));
    var original = new byte[] { 5, 6, 7, 8 };
    var handle = fs.Create("tri.txt", NodeKind.File, CreateFlags.None);
    fs.Write(handle, original, 0, WriteMode.Normal);
    fs.Close(handle);
    fs.RunScrub();
    volumes.Should().OnlyContain(v => v.FileExists("tri.txt", false) || v.FileExists("tri.txt", true), "duplication 3 puts a copy on each member");

    volumes[0].CorruptSilently("tri.txt", _ShadowOn(volumes[0], "tri.txt"), c => c[0] = 11);
    volumes[0].SetTimestamps("tri.txt", _ShadowOn(volumes[0], "tri.txt"), null, new DateTime(2099, 1, 2, 0, 0, 0, DateTimeKind.Utc));
    volumes[1].CorruptSilently("tri.txt", _ShadowOn(volumes[1], "tri.txt"), c => c[0] = 22);
    volumes[1].SetTimestamps("tri.txt", _ShadowOn(volumes[1], "tri.txt"), null, new DateTime(2099, 1, 3, 0, 0, 0, DateTimeKind.Utc));

    fs.RunScrub();

    volumes[2].FilePaths.Where(p => p.Contains("conflicts/tri.txt"))
      .Select(p => volumes[2].GetContent(p, false))
      .Should().Contain(c => c!.SequenceEqual(original), "the untouched copy's content is preserved before the newest edit replaces it (SAFE-NOLOSS)");
  }

}
