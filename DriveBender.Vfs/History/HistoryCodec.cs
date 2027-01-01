using System.Buffers.Binary;
using System.IO.Hashing;

namespace DivisonM.Vfs.History;

/// <summary>
/// The bytes of a frame, little-endian: mark (2), payload length (4), XXH3 of the payload (8), payload.
/// Payload: time (8), samples (4), subjects (2), then per subject its id (16), readings (1) and per reading
/// the metric (1) and its mean (4), followed by lowest and highest (4 each) when bit 7 of the metric is set.
/// Behind them, for each reading that was not in all samples of the frame: its number in the frame (2) and its
/// samples (4). Versions that do not know this part stop reading before it.
/// </summary>
internal static class HistoryCodec {

  private const ushort _MARK = 0x1FD8;
  private const int _PREFIX = 14;
  private const int _MAX_PAYLOAD = 1 << 20;
  private const byte _SPREAD = 0x80;

  public static byte[] Encode(HistoryFrame frame) {
    using var stream = new MemoryStream();
    using var writer = new BinaryWriter(stream);
    writer.Write(new byte[_PREFIX]);
    writer.Write(frame.Time);
    writer.Write(frame.Samples);
    var subjects = frame.Readings.GroupBy(r => r.Subject).ToArray();
    writer.Write((ushort)subjects.Length);
    foreach (var subject in subjects) {
      writer.Write(subject.Key.ToByteArray());
      writer.Write((byte)subject.Count());
      foreach (var reading in subject) {
        var spread = reading.Lowest != reading.Mean || reading.Highest != reading.Mean;
        writer.Write((byte)((byte)reading.Metric | (spread ? _SPREAD : 0)));
        writer.Write(reading.Mean);
        if (!spread)
          continue;

        writer.Write(reading.Lowest);
        writer.Write(reading.Highest);
      }
    }

    var ordered = subjects.SelectMany(s => s).ToArray();
    for (var i = 0; i < ordered.Length; ++i)
      if (ordered[i].Samples > 0) {
        writer.Write((ushort)i);
        writer.Write(ordered[i].Samples);
      }

    writer.Flush();
    var bytes = stream.ToArray();
    var payload = bytes.AsSpan(_PREFIX);
    if (payload.Length > _MAX_PAYLOAD)
      throw new InvalidDataException($"a history frame of {payload.Length} bytes is too large");

    BinaryPrimitives.WriteUInt16LittleEndian(bytes, _MARK);
    BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(2), payload.Length);
    BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(6), XxHash3.HashToUInt64(payload));
    return bytes;
  }

  /// <summary>The next intact frame at or after <paramref name="offset"/>, which moves behind it; damaged bytes are passed over.</summary>
  public static bool TryNext(ReadOnlySpan<byte> bytes, ref int offset, out ReadOnlySpan<byte> payload, out long time) {
    for (var at = offset; at + _PREFIX + 14 <= bytes.Length; ++at) {
      if (BinaryPrimitives.ReadUInt16LittleEndian(bytes[at..]) != _MARK)
        continue;

      var length = BinaryPrimitives.ReadInt32LittleEndian(bytes[(at + 2)..]);
      if (length is < 14 or > _MAX_PAYLOAD || length > bytes.Length - at - _PREFIX)
        continue;

      payload = bytes.Slice(at + _PREFIX, length);
      if (XxHash3.HashToUInt64(payload) != BinaryPrimitives.ReadUInt64LittleEndian(bytes[(at + 6)..]))
        continue;

      time = BinaryPrimitives.ReadInt64LittleEndian(payload);
      offset = at + _PREFIX + length;
      return true;
    }

    payload = default;
    time = 0;
    return false;
  }

  public static HistoryFrame Decode(ReadOnlySpan<byte> payload) {
    var readings = new List<Reading>();
    var at = 14;
    for (var subjects = BinaryPrimitives.ReadUInt16LittleEndian(payload[12..]); subjects > 0; --subjects) {
      var subject = new Guid(payload.Slice(at, 16));
      var count = payload[at + 16];
      at += 17;
      for (; count > 0; --count) {
        var metric = payload[at];
        var mean = BinaryPrimitives.ReadSingleLittleEndian(payload[(at + 1)..]);
        at += 5;
        var (lowest, highest) = (mean, mean);
        if ((metric & _SPREAD) != 0) {
          lowest = BinaryPrimitives.ReadSingleLittleEndian(payload[at..]);
          highest = BinaryPrimitives.ReadSingleLittleEndian(payload[(at + 4)..]);
          at += 8;
        }

        readings.Add(new(subject, (HistoryMetric)(metric & ~_SPREAD), mean, lowest, highest));
      }
    }

    for (; at + 6 <= payload.Length; at += 6)
      if (BinaryPrimitives.ReadUInt16LittleEndian(payload[at..]) is var index && index < readings.Count)
        readings[index] = readings[index] with { Samples = BinaryPrimitives.ReadInt32LittleEndian(payload[(at + 2)..]) };

    return new(BinaryPrimitives.ReadInt64LittleEndian(payload), BinaryPrimitives.ReadInt32LittleEndian(payload[8..]), readings);
  }
}
