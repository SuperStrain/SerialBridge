namespace SerialBridge.App.Views;

/// <summary>仅用于显示的字节环形缓冲。接收线程只复制数据，不等待界面或 WebView。</summary>
internal sealed class TerminalOutputBuffer
{
    private const int BatchSize = 32 * 1024;
    private readonly byte[] _buffer = new byte[1024 * 1024];
    private readonly object _gate = new();
    private int _head, _count;
    private int? _clearAfter;
    private long _skipped;

    // 只有从空变为非空或首次攒满一批时才需要通知 UI。
    public bool Enqueue(ReadOnlySpan<byte> data)
    {
        if (data.IsEmpty) return false;
        lock (_gate)
        {
            int before = _count;
            int excess = data.Length - (_buffer.Length - _count);
            if (excess > 0)
            {
                _skipped += excess;
                if (_clearAfter is int remaining) _clearAfter = Math.Max(0, remaining - excess);
                int discard = Math.Min(excess, _count);
                _head = (_head + discard) % _buffer.Length;
                _count -= discard;
                data = data[(excess - discard)..];
            }
            int tail = (_head + _count) % _buffer.Length;
            int first = Math.Min(data.Length, _buffer.Length - tail);
            data[..first].CopyTo(_buffer.AsSpan(tail));
            data[first..].CopyTo(_buffer);
            _count += data.Length;
            return before == 0 || (before < BatchSize && _count >= BatchSize);
        }
    }

    public void RequestClear()
    {
        lock (_gate) _clearAfter = _count;
    }

    // null 表示暂无数据，空数组表示只清屏。清屏前后的字节不能落在同一批。
    public byte[]? Read(bool flush, out bool defer, out bool clear, out long skipped)
    {
        lock (_gate)
        {
            clear = false;
            skipped = 0;
            defer = !flush && _clearAfter is null && _count is > 0 and < BatchSize;
            if (defer || (_count == 0 && _clearAfter is null)) return null;

            int length = Math.Min(BatchSize, _clearAfter ?? _count);
            var bytes = new byte[length];
            int first = Math.Min(length, _buffer.Length - _head);
            _buffer.AsSpan(_head, first).CopyTo(bytes);
            _buffer.AsSpan(0, length - first).CopyTo(bytes.AsSpan(first));
            _head = (_head + length) % _buffer.Length;
            _count -= length;
            if (_clearAfter is int remaining)
            {
                clear = remaining == length;
                _clearAfter = clear ? null : remaining - length;
            }
            if (length > 0)
            {
                skipped = _skipped;
                _skipped = 0;
            }
            return bytes;
        }
    }
}
