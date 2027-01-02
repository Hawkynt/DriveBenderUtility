using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace DivisonM.Vfs;

/// <summary>
/// The operating-system calls behind the space-saving capabilities of a local member
/// (docs/SpaceSavings.md): hard links, block cloning, sparse ranges, link counts and allocated size.
/// .NET exposes none of them. Every call reports failure instead of throwing for "not supported
/// here", so a caller can fall back; a real I/O error still surfaces as an exception.
/// </summary>
internal static class SpaceNative {

  #region what a volume can do

  /// <summary>What the filesystem behind <paramref name="rootPath"/> supports; probed once per member.</summary>
  public static BackendCaps CapabilitiesOf(string rootPath, string probeFolder) {
    try {
      return OperatingSystem.IsWindows() ? _WindowsCapabilities(rootPath)
        : OperatingSystem.IsLinux() ? _LinuxCapabilities(probeFolder)
        : BackendCaps.None;
    } catch (Exception e) when (e is IOException or UnauthorizedAccessException or DllNotFoundException or EntryPointNotFoundException) {
      return BackendCaps.None;
    }
  }

  private const uint _FILE_SUPPORTS_SPARSE_FILES = 0x00000040;
  private const uint _FILE_SUPPORTS_HARD_LINKS = 0x00400000;
  private const uint _FILE_SUPPORTS_BLOCK_REFCOUNTING = 0x08000000;

  private static BackendCaps _WindowsCapabilities(string rootPath) {
    var volume = Path.GetPathRoot(Path.GetFullPath(rootPath));
    if (string.IsNullOrEmpty(volume))
      return BackendCaps.None;

    if (!volume.EndsWith('\\'))
      volume += "\\";
    if (!GetVolumeInformationW(volume, null, 0, out _, out _, out var flags, null, 0))
      return BackendCaps.None;

    var caps = BackendCaps.None;
    if ((flags & _FILE_SUPPORTS_HARD_LINKS) != 0)
      caps |= BackendCaps.HardLinks;
    if ((flags & _FILE_SUPPORTS_SPARSE_FILES) != 0)
      caps |= BackendCaps.Sparse;
    if ((flags & _FILE_SUPPORTS_BLOCK_REFCOUNTING) != 0)
      caps |= BackendCaps.BlockClone;
    return caps;
  }

  /// <summary>Linux has no one call that says what a filesystem supports, so each capability is tried once on a probe file.</summary>
  private static BackendCaps _LinuxCapabilities(string probeFolder) {
    Directory.CreateDirectory(probeFolder);
    var source = Path.Combine(probeFolder, "space-probe-" + Guid.NewGuid().ToString("N"));
    var link = source + ".link";
    var clone = source + ".clone";
    var caps = BackendCaps.None;
    try {
      File.WriteAllBytes(source, new byte[64 * 1024]);
      if (TryHardLink(source, link))
        caps |= BackendCaps.HardLinks;
      if (TryClone(source, clone))
        caps |= BackendCaps.BlockClone;
      if (TryPunchHole(source, 0, 64 * 1024))
        caps |= BackendCaps.Sparse;
    } finally {
      foreach (var file in new[] { source, link, clone })
        try {
          File.Delete(file);
        } catch (IOException) {
        }
    }

    return caps;
  }

  #endregion

  #region hard links and link counts

  public static bool TryHardLink(string existingPath, string newPath)
    => OperatingSystem.IsWindows() ? CreateHardLinkW(newPath, existingPath, IntPtr.Zero) : link(existingPath, newPath) == 0;

  public static int LinkCount(string path) {
    if (OperatingSystem.IsWindows()) {
      using var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
      return GetFileInformationByHandle(handle, out var info) ? (int)info.NumberOfLinks : 1;
    }

    return OperatingSystem.IsLinux() && _Statx(path) is { } statx ? (int)statx.Links : 1;
  }

  #endregion

  #region block cloning

  /// <summary>Creates <paramref name="targetPath"/> as a block-sharing clone of <paramref name="sourcePath"/>; false when the filesystem cannot.</summary>
  public static bool TryClone(string sourcePath, string targetPath) {
    try {
      using var source = File.OpenHandle(sourcePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
      using var target = File.OpenHandle(targetPath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
      var cloned = OperatingSystem.IsWindows() ? _WindowsClone(source, target, RandomAccess.GetLength(source))
        : OperatingSystem.IsLinux() && ioctl((int)target.DangerousGetHandle(), _FICLONE, (int)source.DangerousGetHandle()) == 0;
      if (cloned)
        return true;
    } catch (IOException) {
      // fall through: whatever was created is removed below
    }

    try {
      File.Delete(targetPath);
    } catch (IOException) {
    }

    return false;
  }

  private const ulong _FICLONE = 0x40049409;
  private const uint _FSCTL_DUPLICATE_EXTENTS_TO_FILE = 0x00098344;
  private const uint _FSCTL_SET_SPARSE = 0x000900C4;
  private const uint _FSCTL_SET_ZERO_DATA = 0x000980C8;

  /// <summary>ReFS block cloning: the target must be as long as the source, and ranges must cover whole clusters.</summary>
  private static bool _WindowsClone(SafeFileHandle source, SafeFileHandle target, long length) {
    RandomAccess.SetLength(target, length);
    if (length == 0)
      return true;

    const long chunk = 1L << 30; // the call copies at most a few GiB at once
    for (long offset = 0; offset < length; offset += chunk) {
      var count = Math.Min(chunk, length - offset);
      var request = new DuplicateExtentsData { FileHandle = source.DangerousGetHandle(), SourceFileOffset = offset, TargetFileOffset = offset, ByteCount = _RoundUp(count, 64 * 1024) };
      if (!DeviceIoControl(target, _FSCTL_DUPLICATE_EXTENTS_TO_FILE, ref request, Marshal.SizeOf<DuplicateExtentsData>(), IntPtr.Zero, 0, out _, IntPtr.Zero))
        return false;
    }

    RandomAccess.SetLength(target, length); // the last range was rounded up to whole clusters
    return true;
  }

  private static long _RoundUp(long value, long unit) => (value + unit - 1) / unit * unit;

  #endregion

  #region sparse ranges

  /// <summary>Releases [offset, offset+length) to the filesystem; the range then reads as zeros and the size is unchanged.</summary>
  public static bool TryPunchHole(string path, long offset, long length) {
    using var handle = File.OpenHandle(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
    if (OperatingSystem.IsWindows()) {
      if (!DeviceIoControl(handle, _FSCTL_SET_SPARSE, IntPtr.Zero, 0, IntPtr.Zero, 0, out _, IntPtr.Zero))
        return false;

      var zero = new ZeroDataInformation { FileOffset = offset, BeyondFinalZero = offset + length };
      return DeviceIoControl(handle, _FSCTL_SET_ZERO_DATA, ref zero, Marshal.SizeOf<ZeroDataInformation>(), IntPtr.Zero, 0, out _, IntPtr.Zero);
    }

    const int punchHoleKeepSize = 0x02 | 0x01; // FALLOC_FL_PUNCH_HOLE | FALLOC_FL_KEEP_SIZE
    return OperatingSystem.IsLinux() && fallocate((int)handle.DangerousGetHandle(), punchHoleKeepSize, offset, length) == 0;
  }

  /// <summary>Takes the room for [offset, offset+length) without changing content or size; false when the filesystem cannot.</summary>
  public static bool TryReserveRoom(SafeFileHandle handle, long offset, long length) {
    if (!OperatingSystem.IsLinux())
      return false;

    const int keepSize = 0x01; // FALLOC_FL_KEEP_SIZE
    const int interrupted = 4, tooBig = 27, noSpace = 28, notImplemented = 38, notSupported = 95, overQuota = 122;
    while (fallocate((int)handle.DangerousGetHandle(), keepSize, offset, length) != 0)
      switch (Marshal.GetLastPInvokeError()) {
        case interrupted:
          continue;
        case notSupported or notImplemented:
          return false;
        case noSpace or overQuota or tooBig: // too big for a file of this filesystem: it has no room for it either
          throw new PoolFsException(PoolFsError.NoSpace, $"No room for {length:N0} more bytes");
        case var error:
          throw new PoolFsException(PoolFsError.IoError, $"Reserving room failed: {Marshal.GetPInvokeErrorMessage(error)}");
      }

    return true;
  }

  private const ulong _FS_IOC_FIEMAP = 0xC020660B;
  private const int _FIEMAP_HEADER = 32, _FIEMAP_EXTENT = 56, _FIEMAP_BATCH = 256;

  /// <summary>
  /// The blocks of [offset, offset+length) the file has no room for, or null when the filesystem does
  /// not say (tmpfs). Not SEEK_HOLE: that calls room taken but not written a hole too.
  /// </summary>
  public static IReadOnlyList<(long Offset, long Length)>? MissingRoom(SafeFileHandle handle, string path, long offset, long length) {
    if (!OperatingSystem.IsLinux() || _Statx(path) is not { BlockSize: > 0 } statx)
      return null;

    // a hole is filled in whole blocks, so it is named, and made again, in whole blocks
    long block = statx.BlockSize;
    var start = offset / block * block;
    var end = offset + length > long.MaxValue - block ? long.MaxValue / block * block : (offset + length + block - 1) / block * block;

    var missing = _Unmapped(handle, start, end, sync: false);

    // Before anything inside the file is called a hole, and perhaps made one again, what is still on its
    // way to the disk has to be there: no filesystem can then have left it out of its answer.
    return missing is { Count: > 0 } && missing[0].Offset < RandomAccess.GetLength(handle) ? _Unmapped(handle, start, end, sync: true) : missing;
  }

  private static List<(long Offset, long Length)>? _Unmapped(SafeFileHandle handle, long start, long end, bool sync) {
    var missing = new List<(long, long)>();
    var buffer = new byte[_FIEMAP_HEADER + _FIEMAP_BATCH * _FIEMAP_EXTENT];
    var position = start;
    while (position < end) {
      Array.Clear(buffer);
      BitConverter.TryWriteBytes(buffer.AsSpan(0), position);
      BitConverter.TryWriteBytes(buffer.AsSpan(8), end - position);
      BitConverter.TryWriteBytes(buffer.AsSpan(16), sync ? 1u : 0u); // FIEMAP_FLAG_SYNC
      BitConverter.TryWriteBytes(buffer.AsSpan(24), _FIEMAP_BATCH);
      if (ioctl((int)handle.DangerousGetHandle(), _FS_IOC_FIEMAP, buffer) != 0)
        return null;

      var count = BitConverter.ToInt32(buffer, 20);
      var before = position;
      for (var i = 0; i < count; ++i) {
        var extent = _FIEMAP_HEADER + i * _FIEMAP_EXTENT;
        var from = BitConverter.ToInt64(buffer, extent);
        if (from > position)
          missing.Add((position, Math.Min(from, end) - position));
        position = Math.Max(position, from + BitConverter.ToInt64(buffer, extent + 16));
      }

      if (count == _FIEMAP_BATCH && position > before)
        continue;

      if (position < end)
        missing.Add((position, end - position));
      break;
    }

    return missing;
  }

  /// <summary>Bytes the file occupies on disk, or -1 when the platform cannot say.</summary>
  public static long AllocatedBytes(string path) {
    if (OperatingSystem.IsWindows()) {
      var low = GetCompressedFileSizeW(path, out var high);
      return low == 0xFFFFFFFF && Marshal.GetLastWin32Error() != 0 ? -1 : ((long)high << 32) | low;
    }

    return OperatingSystem.IsLinux() && _Statx(path) is { } statx ? (long)statx.Blocks * 512 : -1;
  }

  #endregion

  #region Windows declarations

  // Pack = 4: the three FILETIMEs are pairs of DWORDs, 4-byte aligned. Declared as longs without it,
  // each is padded to 8 and every field after the first shifts — the link count read back as 1114112.
  [StructLayout(LayoutKind.Sequential, Pack = 4)]
  private struct ByHandleFileInformation {
    public uint FileAttributes;
    public long CreationTime, LastAccessTime, LastWriteTime;
    public uint VolumeSerialNumber, FileSizeHigh, FileSizeLow, NumberOfLinks, FileIndexHigh, FileIndexLow;
  }

  [StructLayout(LayoutKind.Sequential)]
  private struct DuplicateExtentsData {
    public IntPtr FileHandle;
    public long SourceFileOffset, TargetFileOffset, ByteCount;
  }

  [StructLayout(LayoutKind.Sequential)]
  private struct ZeroDataInformation {
    public long FileOffset, BeyondFinalZero;
  }

  [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
  private static extern bool GetVolumeInformationW(string rootPathName, char[]? volumeName, int volumeNameSize,
    out uint serialNumber, out uint maxComponentLength, out uint fileSystemFlags, char[]? fileSystemName, int fileSystemNameSize);

  [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
  private static extern bool CreateHardLinkW(string fileName, string existingFileName, IntPtr securityAttributes);

  [DllImport("kernel32.dll", SetLastError = true)]
  private static extern bool GetFileInformationByHandle(SafeFileHandle file, out ByHandleFileInformation information);

  [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
  private static extern uint GetCompressedFileSizeW(string fileName, out uint fileSizeHigh);

  [DllImport("kernel32.dll", SetLastError = true)]
  private static extern bool DeviceIoControl(SafeFileHandle device, uint controlCode, IntPtr inBuffer, int inSize,
    IntPtr outBuffer, int outSize, out int returned, IntPtr overlapped);

  [DllImport("kernel32.dll", SetLastError = true)]
  private static extern bool DeviceIoControl(SafeFileHandle device, uint controlCode, ref DuplicateExtentsData inBuffer, int inSize,
    IntPtr outBuffer, int outSize, out int returned, IntPtr overlapped);

  [DllImport("kernel32.dll", SetLastError = true)]
  private static extern bool DeviceIoControl(SafeFileHandle device, uint controlCode, ref ZeroDataInformation inBuffer, int inSize,
    IntPtr outBuffer, int outSize, out int returned, IntPtr overlapped);

  #endregion

  #region Linux declarations

  private readonly record struct StatxResult(uint BlockSize, uint Links, ulong Blocks);

  /// <summary>
  /// statx, not stat: struct stat's layout differs between architectures, statx's is fixed — the
  /// block size at byte 4, the link count at byte 16, the 512-byte block count at byte 48.
  /// </summary>
  private static StatxResult? _Statx(string path) {
    const int atFdCwd = -100;
    const uint statxNlink = 0x004, statxBlocks = 0x400;
    var buffer = new byte[256];
    if (statx(atFdCwd, path, 0, statxNlink | statxBlocks, buffer) != 0)
      return null;

    return new(BitConverter.ToUInt32(buffer, 4), BitConverter.ToUInt32(buffer, 16), BitConverter.ToUInt64(buffer, 48));
  }

  [DllImport("libc", SetLastError = true)]
  private static extern int link(string oldPath, string newPath);

  [DllImport("libc", SetLastError = true)]
  private static extern int ioctl(int fd, ulong request, int argument);

  [DllImport("libc", SetLastError = true)]
  private static extern int ioctl(int fd, ulong request, byte[] argument);

  [DllImport("libc", SetLastError = true)]
  private static extern int fallocate(int fd, int mode, long offset, long length);

  [DllImport("libc", SetLastError = true)]
  private static extern int statx(int dirFd, string path, int flags, uint mask, byte[] buffer);

  #endregion

}
