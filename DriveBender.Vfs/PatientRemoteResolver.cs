namespace DivisonM.Vfs;

/// <summary>
/// Remote members that may stop answering: one that takes longer than the limit is silent, and is not
/// asked again until that call is back. For the manager; a mount waits for its members.
/// </summary>
public sealed class PatientRemoteResolver(IRemoteMemberResolver resolver, TimeSpan limit) : IRemoteMemberResolver {

  private readonly Patience _patience = new(limit);

  public bool CanResolve(PoolMemberDefinition definition) => resolver.CanResolve(definition);

  // named by label or id: a remote path may carry a user name
  public PoolMember Resolve(PoolManifest manifest, PoolMemberDefinition definition)
    => this._patience.Ask(definition.MemberId.ToString(), () => resolver.Resolve(manifest, definition), definition.Label);
}
