using DivisonM.Vfs.Changes;

namespace DivisonM.Mount;

/// <summary>
/// Who stands behind what this process does, and how that is handed to another one: the dashboard starts
/// processes of its own and, like the command line, leaves requests for the process of a mounted pool.
/// </summary>
public static class Origin {

  /// <summary>Set by the dashboard for the processes it starts.</summary>
  public const string Variable = "DBMOUNT_BEHALF";

  public static Actor OfProcess(IReadOnlyList<string> args)
    => args is ["serve", ..] || Environment.GetEnvironmentVariable(Variable) == nameof(ChangedBy.Dashboard) ? Actor.Dashboard
      : new(ChangedBy.CommandLine, Environment.UserName);

  public static string Write(Actor actor) => actor.Account == null ? actor.By.ToString() : $"{actor.By}:{actor.Account}";

  public static Actor Read(string? text) {
    var parts = (text ?? "").Split(':', 2);
    return Enum.TryParse<ChangedBy>(parts[0], out var by) && Enum.IsDefined(by) ? new(by, parts.Length > 1 ? parts[1] : null) : Actor.Unknown;
  }
}
