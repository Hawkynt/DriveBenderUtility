using System.Globalization;
using System.Text;

namespace DivisonM.Vfs.Changes;

/// <summary>The change log as CSV (RFC 4180): times in UTC, the same in every language.</summary>
public static class ChangeCsv {

  public static string Write(string pool, IEnumerable<PoolChange> changes) {
    var csv = new StringBuilder("time (UTC),pool,change,about,member,old value,new value,by,account\r\n");
    foreach (var (utc, note, actor) in changes)
      csv.AppendJoin(',', new[] {
        utc.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture), pool, note.Kind.ToString(), note.What, note.Member, note.Old, note.New, actor.By.ToString(), actor.Account,
      }.Select(_Field)).Append("\r\n");

    return csv.ToString();
  }

  private static string _Field(string? text)
    => text == null ? "" : text.AsSpan().IndexOfAny(",\"\r\n") >= 0 ? $"\"{text.Replace("\"", "\"\"")}\"" : text;
}
