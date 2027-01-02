using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace DivisonM.Vfs;

/// <summary>
/// Gives what a pool root mounts writes on a member to the user it is mounted for (FR-MOUNT-OWNER). That user may put links
/// into the member's folder, so the owner changes only for what really lies in there, asked of the open file and not of its path.
/// </summary>
internal sealed class MemberOwner(string root, (uint Uid, uint Gid) owner) {

  public void Give(SafeFileHandle handle) {
    if (!OperatingSystem.IsLinux() || _PlaceOf(handle) is not { } place || this._Root() is not { } member)
      return;

    if (place.StartsWith(member.TrimEnd('/') + "/", StringComparison.Ordinal))
      _ = fchown(handle, owner.Uid, owner.Gid); // a filesystem that knows no owners refuses; the file is as good without
  }

  public void Give(string path) {
    if (!OperatingSystem.IsLinux())
      return;

    using var handle = _Open(path);
    if (!handle.IsInvalid)
      this.Give(handle);
  }

  private string? _Root() {
    using var handle = _Open(root);
    return handle.IsInvalid ? null : _PlaceOf(handle);
  }

  private static string? _PlaceOf(SafeFileHandle handle) => new FileInfo($"/proc/self/fd/{handle.DangerousGetHandle()}").LinkTarget;

  private static SafeFileHandle _Open(string path) => open(path, _NONBLOCK | _CLOEXEC);

  private const int _NONBLOCK = 0x800, _CLOEXEC = 0x80000; // O_RDONLY is 0

  [DllImport("libc", SetLastError = true)]
  private static extern SafeFileHandle open([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);

  [DllImport("libc", SetLastError = true)]
  private static extern int fchown(SafeFileHandle handle, uint uid, uint gid);

}
