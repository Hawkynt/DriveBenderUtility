using System.Text.Json;

namespace DivisonM.Vfs.Changes;

/// <summary>What differs between two versions of a pool's definition.</summary>
public static class ManifestChanges {

  /// <summary>Settings listed one by one; a document that replaces more is summed up.</summary>
  private const int _MAX_SETTINGS = 200;

  /// <param name="replacedBy">When a member leaves because this one took its place.</param>
  public static IReadOnlyList<ChangeNote> Between(PoolManifest old, PoolManifest now, Guid? replacedBy = null) {
    var notes = new List<ChangeNote>();
    _Settings(notes, "", old.Defaults, now.Defaults);
    _Settings(notes, "folders", old.Folders, now.Folders);
    _Settings(notes, "memberOverrides", old.MemberOverrides, now.MemberOverrides);
    if (notes.Count > _MAX_SETTINGS) {
      var others = notes.Count - _MAX_SETTINGS;
      notes.RemoveRange(_MAX_SETTINGS, others);
      notes.Add(new(ChangeKind.Setting, $"{others} more"));
    }

    _Value(notes, "name", old.Name, now.Name);
    _Value(notes, "mount.target", old.Mount?.Target, now.Mount?.Target);
    _Value(notes, "mount.readOnly", _Text(old.Mount?.ReadOnly == true), _Text(now.Mount?.ReadOnly == true));
    _Value(notes, "automount", _Text(old.AutoMount), _Text(now.AutoMount));

    foreach (var member in now.Members)
      if (old.FindMember(member.MemberId) is { } before)
        _Member(notes, before, member);
      else
        notes.Add(_About(ChangeKind.MemberAdded, member) with { New = _Describe(member) });

    var successor = replacedBy is { } id ? now.FindMember(id) : null;
    foreach (var member in old.Members.Where(m => now.FindMember(m.MemberId) == null))
      notes.Add(_About(successor == null ? ChangeKind.MemberRemoved : ChangeKind.MemberReplaced, member) with {
        Old = Secrets.Cut(member.Path), New = successor == null ? null : Secrets.Cut(successor.Path),
      });

    return notes;
  }

  private static void _Member(List<ChangeNote> notes, PoolMemberDefinition old, PoolMemberDefinition now) {
    if (old.Role != now.Role)
      notes.Add(_About(ChangeKind.Role, now) with { Old = _Role(old), New = _Role(now) });

    var (before, after) = (_Limits(old), _Limits(now));
    foreach (var name in before.Keys.Union(after.Keys))
      if (before.GetValueOrDefault(name) is var was && after.GetValueOrDefault(name) is var becomes && was != becomes)
        notes.Add(_About(ChangeKind.Limit, now) with { What = name, Old = was, New = becomes });

    _Value(notes, "path", Secrets.Cut(old.Path), Secrets.Cut(now.Path), now, secretChanged: old.Path != now.Path);
    _Value(notes, "label", old.Label, now.Label, now);
    _Value(notes, "credential", _Credential(old), _Credential(now), now, secretChanged: old.Credential != now.Credential);
  }

  private static Dictionary<string, string> _Limits(PoolMemberDefinition member) {
    var limits = JsonSerializer.SerializeToElement(member.EffectiveLimits).EnumerateObject()
      .Where(l => l.Value.ValueKind == JsonValueKind.Number && l.Value.GetRawText() != "0")
      .ToDictionary(l => l.Name, l => l.Value.GetRawText());
    if (member.ReserveBytes > 0)
      limits["reserveBytes"] = member.ReserveBytes.ToString(System.Globalization.CultureInfo.InvariantCulture);

    return limits;
  }

  private static ChangeNote _About(ChangeKind kind, PoolMemberDefinition member) => new(kind, Member: Secrets.NameOf(member), MemberId: member.MemberId);

  private static string _Describe(PoolMemberDefinition member)
    => $"{Secrets.Cut(member.Path)} ({_Role(member)}{(_Credential(member) is { } credential ? $", credential {credential}" : "")})";

  private static string _Role(PoolMemberDefinition member) => member.Role.ToString().ToLowerInvariant();

  /// <summary>Its name; an old manifest may hold the secret itself.</summary>
  private static string? _Credential(PoolMemberDefinition member)
    => string.IsNullOrEmpty(member.Credential) ? null : member.Credential.StartsWith("cred-ref:", StringComparison.Ordinal) ? member.Credential["cred-ref:".Length..] : Secrets.Hidden;

  private static void _Value(List<ChangeNote> notes, string what, string? old, string? now, PoolMemberDefinition? member = null, bool secretChanged = false) {
    if (old != now || secretChanged)
      notes.Add(new(ChangeKind.Setting, what, old, now, member == null ? null : Secrets.NameOf(member), member?.MemberId));
  }

  private static string? _Text(bool value) => value ? "true" : null;

  private static void _Settings(List<ChangeNote> notes, string path, JsonElement? old, JsonElement? now) {
    if (old is { ValueKind: JsonValueKind.Object } || now is { ValueKind: JsonValueKind.Object }) {
      var (before, after) = (Entries(old), Entries(now));
      if (!Secrets.IsNameOfOne(path)) {
        // one that was no object before, or is none any more, has a value of its own
        if (before == null && old != null || after == null && now != null)
          notes.Add(new(ChangeKind.Setting, path, before == null ? _Shown(path, old) : null, after == null ? _Shown(path, now) : null));

        foreach (var name in (before?.Keys ?? Enumerable.Empty<string>()).Union(after?.Keys ?? Enumerable.Empty<string>()))
          _Settings(notes, path.Length == 0 ? name : $"{path}.{name}", Entry(before, name), Entry(after, name));
        return;
      }
    }

    if (_Raw(old) != _Raw(now))
      notes.Add(new(ChangeKind.Setting, path, _Shown(path, old), _Shown(path, now)));

    static Dictionary<string, JsonElement>? Entries(JsonElement? element) {
      if (element is not { ValueKind: JsonValueKind.Object } parent)
        return null;

      var entries = new Dictionary<string, JsonElement>();
      foreach (var entry in parent.EnumerateObject())
        entries[entry.Name] = entry.Value; // a name given twice: the last one counts, as it does for the settings
      return entries;
    }

    static JsonElement? Entry(Dictionary<string, JsonElement>? entries, string name) => entries != null && entries.TryGetValue(name, out var value) ? value : null;
  }

  private static string? _Raw(JsonElement? element) => element is { ValueKind: not (JsonValueKind.Null or JsonValueKind.Undefined) } value ? JsonSerializer.Serialize(value) : null;

  private static string? _Shown(string path, JsonElement? element)
    => _Raw(element) is not { } raw ? null
      : Secrets.IsNameOfOne(path) ? Secrets.Hidden
      : element!.Value.ValueKind == JsonValueKind.String ? Secrets.Cut(element.Value.GetString()!)
      : element.Value.ValueKind == JsonValueKind.Array && _HoldsSecret(element.Value) ? Secrets.Hidden
      : Secrets.Cut(raw);

  /// <summary>Lists are shown whole, so a secret's name anywhere in one hides it.</summary>
  private static bool _HoldsSecret(JsonElement element) => element.ValueKind switch {
    JsonValueKind.Array => element.EnumerateArray().Any(_HoldsSecret),
    JsonValueKind.Object => element.EnumerateObject().Any(p => Secrets.IsNameOfOne(p.Name) || _HoldsSecret(p.Value)),
    _ => false,
  };
}
