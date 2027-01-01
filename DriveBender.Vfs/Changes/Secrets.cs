using System.Text.RegularExpressions;

namespace DivisonM.Vfs.Changes;

/// <summary>Takes out of a text what must not be written down (SEC-CRED).</summary>
public static partial class Secrets {

  public const string Hidden = "(hidden)";

  /// <summary>
  /// An address without its account, its password and what follows its '?', which may be a signature. Works
  /// on any text. A password may hold any character, so everything up to the last '@' goes: that can take
  /// too much, never too little.
  /// </summary>
  public static string Cut(string text) {
    var start = text.IndexOf("://", StringComparison.Ordinal);
    if (start < 0)
      return text;

    start += 3;
    if (text.LastIndexOf('@') is var at && at >= start)
      text = text[..start] + (text[start..at].Contains('/') ? "…@" : "") + text[(at + 1)..];

    return text.IndexOf('?', start) is >= 0 and var query ? text[..query] : text;
  }

  /// <summary>Whether a setting of this name holds something secret.</summary>
  public static bool IsNameOfOne(string setting) => _Name().IsMatch(setting);

  [GeneratedRegex("pass(word|phrase|wd)|secret|token|credential|signature|(api|access|private|account|encryption)[-_]?key", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
  private static partial Regex _Name();

  /// <summary>What a member is called: its label, or the end of its address.</summary>
  public static string NameOf(PoolMemberDefinition member)
    => member.Label is { Length: > 0 } label ? label
      : Cut(member.Path).TrimEnd('/', '\\').Split('/', '\\') is [.., { Length: > 0 } leaf] ? leaf
      : member.MemberId.ToString();
}
