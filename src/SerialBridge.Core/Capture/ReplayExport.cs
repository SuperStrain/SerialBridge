using System.Text;

namespace SerialBridge.Core.Capture;

public static class ReplayExport
{
    // 在目标目录完成写入后再替换，避免取消、磁盘写满或快照失效时覆盖旧文件。
    public static long Save(string path, IEnumerable<ReplayQuery.Line> lines, bool timestamp,
        CancellationToken ct, IProgress<long>? progress = null)
    {
        ct.ThrowIfCancellationRequested();
        var temp = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(path))!, Path.GetRandomFileName());
        var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        try
        {
            long count;
            using (file) count = Write(file, lines, timestamp, ct, progress);
            ct.ThrowIfCancellationRequested();
            if (count > 0) File.Move(temp, path, overwrite: true);
            return count;
        }
        finally
        {
            try { File.Delete(temp); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    public static long Write(Stream destination, IEnumerable<ReplayQuery.Line> lines, bool timestamp,
        CancellationToken ct, IProgress<long>? progress = null)
    {
        using var writer = new StreamWriter(destination, new UTF8Encoding(false), 65536, leaveOpen: true);
        long count = 0;
        foreach (var line in lines)
        {
            ct.ThrowIfCancellationRequested();
            writer.WriteLine(ReplayQuery.Format(line, timestamp));
            if (++count % 5000 == 0) progress?.Report(count);
        }
        return count;
    }
}
