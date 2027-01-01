namespace DivisonM.Vfs.Changes;

/// <summary>What was done to a pool, or what happened to it (FR-UI-CHANGES). The names are in the files: add, never rename.</summary>
public enum ChangeKind {
  PoolCreated,
  PoolImported,
  PoolAdopted,
  PoolRecovered,
  PoolForgotten,
  Setting,
  Role,
  Limit,
  MemberAdded,
  MemberRemoved,
  MemberReplaced,
  MemberLost,
  MemberReturned,
  Mounted,
  Unmounted,
  Stopped,
  Repaired,
  RepairFailed,
  SnapshotTaken,
  SnapshotDeleted,
  BinEmptied,
}

public enum ChangedBy {
  Unknown,
  Pool,
  CommandLine,
  Dashboard,
}

/// <summary>Who or what made a change; the dashboard has no accounts, so it cannot name one.</summary>
public sealed record Actor(ChangedBy By, string? Account = null) {
  public static readonly Actor Unknown = new(ChangedBy.Unknown);
  public static readonly Actor Pool = new(ChangedBy.Pool);
  public static readonly Actor Dashboard = new(ChangedBy.Dashboard);
}

/// <summary>A change before it is known when and by whom. Texts from outside have been through <see cref="Secrets"/>.</summary>
/// <param name="What">The setting, the limit, the snapshot or the file it is about.</param>
/// <param name="Old">The former value; null when there was none.</param>
/// <param name="New">The new value or the result; null when there is none.</param>
public sealed record ChangeNote(ChangeKind Kind, string? What = null, string? Old = null, string? New = null, string? Member = null, Guid? MemberId = null);

/// <summary>One entry of the change log.</summary>
public sealed record PoolChange(DateTime Utc, ChangeNote Note, Actor Actor);
