using System.Collections.Concurrent;
using System.Runtime.ExceptionServices;

namespace DivisonM.Vfs;

/// <summary>
/// Asks things that may never answer. A question that is not back in time fails with a
/// <see cref="DriveSilentException"/>, and until it is back every further one to the same party fails at once.
/// </summary>
/// <param name="limit">How long one question may take.</param>
internal sealed class Patience(TimeSpan limit) {

  private readonly ConcurrentDictionary<string, Task> _late = new(StringComparer.Ordinal);

  /// <param name="party">Who is asked; questions that hang together name the same one.</param>
  /// <param name="call">The question.</param>
  /// <param name="name">What messages call the party, when its key says nothing to a reader.</param>
  public T Ask<T>(string party, Func<T> call, string? name = null) {
    name ??= party;
    if (this._late.TryGetValue(party, out var late)) {
      if (!late.IsCompleted)
        throw _NoAnswer(name);

      this._late.TryRemove(new(party, late));
    }

    // a thread of its own: hung calls must not use up the pool the requests are served from
    var answer = Task.Factory.StartNew(call, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
    try {
      if (answer.Wait(limit))
        return answer.Result;
    } catch (AggregateException e) {
      ExceptionDispatchInfo.Throw(e.InnerException!);
    }

    var ended = answer.ContinueWith(static t => _ = t.Exception, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    var first = true;
    this._late.AddOrUpdate(party, _ => { first = true; return ended; }, (_, other) => {
      first = other.IsCompleted;
      return Task.WhenAll(other, ended); // asked by two at once: silent until both are back
    });
    if (first)
      DriveBender.Logger($"[Warning]'{name}' did not answer within {limit.TotalSeconds:0.#}s; it is left alone until it does");

    throw _NoAnswer(name);
  }

  private static DriveSilentException _NoAnswer(string name) => new($"'{name}' does not answer");
}
