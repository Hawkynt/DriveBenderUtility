namespace DivisonM.Vfs.History;

/// <summary>
/// The classes response times are counted in: up to 0.125 ms, doubling to 1024 ms, and above. Counts can be added
/// over time and over disks, which percentiles cannot, so the percentile is taken last (§6.13.1).
/// </summary>
public static class LatencyClasses {

  public const int Count = 15;
  private const double _FIRST = 0.125;

  /// <summary>The upper bound in milliseconds. The last class has none; the next power stands for it.</summary>
  public static double BoundOf(int index) => _FIRST * (1 << index);

  public static int IndexOf(double milliseconds) {
    var index = 0;
    while (index < Count - 1 && milliseconds > BoundOf(index))
      ++index;

    return index;
  }

  public static HistoryMetric MetricOf(int index) => (HistoryMetric)((int)HistoryMetric.UpTo125us + index);

  public static bool IsClass(HistoryMetric metric) => metric is >= HistoryMetric.UpTo125us and <= HistoryMetric.Over1024ms;

  /// <summary>The class in which the given share of the operations has ended; null without any operation.</summary>
  public static int? Percentile(ReadOnlySpan<double> operations, double share) {
    var total = 0.0;
    foreach (var each in operations)
      total += each;

    if (total <= 0)
      return null;

    // what was averaged does not add up to the last digit
    var needed = total * (share - 1e-6);
    var sum = 0.0;
    var last = 0;
    for (var i = 0; i < operations.Length; ++i) {
      if (operations[i] <= 0)
        continue;

      last = i;
      if ((sum += operations[i]) >= needed)
        break;
    }

    return last;
  }
}
