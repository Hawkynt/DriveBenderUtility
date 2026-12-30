namespace DivisonM.Vfs;

/// <summary>
/// The latest known result of something slow. Only the first <see cref="Read"/> waits; after that a stale
/// value is handed out at once while one refresh runs in the background.
/// </summary>
/// <param name="look">Finds the current value.</param>
/// <param name="fresh">How long a value counts as fresh.</param>
public sealed class LatestKnown<T>(Func<T> look, TimeSpan fresh) where T : notnull {

  private readonly Lock _lock = new();
  private T? _value;
  private bool _known, _looking;
  private int _generation;
  private long _due;

  /// <summary>The value is out of date: the next <see cref="Read"/> starts a refresh, and one already running is not the last.</summary>
  public void Invalidate() {
    lock (this._lock) {
      ++this._generation;
      this._due = 0;
    }
  }

  public T Read() {
    int generation;
    lock (this._lock) {
      if (this._known && (this._looking || Environment.TickCount64 < this._due))
        return this._value!;

      this._looking = true;
      generation = this._generation;
      if (this._known) {
        new Thread(() => this._Refresh(generation)) { IsBackground = true, Name = "refresh" }.Start();
        return this._value!;
      }
    }

    // nothing to show yet; concurrent first readers each look, which is harmless
    return this._Look(generation);
  }

  private void _Refresh(int generation) {
    try {
      this._Look(generation);
    } catch (Exception e) {
      DriveBender.Logger($"[Warning]refresh failed (the last value is kept): {e.Message}");
    }
  }

  private T _Look(int generation) {
    try {
      var value = look();
      lock (this._lock) {
        this._value = value;
        this._known = true;
        if (generation == this._generation)
          this._due = Environment.TickCount64 + (long)fresh.TotalMilliseconds;
      }

      return value;
    } finally {
      lock (this._lock)
        this._looking = false;
    }
  }
}
