namespace DivisonM.Vfs.Engine;

/// <summary>Opaque handle to an open node, stable for the mount session.</summary>
public readonly record struct NodeHandle(long Value) {
  public static readonly NodeHandle Invalid = new(0);
}

public enum NodeKind {
  File,
  Directory,
}

[Flags]
public enum CreateFlags {
  None = 0,
  Exclusive = 1,
  Truncate = 2,
}

[Flags]
public enum AccessMode {
  Read = 1,
  Write = 2,
  ReadWrite = Read | Write,
}

[Flags]
public enum ShareMode {
  None = 0,
  Read = 1,
  Write = 2,
  Delete = 4,
}

[Flags]
public enum RenameFlags {
  None = 0,
  ReplaceExisting = 1,
}

public enum WriteMode {
  Normal,
  Append,
}

public sealed record DirEntry(string Name, NodeKind Kind, long Length, DateTime CreationTimeUtc, DateTime LastWriteTimeUtc);

/// <summary>Pool aggregate for StatFs (FR-STAT): duplication-aware, reserve-adjusted, shared volumes de-duplicated.</summary>
public sealed record FsStatistics(long BytesTotal, long BytesFree, int BlockSize);

public sealed record FileMetaPatch(DateTime? CreationTimeUtc = null, DateTime? LastWriteTimeUtc = null, FileAttributes? Attributes = null,
  UnixFileMode? Permissions = null);

public sealed record MountOptions(string Target, bool ReadOnly = false, string? VolumeLabel = null);

/// <summary>
/// The single VFS surface both platform adapters call (§6.2, CMP-VFS). Backend-neutral,
/// POSIX-ish; Win32-only concepts map in the adapter. Every failure is a
/// <see cref="PoolFsException"/> carrying a stable <see cref="PoolFsError"/> (FR-ERRNO).
/// </summary>
public interface IPoolFileSystem : IDisposable {
  void Mount(MountOptions options);
  void Unmount();

  FileMeta GetAttributes(string path);
  void SetAttributes(string path, FileMetaPatch patch);
  IReadOnlyList<DirEntry> ReadDirectory(string path);

  NodeHandle Create(string path, NodeKind kind, CreateFlags flags);
  NodeHandle Open(string path, AccessMode mode, ShareMode share);
  void Rename(string from, string to, RenameFlags flags);
  void Unlink(string path);

  /// <summary>
  /// Throws exactly what <see cref="Unlink"/> would throw for this path, without deleting anything.
  ///
  /// For drivers whose delete is split in two. WinFsp asks <c>CanDelete</c> and Dokan asks
  /// <c>DeleteFile</c> — both validation only — and the removal happens later in <c>Cleanup</c>,
  /// where a callback may not let an exception escape and a failure can only be logged. Without a
  /// way to refuse at validation time, a path the engine will not delete is reported to the
  /// application as a successful delete and the file quietly stays.
  ///
  /// The default is the honest one for a backend that has nothing extra to say: nothing is refused
  /// here, and the delete itself decides.
  /// </summary>
  void RequireUnlinkable(string path) { }
  void MakeDir(string path);
  void RemoveDir(string path);

  int Read(NodeHandle handle, Span<byte> buffer, long offset);
  int Write(NodeHandle handle, ReadOnlySpan<byte> data, long offset, WriteMode mode);
  void SetLength(NodeHandle handle, long length);

  /// <summary>
  /// Takes the room for a range on every copy and grows the file to its end, or refuses and leaves
  /// both as they were: <see cref="PoolFsError.NoSpace"/>, or <see cref="PoolFsError.NotSupported"/>
  /// where a member cannot promise room (PRD § 6.2.1).
  /// </summary>
  void ReserveRoom(NodeHandle handle, long offset, long length)
    => throw new PoolFsException(PoolFsError.NotSupported, "Room cannot be reserved here");
  void Flush(NodeHandle handle);

  /// <summary>
  /// The application has closed its last handle, even if the host driver keeps the handle alive.
  ///
  /// Adapters whose driver defers the real close — WinFsp sends CLEANUP now and CLOSE only when
  /// the kernel releases the file object, often not until unmount — must call this, or every
  /// written file stays "open" forever and the background drainer and healer skip it for good.
  /// Adapters that close promptly (FUSE's <c>release</c>) need not: <see cref="Close"/> implies it.
  /// </summary>
  void MarkApplicationClosed(NodeHandle handle) {
  }

  void Close(NodeHandle handle);

  FsStatistics StatFs();
}
