using System.Net;
using System.Security.Cryptography;
using System.Text;
using Hawkynt.CloudStorage;
using Hawkynt.CloudStorage.OAuth;

var failures = 0;
void Check(bool condition, string what) {
  Console.WriteLine((condition ? "ok   " : "FAIL ") + what);
  if (!condition)
    ++failures;
}

var pkce = PkcePair.Create();
Check(pkce.Challenge == Base64Url.Encode(SHA256.HashData(Encoding.ASCII.GetBytes(pkce.Verifier))), "PKCE challenge is S256 of the verifier");

var config = CloudOAuthProviders.GoogleDrive("client", "secret");
using var http = new HttpClient(new TokenEndpoint());
var client = new OAuth2Client(http, () => new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
var url = client.BuildAuthorizationUrl(config, "http://127.0.0.1:1234/", pkce, "state-1");
Check(url.Contains("code_challenge=" + pkce.Challenge, StringComparison.Ordinal), "authorization URL carries the challenge");

var token = await client.ExchangeCodeAsync(config, "code", "http://127.0.0.1:1234/", pkce.Verifier);
Check(token.AccessToken == "at-1", "token response parsed: access token");
Check(token.RefreshToken == "rt-1", "token response parsed: refresh token");

Check(CloudPath.GetName(CloudPath.Combine("a/b", "c.txt")) == "c.txt", "cloud paths combine");

try {
  throw new CloudStorageException(CloudStorageError.NotFound, "missing");
} catch (CloudStorageException e) {
  Check(e.Error == CloudStorageError.NotFound, "typed errors survive");
}

Console.WriteLine(failures == 0 ? "AOT smoke test passed" : $"{failures} check(s) failed");
return failures == 0 ? 0 : 1;

sealed class TokenEndpoint : HttpMessageHandler {
  protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) {
      Content = new StringContent("""{"access_token":"at-1","refresh_token":"rt-1","expires_in":3600,"token_type":"Bearer"}""", Encoding.UTF8, "application/json"),
    });
}
