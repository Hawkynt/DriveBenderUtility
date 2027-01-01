using System.Diagnostics.CodeAnalysis;

namespace DivisonM.Vfs;

/// <summary>
/// The latest known result of something slow. Reading never waits: a stale value is handed out at once
/// while one refresh runs in the background.
/// </summary>
/// <param name="look">Finds the current value.</param>
/// <param name="fresh">How long a value counts as fresh.</param>
public sealed class LatestKnown<T>(Func<T> look, TimeSpan fresh) where T : notnull {

  private readonly Lock _lock = new();
  private T? _value;
  private bool _known, _looking;
  private int _generation;
  private long _due;

  /// <summary>The value is out of date: the next <see cref="TryRead"/> starts a refresh, and one already running is not the last.</summary>
  public void Invalidate() {
    lock (this._lock) {
      ++this._generation;
      this._due = 0;
    }
  }

  /// <summary>The latest value, or false while there is none yet. Never waits; starts a refresh when one is due.</summary>
  public bool TryRead([MaybeNullWhen(false)] out T value) {
    lock (this._lock) {
      value = this._value;
      if (this._looking || (this._known && Environment.TickCount64 < this._due))
        return this._known;

      this._looking = true;
      var generation = this._generation;
      new Thread(() => this._Refresh(generation)) { IsBackground = true, Name = "refresh" }.Start();
      return this._known;
    }
  }

  private void _Refresh(int generation) {
    try {
      var value = look();
      lock (this._lock) {
        this._value = value;
        this._known = true;
        if (generation == this._generation)
          this._due = Environment.TickCount64 + (long)fresh.TotalMilliseconds;
      }
    } catch (Exception e) {
      DriveBender.Logger($"[Warning]refresh failed (the last value is kept): {e.Message}");
    } finally {
      lock (this._lock)
        this._looking = false;
    }
  }
}
