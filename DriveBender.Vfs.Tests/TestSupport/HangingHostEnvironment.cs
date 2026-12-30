using DivisonM.Vfs;

namespace DivisonM.Vfs.Tests.TestSupport;

/// <summary>A <see cref="FakeHostEnvironment"/> with one volume that can stop answering: every call on it blocks until it is released.</summary>
public sealed class HangingHostEnvironment(FakeHostEnvironment host, string volume) : IHostEnvironment, IDisposable {

  private readonly ManualResetEventSlim _answers = new(true);
  private int _calls;

  /// <summary>Calls that reached the volume, those still blocked included.</summary>
  public int Calls => Volatile.Read(ref this._calls);

  public void Hang() => this._answers.Reset();
  public void Release() => this._answers.Set();
  public void Dispose() => this._answers.Set();

  private IHostEnvironment _On(string path) {
    if (!path.StartsWith(volume, StringComparison.OrdinalIgnoreCase))
      return host;

    Interlocked.Increment(ref this._calls);
    this._answers.Wait();
    return host;
  }

  public string ConfigRoot => host.ConfigRoot;
  public IEnumerable<string> EnumerateVolumeRoots() => host.EnumerateVolumeRoots();
  public bool FileExists(string path) => this._On(path).FileExists(path);
  public bool DirectoryExists(string path) => this._On(path).DirectoryExists(path);
  public string ReadAllText(string path) => this._On(path).ReadAllText(path);
  public void WriteAllTextAtomic(string path, string content) => this._On(path).WriteAllTextAtomic(path, content);
  public void CreateDirectory(string path) => this._On(path).CreateDirectory(path);
  public void DeleteFile(string path) => this._On(path).DeleteFile(path);
  public void DeleteDirectory(string path, bool recursive) => this._On(path).DeleteDirectory(path, recursive);
  public IEnumerable<string> EnumerateFiles(string directory, string pattern) => this._On(directory).EnumerateFiles(directory, pattern);
  public IEnumerable<string> EnumerateDirectories(string directory) => this._On(directory).EnumerateDirectories(directory);
  public VolumeIdentity GetVolumeIdentity(string path) => this._On(path).GetVolumeIdentity(path);
}
