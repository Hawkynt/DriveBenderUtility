using FluentAssertions;
using Hawkynt.CloudStorage;
using NUnit.Framework;

namespace Hawkynt.CloudStorage.Tests;

/// <summary>
/// The fallback bodies every store gets for the members it does not do natively: on .NET (Core) the
/// interface's default members call them, on .NET Framework the stores forward to them, so both paths
/// are held to the same contract here.
/// </summary>
[TestFixture]
[Category("Unit")]
public class CloudStoreDefaultsTests {

  private sealed class WholeObjectStore : ICloudStore {
    public readonly Dictionary<string, byte[]> Objects = new();

    public CloudCaps Caps => CloudCaps.None;
    public void Connect() { }
    public bool Probe() => true;
    public byte[] Download(string path) => this.Objects.TryGetValue(path, out var content) ? content : throw new CloudStorageException(CloudStorageError.NotFound, path);
    public void Upload(string path, byte[] content) => this.Objects[path] = content;
    public Stream OpenRead(string path) => CloudStoreDefaults.OpenRead(this, path);
    public Stream OpenReadRange(string path, long offset, long count) => CloudStoreDefaults.OpenReadRange(this, path, offset, count);
    public void Upload(string path, Stream content, long length = -1) => CloudStoreDefaults.Upload(this, path, content, length);
    public void DeleteFile(string path) => this.Objects.Remove(path);
    public CloudMeta? Stat(string path) => null;
    public void CreateFolder(string path) { }
    public void DeleteFolder(string path) { }
    public IEnumerable<CloudEntry> List(string folder) => [];
    public void Dispose() { }
  }

  private static WholeObjectStore _Store() {
    var store = new WholeObjectStore();
    store.Objects["a"] = [0, 1, 2, 3, 4, 5, 6, 7, 8, 9];
    return store;
  }

  private static byte[] _Read(Stream stream) {
    using var buffer = new MemoryStream();
    stream.CopyTo(buffer);
    return buffer.ToArray();
  }

  [Test]
  [Category("HappyPath")]
  public void OpenRead_GivenObject_ThenWholeContentReadOnly() {
    using var stream = CloudStoreDefaults.OpenRead(_Store(), "a");

    stream.CanWrite.Should().BeFalse();
    _Read(stream).Should().Equal(0, 1, 2, 3, 4, 5, 6, 7, 8, 9);
  }

  [TestCase(0, 3, new byte[] { 0, 1, 2 })]
  [TestCase(7, 3, new byte[] { 7, 8, 9 })]
  [TestCase(8, 5, new byte[] { 8, 9 })]
  [TestCase(10, 1, new byte[0])]
  [TestCase(42, 1, new byte[0])]
  [TestCase(3, 0, new byte[0])]
  [Category("EdgeCase")]
  public void OpenReadRange_GivenRange_ThenSlicedLikeALocalFile(long offset, long count, byte[] expected) {
    using var stream = CloudStoreDefaults.OpenReadRange(_Store(), "a", offset, count);

    _Read(stream).Should().Equal(expected);
  }

  [TestCase(-1)]
  [TestCase(4)]
  [TestCase(1000)]
  [Category("HappyPath")]
  public void Upload_GivenStream_ThenStoredAsOneObjectWhateverTheLengthHint(long length) {
    var store = _Store();

    CloudStoreDefaults.Upload(store, "b", new MemoryStream([5, 6, 7, 8]), length);

    store.Objects["b"].Should().Equal(5, 6, 7, 8);
  }

  [Test]
  [Category("HappyPath")]
  public void Interface_GivenStoreUsingTheDefaults_ThenReachableThroughTheInterface() {
    ICloudStore store = _Store();

    using var stream = store.OpenReadRange("a", 2, 2);

    _Read(stream).Should().Equal(2, 3);
  }

}
