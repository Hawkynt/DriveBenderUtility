using System.Collections.Specialized;
using System.Globalization;
using DivisonM.Vfs;
using DivisonM.Vfs.History;

namespace DivisonM.Mount;

/// <summary>Reads a history query off a request's parameters (§6.16).</summary>
public static class HistoryRequest {

  private const int _DEFAULT_POINTS = 600;

  /// <summary>A history that has just begun is shown in its first minutes as well.</summary>
  private const int _SHORTEST = 600;

  private static readonly TimeSpan _DEFAULT_PERIOD = TimeSpan.FromDays(1);

  /// <param name="first">When the history begins, for <c>from=first</c>.</param>
  public static HistoryQuery Parse(NameValueCollection parameters, DateTimeOffset now, Func<long?>? first = null) {
    var to = _Time(parameters["to"], "to") ?? now.ToUnixTimeSeconds();
    var from = (parameters["from"] == "first" && first != null ? Math.Min(first() ?? long.MaxValue, to - _SHORTEST) : _Time(parameters["from"], "from")) ?? to - (long)_DEFAULT_PERIOD.TotalSeconds;
    if (from >= to)
      throw new ManifestException("the history needs 'from' to be earlier than 'to'");

    var points = _DEFAULT_POINTS;
    if (parameters["points"] is { Length: > 0 } wanted
        && (!int.TryParse(wanted, NumberStyles.None, CultureInfo.InvariantCulture, out points) || points is < 1 or > HistoryQuery.MaxPoints))
      throw new ManifestException($"'points' is a number from 1 to {HistoryQuery.MaxPoints}");

    return new(Math.Max(0, from), to, points) { Metrics = _Metrics(parameters["metric"]), Subject = _Subject(parameters["member"]) };
  }

  private static long? _Time(string? text, string name) {
    if (string.IsNullOrWhiteSpace(text))
      return null;

    if (long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds) && seconds <= DateTimeOffset.MaxValue.ToUnixTimeSeconds())
      return seconds;

    return DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var time)
      ? time.ToUnixTimeSeconds()
      : throw new ManifestException($"'{name}' is a time in Unix seconds or ISO 8601");
  }

  private static HistoryMetric[]? _Metrics(string? names) => string.IsNullOrWhiteSpace(names)
    ? null
    : [.. names.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Select(name =>
        !char.IsAsciiDigit(name[0]) && Enum.TryParse<HistoryMetric>(name, ignoreCase: true, out var metric) && Enum.IsDefined(metric)
          ? metric
          : throw new ManifestException($"there is no metric '{name}'"))];

  private static Guid? _Subject(string? member) {
    if (string.IsNullOrWhiteSpace(member))
      return null;

    if (member.Equals("pool", StringComparison.OrdinalIgnoreCase))
      return HistoryFrame.Pool;

    return Guid.TryParse(member, out var id) ? id : throw new ManifestException("'member' is a member id or 'pool'");
  }
}
