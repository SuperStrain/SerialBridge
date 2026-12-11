using System.IO;
using System.Text;
using SerialBridge.Core.Bridge;
using SerialBridge.Core.Models;

namespace SerialBridge.Core.Capture;

/// <summary>Read-only snapshots shared by the UI and history API.</summary>
public static class ReplayQuery
{
    static ReplayQuery() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    public sealed record Range(long? Earliest, long? Latest, long Bytes);
    public sealed record Line(long UtcMs, string Text);
    public static long Cutoff(MappingRuntime mapping) =>
        DateTimeOffset.UtcNow.AddSeconds(-mapping.Config.DataLog.RetentionSeconds).ToUnixTimeMilliseconds();

    private static ReplaySegmentStore? Open(MappingRuntime mapping, out bool owned)
    {
        var active = mapping.Capture?.ReplayStore;
        owned = active is null;
        if (active is not null) return active;
        var directory = mapping.Config.DataLog.ReplayDirectory(mapping.Config.Id);
        return Directory.Exists(directory) ? new ReplaySegmentStore(directory, recover: false) : null;
    }

    public static Range GetRange(MappingRuntime mapping)
    {
        var store = Open(mapping, out var owned);
        if (store is null) return new(null, null, 0);
        try
        {
            var cutoff = Cutoff(mapping);
            var segments = store.GetSegments(cutoff, long.MaxValue);
            if (segments.Count == 0) return new(null, null, 0);
            var first = store.Read(cutoff, segments[0].LastUtcMs).FirstOrDefault();
            return new(first?.UtcMs, segments.Max(s => s.LastUtcMs), segments.Sum(s => s.SizeBytes));
        }
        finally { if (owned) store.Dispose(); }
    }

    public static IEnumerable<Line> Read(MappingRuntime mapping, long start, long end,
        CancellationToken ct = default)
    {
        start = Math.Max(start, Cutoff(mapping));
        if (end < start) yield break;
        var store = Open(mapping, out var owned);
        if (store is null) yield break;
        var config = mapping.Config.DataLog;
        var encoding = config.TextEncoding == DataLogTextEncoding.Gbk ? Encoding.GetEncoding("GBK") : Encoding.UTF8;
        var decoder = encoding.GetDecoder();
        var line = new StringBuilder();
        long time = 0;
        try
        {
            foreach (var record in store.Read(start, end, ct))
            {
                if (config.Format == DataLogFormat.Hex)
                {
                    yield return new(record.UtcMs, (record.Direction == 0 ? "OUT " : "IN ") +
                        Convert.ToHexString(record.Data));
                    continue;
                }
                if (record.Direction != 0) continue;
                var chars = new char[encoding.GetMaxCharCount(record.Data.Length)];
                int count = decoder.GetChars(record.Data, 0, record.Data.Length, chars, 0, false);
                for (int i = 0; i < count; i++)
                {
                    if (line.Length == 0) time = record.UtcMs;
                    if (chars[i] == '\n' || line.Length >= 16384)
                    {
                        yield return new(time, line.ToString().TrimEnd('\r'));
                        line.Clear();
                        if (chars[i] == '\n') continue;
                        time = record.UtcMs;
                    }
                    line.Append(chars[i]);
                }
            }
            if (line.Length > 0) yield return new(time, line.ToString());
        }
        finally { if (owned) store.Dispose(); }
    }

    public static string Format(Line line, bool timestamp) => timestamp
        ? $"[{DateTimeOffset.FromUnixTimeMilliseconds(line.UtcMs).ToLocalTime():yyyy-MM-dd HH:mm:ss.fff}] {line.Text}"
        : line.Text;
}
