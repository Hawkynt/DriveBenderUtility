namespace DivisonM.Vfs;

/// <summary>Capabilities a storage backend declares; the engine adapts to gaps (FR-CAP-ADAPT).</summary>
[Flags]
public enum BackendCaps {
  None = 0,
  RandomRead = 1,
  RandomWrite = 2,
  AtomicRename = 4,
  DurableFlush = 8,
  List = 16,
  Delete = 32,
  Timestamps = 64,
  ServerCredentials = 128,

  /// <summary>The member's storage keeps a POSIX mode, so one set on the pool survives on it.</summary>
  Permissions = 256,

  /// <summary>Two names can share one file (a hard link). Shared names share their metadata too — times, mode, attributes.</summary>
  HardLinks = 512,

  /// <summary>
  /// A file can be cloned without copying its data: the clone shares the blocks and gets copies of
  /// them only when either side is written (ReFS/Dev Drive block cloning, Btrfs/XFS reflinks). Each
  /// name keeps its own metadata.
  /// </summary>
  BlockClone = 1024,

  /// <summary>Ranges of zeros can be released to the filesystem (sparse files), keeping the file's content and size.</summary>
  Sparse = 2048,
}

/// <summary>
/// Byte-range and placement primitives over one pool member (CMP-IO). Core is
/// file-granular; the engine talks to members exclusively through this contract so the
/// whole engine runs against an in-memory fake in tests (TST-FAKE).
/// </summary>
public interface IVolumeIO {
  Guid MemberId { get; }
  string DisplayName { get; }

  /// <summary>Identity of the underlying physical volume — the failure domain (SAFE-PHYS).</summary>
  string PhysicalVolumeId { get; }

  bool IsOnline { get; }
  long BytesFree { get; }
  long BytesTotal { get; }
  BackendCaps Caps { get; }

  /// <summary>
  /// Whether THIS member's storage tells <c>Report.txt</c> and <c>REPORT.TXT</c> apart.
  ///
  /// It is a property of the backend, not of the host: an NTFS volume or an SMB share mounted
  /// under Linux is case-insensitive on a platform that is not. The engine's internal maps key on
  /// the platform (<see cref="PoolPaths.PathComparison"/>), but one decision cannot be taken that
  /// way — a rename that differs from its target only in case. Where the backend folds the two
  /// names into one file, "delete the old target, then rename onto it" deletes the file being
  /// renamed. So that path asks the member instead of assuming.
  /// </summary>
  bool IsCaseSensitive => !OperatingSystem.IsWindows();

  /// <summary>
  /// True when an operation on this member PARKS the calling thread for a network round trip.
  /// Every cloud provider behind the whole-file backend is sync-over-async (the driver callbacks
  /// are synchronous, so the engine cannot be async end to end), which means each in-flight
  /// remote read holds a thread for its whole latency. Run on the shared thread pool, a handful
  /// of concurrent reads against a slow remote park enough pool threads to stall unrelated work
  /// in the same process — including the management daemon that has to stay responsive. The
  /// engine routes work touching such a member onto its own bounded threads instead.
  /// Local and UNC members answer false: their blocking is the OS cache and a disk queue.
  /// </summary>
  bool BlocksCallingThread => false;

  /// <summary>
  /// Releases anything cached that is no longer in use — pooled OS handles above all.
  ///
  /// Called periodically by the background scheduler, because "release it on the next request"
  /// is not good enough for a resource the OS counts: a pool that goes quiet keeps its members'
  /// files open indefinitely, and an open handle makes the volume BUSY. The user then cannot
  /// safely remove the disk, and Windows refuses to eject it, for no reason anyone can see.
  /// </summary>
  void ReleaseIdleResources() {
  }

  Stream OpenRead(string relativePath, bool shadow);

  /// <summary>Opens for positional writes; the returned stream's Flush is a durability barrier where <see cref="BackendCaps.DurableFlush"/> is declared.</summary>
  Stream OpenWrite(string relativePath, bool shadow, bool create);

  void Truncate(string relativePath, bool shadow, long length);
  void Delete(string relativePath, bool shadow);
  void EnsureFolder(string relativeFolder, bool shadow);
  void DeleteFolder(string relativeFolder, bool shadow);

  /// <summary>
  /// Renames a folder subtree in the primary namespace (FR-RENAME for directories). The
  /// on-disk shadow folders live inside their parent folder, so they travel with the subtree.
  /// </summary>
  void RenameFolder(string fromRelativeFolder, string toRelativeFolder);

  /// <summary>
  /// Atomically publishes staged content: the temp name (written under
  /// *.TEMP.$DRIVEBENDER) replaces the final name in one rename (SAFE-ATOMIC). The only
  /// way new content ever becomes visible.
  /// </summary>
  void AtomicReplace(string tempRelative, string finalRelative, bool shadow);

  /// <summary>Metadata of one physical file, or null when it does not exist.</summary>
  FileMeta? Stat(string relativePath, bool shadow);

  bool FileExists(string relativePath, bool shadow);
  bool FolderExists(string relativeFolder, bool shadow);
  IEnumerable<VolumeEntry> List(string relativeFolder, bool shadow);
  void SetTimestamps(string relativePath, bool shadow, DateTime? creationTimeUtc, DateTime? lastWriteTimeUtc);

  /// <summary>
  /// Applies a POSIX mode to one copy, where the member's storage keeps one.
  ///
  /// Defaulted to a no-op so a backend with no notion of permissions — an object store, a WebDAV
  /// share — is unaffected, and declares <see cref="BackendCaps.Permissions"/> only if it means it.
  /// The engine asks every copy, so a duplicated file is not private on one member and readable on
  /// another.
  /// </summary>
  void SetPermissions(string relativePath, bool shadow, UnixFileMode mode) { }

  /// <summary>
  /// Stamps a FOLDER's times, where the member's storage keeps them.
  ///
  /// Separate from <see cref="SetTimestamps"/> because a folder resolves to a different physical
  /// path and needs a different call on every OS, and because copy engines stamp every folder they
  /// create: Explorer, robocopy, <c>cp -a</c> and <c>rsync -a</c> all do it, and refusing it fails
  /// the whole copy. The default does nothing, which is right for object stores — they have no
  /// folders to stamp — and wrong for any decorator, which must forward it explicitly.
  /// </summary>
  void SetFolderTimestamps(string relativeFolder, DateTime? creationTimeUtc, DateTime? lastWriteTimeUtc) { }

  // ---- space savings (docs/SpaceSavings.md). Every default declines, which is right for storage
  // that cannot do these things and WRONG for any decorator: a decorator that inherits them reports a
  // shared file as unshared, and the engine then writes through a link into somebody else's file.

  /// <summary>How many names share this file's data (1 unless hard-linked).</summary>
  int LinkCount(string relativePath, bool shadow) => 1;

  /// <summary>Gives <paramref name="existing"/>'s file a second name; false when this storage cannot.</summary>
  bool TryHardLink(string existingRelative, bool existingShadow, string newRelative, bool newShadow) => false;

  /// <summary>Makes <paramref name="targetRelative"/> a block-sharing clone of the source; false when this storage cannot.</summary>
  bool TryClone(string sourceRelative, bool sourceShadow, string targetRelative, bool targetShadow) => false;

  /// <summary>Releases a range of zeros to the filesystem, keeping content and size; false when this storage cannot.</summary>
  bool TryPunchHole(string relativePath, bool shadow, long offset, long length) => false;

  /// <summary>
  /// Takes the room for a range of the file, past its end too, and changes neither content nor size.
  /// False when this storage cannot; <see cref="PoolFsError.NoSpace"/> when there is too little room,
  /// where part of it may have been taken: <see cref="Truncate"/> to the file's own length gives it back.
  /// </summary>
  bool TryReserveRoom(string relativePath, bool shadow, long offset, long length) => false;

  /// <summary>
  /// The parts of a range that the file has no room for yet, holes inside it and what lies past its
  /// end, in order and widened to whole blocks; null when this storage cannot say. Room that is taken
  /// but not written yet is not missing.
  /// </summary>
  IReadOnlyList<(long Offset, long Length)>? MissingRoom(string relativePath, bool shadow, long offset, long length) => null;

  /// <summary>Bytes the file actually occupies on the storage, or -1 when unknown.</summary>
  long AllocatedBytes(string relativePath, bool shadow) => -1;

  /// <summary>
  /// Reports changes made to the member's files by anyone, the pool or not, until disposed: the
  /// pool path of each changed file or folder (see <see cref="PoolPaths.FromPhysical"/>), or null
  /// when the member cannot tell what changed (its notifications overflowed). Reports may arrive
  /// late, so a caller treats them as a hint on top of its own checks. Null when the member cannot
  /// watch at all.
  /// </summary>
  IDisposable? WatchChanges(Action<string?> changed) => null;
}

/// <summary>Descriptor a backend needs to open a member (path/URI, tuning, credential reference).</summary>
public sealed record MemberDescriptor(
  Guid MemberId,
  string DisplayName,
  string Path,
  string? CredentialReference = null,
  TimeSpan? Timeout = null,
  int Retries = 0
);

/// <summary>
/// Resolves credential references (e.g. "cred-ref:MyPool-server") from the OS credential
/// store; secrets never live in a manifest, log, or metric (SEC-CRED).
/// </summary>
public interface ICredentialResolver {
  NetworkCredential? Resolve(string credentialReference);
}

public sealed record NetworkCredential(string UserName, string Secret);

/// <summary>Factory for <see cref="IVolumeIO"/> implementations, keyed by URI scheme (§6.1).</summary>
public interface IVolumeIOBackend {
  string Scheme { get; }
  BackendCaps Caps { get; }
  IVolumeIO Open(MemberDescriptor member, ICredentialResolver? credentials);
}
