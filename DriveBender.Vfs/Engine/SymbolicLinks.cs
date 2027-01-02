namespace DivisonM.Vfs.Engine;

/// <summary>
/// Symbolic links in a pool (PRD § 6.2.1). They are stored as files, so everything the pool does for
/// files holds for them too, and only who shows links has to know about them.
/// </summary>
public static class SymbolicLinks {

  public static void CreateSymbolicLink(this IPoolFileSystem pool, string path, ReadOnlySpan<byte> target) {
    var content = SymbolicLinkFile.Encode(target); // before anything is made at the name
    var handle = pool.Create(path, NodeKind.File, CreateFlags.Exclusive);
    try {
      try {
        pool.Write(handle, content, 0, WriteMode.Normal);
      } finally {
        pool.Close(handle);
      }
    } catch (Exception) {
      try {
        pool.Unlink(path); // half a link is a file nobody asked for
      } catch (PoolFsException) {
        // the reason the link could not be made is the one to report
      }

      throw;
    }
  }

  /// <summary>
  /// The target of the link at <paramref name="path"/>, or null when there is an ordinary file. One
  /// that cannot be read counts as a file: a name that cannot even be looked up cannot be removed.
  /// </summary>
  public static byte[]? ReadSymbolicLink(this IPoolFileSystem pool, string path, long length) {
    if (length != SymbolicLinkFile.FileLength)
      return null;

    try {
      var handle = pool.Open(path, AccessMode.Read, ShareMode.Read | ShareMode.Write);
      try {
        var content = new byte[SymbolicLinkFile.FileLength];
        var read = 0;
        while (read < content.Length && pool.Read(handle, content.AsSpan(read), read) is > 0 and var got)
          read += got;

        return SymbolicLinkFile.TryDecode(content.AsSpan(0, read));
      } finally {
        pool.Close(handle);
      }
    } catch (IOException) {
      return null;
    }
  }

}
