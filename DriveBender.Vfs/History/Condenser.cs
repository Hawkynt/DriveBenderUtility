namespace DivisonM.Vfs.History;

/// <summary>Mean and extremes of the readings put in, each weighted by its samples.</summary>
internal sealed class Accumulator {
  private double _sum;
  private long _weight;
  private float _lowest = float.PositiveInfinity, _highest = float.NegativeInfinity;

  /// <param name="samples">Those of its frame.</param>
  public void Add(in Reading reading, int samples) {
    var weight = Math.Max(1, reading.Samples > 0 ? reading.Samples : samples);
    this._sum += (double)reading.Mean * weight;
    this._weight += weight;
    this._lowest = Math.Min(this._lowest, reading.Lowest);
    this._highest = Math.Max(this._highest, reading.Highest);
  }

  public long Samples => this._weight;

  public (float Mean, float Lowest, float Highest) Result => ((float)(this._sum / this._weight), this._lowest, this._highest);
}

/// <summary>Turns the frames of one level into those of the next coarser one.</summary>
public sealed class Condenser(int step) {

  private readonly Dictionary<(Guid Subject, HistoryMetric Metric), Accumulator> _readings = [];
  private long _period;
  private int _samples;

  /// <summary>Takes a frame; the answer is the period before it when this one begins another (in either direction, clocks are set back).</summary>
  public HistoryFrame? Add(HistoryFrame frame) {
    var period = frame.Time - frame.Time % step;
    HistoryFrame? finished = null;
    if (this._samples > 0 && period != this._period) {
      finished = new(this._period, this._samples, [.. this._readings.Select(r => {
        var (mean, lowest, highest) = r.Value.Result;
        var samples = r.Value.Samples == this._samples ? 0 : (int)r.Value.Samples;
        return LatencyClasses.IsClass(r.Key.Metric)
          ? Reading.Of(r.Key.Subject, r.Key.Metric, mean) with { Samples = samples } // 15 of them per member, and only their sums are of use
          : new Reading(r.Key.Subject, r.Key.Metric, mean, lowest, highest, samples);
      })]);
      this._readings.Clear();
      this._samples = 0;
    }

    this._period = period;
    this._samples += Math.Max(1, frame.Samples);
    foreach (var reading in frame.Readings) {
      if (!this._readings.TryGetValue((reading.Subject, reading.Metric), out var values))
        this._readings.Add((reading.Subject, reading.Metric), values = new());

      values.Add(reading, frame.Samples);
    }

    return finished;
  }
}
