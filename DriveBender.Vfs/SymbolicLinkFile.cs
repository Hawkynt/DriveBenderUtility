using System.Security.Cryptography;
using System.Text;

namespace DivisonM.Vfs;

/// <summary>
/// The file a symbolic link is stored as (PRD § 6.2.1): the format of Minshall and French, as the SMB
/// clients of Linux (<c>mfsymlinks</c>) and macOS use it. Written from its description in the Samba
/// wiki ("UNIX Extensions"); the constants agree with <c>fs/smb/client/link.c</c> of Linux.
/// </summary>
public static class SymbolicLinkFile {

  public const int MaxTargetLength = 1024;

  /// <summary>Every link file has this size, so no other file has to be opened to tell.</summary>
  public const int FileLength = _TARGET_OFFSET + MaxTargetLength;

  private const int _LENGTH_OFFSET = 5; // "XSym\n"
  private const int _MD5_OFFSET = _LENGTH_OFFSET + 5; // "0000\n"
  private const int _TARGET_OFFSET = _MD5_OFFSET + 33; // 32 digits and "\n"

  private static ReadOnlySpan<byte> _Magic => "XSym\n"u8;

  public static byte[] Encode(ReadOnlySpan<byte> target) {
    if (target.IsEmpty || target.Length > MaxTargetLength || target.Contains((byte)0))
      throw new PoolFsException(PoolFsError.InvalidArgument, $"A link needs a target of 1 to {MaxTargetLength} bytes");

    var result = new byte[FileLength];
    result.AsSpan().Fill((byte)' ');
    _Header(target).CopyTo(result, 0);
    target.CopyTo(result.AsSpan(_TARGET_OFFSET));
    if (target.Length < MaxTargetLength)
      result[_TARGET_OFFSET + target.Length] = (byte)'\n';

    return result;
  }

  /// <summary>The target of the link this content is, or null when it is an ordinary file's.</summary>
  public static byte[]? TryDecode(ReadOnlySpan<byte> content) {
    if (content.Length != FileLength || !content.StartsWith(_Magic))
      return null;

    var length = 0;
    foreach (var digit in content.Slice(_LENGTH_OFFSET, 4)) {
      if (digit is < (byte)'0' or > (byte)'9')
        return null;

      length = length * 10 + (digit - '0');
    }

    if (length is 0 or > MaxTargetLength)
      return null;

    var target = content.Slice(_TARGET_OFFSET, length);
    return !target.Contains((byte)0) && content.StartsWith(_Header(target)) ? target.ToArray() : null;
  }

  private static byte[] _Header(ReadOnlySpan<byte> target)
    => Encoding.ASCII.GetBytes($"XSym\n{target.Length:D4}\n{Convert.ToHexStringLower(MD5.HashData(target))}\n");

}
