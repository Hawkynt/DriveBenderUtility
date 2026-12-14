#if !NET5_0_OR_GREATER
namespace Hawkynt.CloudStorage;

/// <summary>
/// The synchronous and cancellable <see cref="HttpClient"/> members .NET 5 added, for the frameworks
/// before it. The stores call them as instance methods; where the framework has them those win and
/// this class is not compiled at all.
/// </summary>
internal static class HttpCompat {

  /// <summary>Sends the request and waits for the response, content read, like .NET 5's <c>Send</c>.</summary>
  public static HttpResponseMessage Send(this HttpClient client, HttpRequestMessage request)
    => client.SendAsync(request).ConfigureAwait(false).GetAwaiter().GetResult();

  /// <summary>The content as a stream, waited for, like .NET 5's <c>ReadAsStream</c>.</summary>
  public static Stream ReadAsStream(this HttpContent content)
    => content.ReadAsStreamAsync().ConfigureAwait(false).GetAwaiter().GetResult();

  /// <summary>
  /// The content as a string. The frameworks before .NET 5 cannot cancel the read itself, so the token
  /// is checked before it starts.
  /// </summary>
  public static Task<string> ReadAsStringAsync(this HttpContent content, CancellationToken cancellationToken) {
    cancellationToken.ThrowIfCancellationRequested();
    return content.ReadAsStringAsync();
  }
}
#endif
