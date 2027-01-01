namespace DivisonM.Vfs;

/// <summary>Lets one writer at a time at the files of a directory, across processes; readers need no gate.</summary>
internal static class WriterGate {

  private static readonly TimeSpan _PATIENCE = TimeSpan.FromSeconds(5);

  /// <exception cref="IOException">Another writer did not finish in time.</exception>
  public static IDisposable Enter(string directory) {
    Directory.CreateDirectory(directory);
    var path = Path.Combine(directory, "writer.lock"); // stays: deleting it would let two in
    var since = System.Diagnostics.Stopwatch.GetTimestamp();
    while (true)
      try {
        return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
      } catch (IOException) when (System.Diagnostics.Stopwatch.GetElapsedTime(since) < _PATIENCE) {
        Thread.Sleep(10);
      }
  }
}
