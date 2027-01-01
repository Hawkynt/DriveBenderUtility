using System.Collections.Concurrent;

namespace DivisonM.Mount;

/// <summary>When a member last answered, and the space it had then: what is left to show once it falls silent.</summary>
public sealed class MemberSightings {

  public readonly record struct Sighting(DateTime Utc, long BytesFree, long BytesTotal);

  private readonly ConcurrentDictionary<Guid, Sighting> _last = new();

  /// <summary>Records a sighting; an older one never replaces a newer, and an unknown space never a known one.</summary>
  public void Saw(Guid memberId, DateTime utc, long bytesFree, long bytesTotal)
    => this._last.AddOrUpdate(memberId, new Sighting(utc, bytesFree, bytesTotal), (_, last) =>
      utc < last.Utc ? last
      : bytesTotal > 0 ? new(utc, bytesFree, bytesTotal)
      : last with { Utc = utc });

  public Sighting? Last(Guid memberId) => this._last.TryGetValue(memberId, out var last) ? last : null;
}
