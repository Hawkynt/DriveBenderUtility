using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Hawkynt.CloudStorage.OAuth;

namespace Hawkynt.CloudStorage.Stores;

/// <summary>
/// Box store over the Box Content API (<c>api.box.com/2.0</c>, uploads via
/// <c>upload.box.com</c>). Box is id-addressed, so paths resolve segment by segment from the
/// root folder ("0" unless overridden) and folder ids are cached per path. Authenticated with
/// an OAuth bearer token from the <see cref="IAccessTokenProvider"/>.
/// </summary>
public sealed class BoxCloudStore : ICloudStore {

  private readonly CloudRest _rest;
  private readonly string _rootId;
  private readonly string _rootPath;
  private readonly Dictionary<string, string> _folderIdCache = new(StringComparer.Ordinal);

  public BoxCloudStore(IAccessTokenProvider tokens, string rootId, string rootPath) {
    this._rest = new(tokens, "https://api.box.com/2.0/");
    this._rootId = string.IsNullOrEmpty(rootId) ? "0" : rootId;
    this._rootPath = rootPath.Trim('/');
  }

  /// <summary>A string as a JSON literal, quoted and escaped exactly as the serializer would.</summary>
  private static string _JsonString(string value) {
    using var buffer = new MemoryStream();
    using (var writer = new Utf8JsonWriter(buffer))
      writer.WriteStringValue(value);
    return Encoding.UTF8.GetString(buffer.ToArray());
  }

  private static DateTime _Utc(JsonElement element, string name)
    => element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
       && DateTimeOffset.TryParse(value.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed)
      ? parsed.UtcDateTime
      : DateTime.MinValue;

  /// <summary>The immediate child of a folder with the given name, or null; a Box item carries id/type/size/times.</summary>
  private JsonElement? _FindChild(string parentId, string name) {
    var offset = 0;
    const int limit = 1000;
    while (true) {
      var page = this._rest.GetJson($"folders/{parentId}/items?fields=name,type,size,modified_at,created_at&limit={limit}&offset={offset}", $"list folder {parentId}");
      var entries = page.GetProperty("entries");
      foreach (var entry in entries.EnumerateArray())
        if (entry.GetProperty("name").GetString() == name)
          return entry;

      offset += entries.GetArrayLength();
      if (offset >= page.GetProperty("total_count").GetInt32() || entries.GetArrayLength() == 0)
        return null;
    }
  }

  private string? _ResolveFolderId(string folder) {
    var combined = CloudPath.Combine(this._rootPath, folder);
    if (combined.Length == 0)
      return this._rootId;

    if (this._folderIdCache.TryGetValue(combined, out var cached))
      return cached;

    var currentId = this._rootId;
    foreach (var segment in combined.Split('/')) {
      var child = this._FindChild(currentId, segment);
      if (child is not { } found || found.GetProperty("type").GetString() != "folder")
        return null;

      currentId = found.GetProperty("id").GetString()!;
    }

    this._folderIdCache[combined] = currentId;
    return currentId;
  }

  private JsonElement? _ResolveEntry(string path) {
    var parentId = this._ResolveFolderId(CloudPath.GetParent(path));
    return parentId == null ? null : this._FindChild(parentId, CloudPath.GetName(path));
  }

  public void Connect() {
  }

  public bool Probe() {
    try {
      this._rest.GetJson($"folders/{this._rootId}?fields=id", "probe");
      return true;
    } catch (Exception) {
      return false;
    }
  }

  /// <summary>
  /// Box serves file content over plain HTTP, so a ranged GET fetches only the bytes asked for
  /// and an upload can be streamed from the caller instead of buffered in memory first.
  /// </summary>
  public CloudCaps Caps => CloudCaps.RangeRead | CloudCaps.StreamingUpload | CloudCaps.StreamingDownload;

  /// <summary>The content URL of an existing file, or a NotFound failure — Box addresses by id, not path.</summary>
  private string _ContentUrl(string path) {
    var entry = this._ResolveEntry(path);
    if (entry is not { } found || found.GetProperty("type").GetString() != "file")
      throw new CloudStorageException(CloudStorageError.NotFound, $"File not found: {path}");

    return $"files/{found.GetProperty("id").GetString()}/content";
  }

  public byte[] Download(string path) => this._rest.GetBytes(this._ContentUrl(path), $"download {path}");

  public Stream OpenRead(string path) => this._rest.GetStream(this._ContentUrl(path), $"download {path}");

  public Stream OpenReadRange(string path, long offset, long count)
    => count <= 0 ? EmptyStream.Instance : this._rest.GetRange(this._ContentUrl(path), offset, count, $"download {path}");

  public void Upload(string path, byte[] content) {
    using var buffer = new MemoryStream(content, false);
    this.Upload(path, buffer, content.LongLength);
  }

  public void Upload(string path, Stream content, long length = -1) {
    var existing = this._ResolveEntry(path);
    if (existing is { } found && found.GetProperty("type").GetString() == "file") {
      var id = found.GetProperty("id").GetString();
      this._rest.SendJson(HttpMethod.Post, $"https://upload.box.com/api/2.0/files/{id}/content", $"upload {path}", _UploadBody(CloudPath.GetName(path), null, content, length));
      return;
    }

    var parentId = this._ResolveFolderId(CloudPath.GetParent(path))
                   ?? throw new CloudStorageException(CloudStorageError.NotFound, $"Parent folder missing for: {path}");
    this._rest.SendJson(HttpMethod.Post, "https://upload.box.com/api/2.0/files/content", $"upload {path}", _UploadBody(CloudPath.GetName(path), parentId, content, length));
  }

  private static MultipartFormDataContent _UploadBody(string name, string? parentId, Stream content, long length) {
    var attributes = parentId == null
      ? $"{{\"name\":{_JsonString(name)}}}"
      : $"{{\"name\":{_JsonString(name)},\"parent\":{{\"id\":\"{parentId}\"}}}}";
    var body = new MultipartFormDataContent {
      { new StringContent(attributes, Encoding.UTF8), "attributes" },
    };
    var file = new StreamContent(content);
    file.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
    if (length >= 0)
      file.Headers.ContentLength = length;
    body.Add(file, "file", name);
    return body;
  }

  public void DeleteFile(string path) {
    var entry = this._ResolveEntry(path);
    if (entry is { } found && found.GetProperty("type").GetString() == "file")
      this._rest.Send(HttpMethod.Delete, $"files/{found.GetProperty("id").GetString()}", $"delete {path}");
  }

  public CloudMeta? Stat(string path) {
    var entry = this._ResolveEntry(path);
    if (entry is not { } found)
      return null;

    var isFolder = found.GetProperty("type").GetString() == "folder";
    var length = !isFolder && found.TryGetProperty("size", out var size) ? size.GetInt64() : 0;
    return new(isFolder, length, _Utc(found, "created_at"), _Utc(found, "modified_at"));
  }

  public void CreateFolder(string path) {
    var parentId = this._ResolveFolderId(CloudPath.GetParent(path))
                   ?? throw new CloudStorageException(CloudStorageError.NotFound, $"Parent folder missing for: {path}");
    var payload = $"{{\"name\":{_JsonString(CloudPath.GetName(path))},\"parent\":{{\"id\":\"{parentId}\"}}}}";
    this._rest.SendJson(HttpMethod.Post, "folders", $"mkdir {path}", new StringContent(payload, Encoding.UTF8, "application/json"));
  }

  public void DeleteFolder(string path) {
    var folderId = this._ResolveFolderId(path);
    if (folderId != null && folderId != this._rootId) {
      this._rest.Send(HttpMethod.Delete, $"folders/{folderId}", $"rmdir {path}");
      this._folderIdCache.Clear();
    }
  }

  public IEnumerable<CloudEntry> List(string folder) {
    var folderId = this._ResolveFolderId(folder)
                   ?? throw new CloudStorageException(CloudStorageError.NotFound, $"Folder not found: {folder}");

    var offset = 0;
    const int limit = 1000;
    while (true) {
      var page = this._rest.GetJson($"folders/{folderId}/items?fields=name,type,size,modified_at&limit={limit}&offset={offset}", $"list {folder}");
      var entries = page.GetProperty("entries");
      foreach (var entry in entries.EnumerateArray()) {
        var isFolder = entry.GetProperty("type").GetString() == "folder";
        var length = !isFolder && entry.TryGetProperty("size", out var size) ? size.GetInt64() : 0;
        yield return new(entry.GetProperty("name").GetString() ?? "", isFolder, length, _Utc(entry, "modified_at"));
      }

      offset += entries.GetArrayLength();
      if (offset >= page.GetProperty("total_count").GetInt32() || entries.GetArrayLength() == 0)
        yield break;
    }
  }

  public void Dispose() => this._rest.Dispose();

}
