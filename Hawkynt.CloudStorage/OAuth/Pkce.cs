using System.Security.Cryptography;
using System.Text;

namespace Hawkynt.CloudStorage.OAuth;

/// <summary>
/// A PKCE (RFC 7636) verifier/challenge pair for the OAuth2 installed-application flow.
/// The verifier is a high-entropy secret kept locally; the challenge is its SHA-256 digest
/// sent on the authorization request, so an intercepted authorization code is useless
/// without the verifier.
/// </summary>
public sealed record PkcePair(string Verifier, string Challenge) {

  public const string ChallengeMethod = "S256";

  /// <summary>Generates a fresh pair: a 32-byte random verifier and its S256 challenge, both base64url-encoded.</summary>
  public static PkcePair Create() => FromVerifier(Base64Url.Encode(RandomBytes(32)));

  /// <summary>The pair for a given verifier: its challenge is the base64url-encoded SHA-256 of the verifier's ASCII.</summary>
  public static PkcePair FromVerifier(string verifier) {
    using var sha256 = SHA256.Create();
    return new(verifier, Base64Url.Encode(sha256.ComputeHash(Encoding.ASCII.GetBytes(verifier))));
  }

  /// <summary>Cryptographically strong random bytes, through the instance API every target framework has.</summary>
  internal static byte[] RandomBytes(int count) {
    var bytes = new byte[count];
    using var random = RandomNumberGenerator.Create();
    random.GetBytes(bytes);
    return bytes;
  }

}

/// <summary>Base64url (RFC 4648 §5) without padding — the encoding OAuth2/JWT use for opaque values.</summary>
public static class Base64Url {

  public static string Encode(ReadOnlySpan<byte> bytes)
    => Convert.ToBase64String(bytes.ToArray()).TrimEnd('=').Replace('+', '-').Replace('/', '_');

}
