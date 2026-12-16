using System.IO;
using System.Text.Json;
using SerialBridge.Core.Capture;

namespace SerialBridge.App.Views;

public partial class ReplayWindow
{
    private ReplayLineIndex? _index;
    private CancellationTokenSource? _building, _searching, _seeking;
    private readonly SemaphoreSlim _pageGate = new(1, 1);
    private long? _windowStart;
    private ReplaySearch? _search;
    private int _searchId;
    private int _renderBatch;
    private TaskCompletionSource<int[]>? _renderCounts;

    private void NotifyPage(object payload)
    {
        if (!_webViewReady) return;
        try { Web.CoreWebView2.PostWebMessageAsJson(JsonSerializer.Serialize(payload)); }
        catch (InvalidOperationException) { /* 窗口已关闭 */ }
    }

    private void ResetNavigation()
    {
        _building?.Cancel();
        _building = null;
        _index = null;
        RowPosition.Text = "";
        _windowStart = null;
        CancelSearch();
        NotifyPage(new { type = "resetNavigation" });
    }

    private void CancelSearch()
    {
        _searching?.Cancel();
        _seeking?.Cancel();
        _search = null;
    }

    // 追加时保留正在使用的快照。构建过程中收到多次刷新，只追一次最新范围。
    private async Task UpdateIndexAsync()
    {
        if (_building is not null || _range?.Earliest is null || _clearing || !IsLoaded) return;
        if (_index?.Matches(_range, _mapping.Config.DataLog) == true) return;
        using var cts = _building = new CancellationTokenSource();
        var ct = cts.Token;
        if (_index is null) RowPosition.Text = "正在建立行号索引…";
        try
        {
            while (_range?.Earliest is not null && _index?.Matches(_range, _mapping.Config.DataLog) != true)
            {
                var snapshot = _range;
                var previous = _index;
                var built = await Task.Run(() => ReplayLineIndex.Build(_mapping, snapshot, previous, ct), ct);
                ct.ThrowIfCancellationRequested();
                if (snapshot.CaptureGeneration != ReplayQuery.StorageIdentity(_mapping) ||
                    !built.Matches(snapshot, _mapping.Config.DataLog)) return;
                _index = built;
                if (built.Count == 0) RowPosition.Text = "共 0 行";
                await SyncOverviewAsync();
                ct.ThrowIfCancellationRequested();
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (!ct.IsCancellationRequested)
            {
                RowPosition.Text = "行号索引暂不可用";
                StatusText.Text = "日志索引暂不可用：" + ex.Message;
                NotifyPage(new { type = "indexError" });
            }
        }
        finally { if (_building == cts) _building = null; }
    }

    private async Task SyncOverviewAsync()
    {
        var index = _index;
        if (index is null || !_webViewReady || _history.Count == 0) return;
        if (_windowStart is null)
        {
            var head = _history[0];
            var ct = _building?.Token ?? CancellationToken.None;
            try
            {
                var row = await Task.Run(() => index.Locate(_mapping, head.RecordId, ct), ct);
                if (index != _index || _history.Count == 0 || _history[0] != head || ct.IsCancellationRequested) return;
                _windowStart = row;
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException)
            {
                return;
            }
        }
        NotifyPage(new
        {
            type = "overview", count = index.Count, first = _windowStart ?? 0,
            atEnd = !_hasMoreNewer, changed = _search is not null && _search.Index != index
        });
    }

    private async Task<int[]> CountRenderedAsync(int id, string needle, IReadOnlyList<string> lines,
        CancellationToken ct)
    {
        var result = new TaskCompletionSource<int[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        await Dispatcher.InvokeAsync(() =>
        {
            ct.ThrowIfCancellationRequested();
            _renderCounts = result;
            NotifyPage(new { type = "countRendered", id, batch = ++_renderBatch, needle, lines });
        });
        return await result.Task.WaitAsync(TimeSpan.FromSeconds(30), ct);
    }

    private async Task SearchAsync(string text, int id)
    {
        CancelSearch();
        _searchId = id;
        if (text.Length == 0) return;
        var index = _index;
        if (index is null)
        {
            NotifyPage(new { type = "searchWaiting", id });
            return;
        }
        using var cts = _searching = new CancellationTokenSource();
        var ct = cts.Token;
        var stamp = StampCheck.IsChecked == true;
        try
        {
            var progress = new Progress<int>(percent =>
            {
                if (_searching == cts && !ct.IsCancellationRequested)
                    NotifyPage(new { type = "searchProgress", id, percent });
            });
            var hits = await Task.Run(() => ReplaySearch.RunAsync(_mapping, index, text, stamp,
                (lines, token) => CountRenderedAsync(id, text, lines, token), ct, progress), ct);
            ct.ThrowIfCancellationRequested();
            _search = hits;
            NotifyPage(new { type = "searchDone", id, count = hits.Count, changed = index != _index });
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (ct.IsCancellationRequested) return;
            NotifyPage(new { type = "searchError", id });
            StatusText.Text = "全文搜索失败：" + ex.Message;
        }
        finally { if (_searching == cts) _searching = null; }
    }

    private async Task SeekAsync(long row, int? id = null, long ordinal = 0)
    {
        var index = _index;
        var search = _search;
        if (index is null || index.Count == 0 || _clearing ||
            (id.HasValue && (id != _searchId || search is null || ordinal < 0 || ordinal >= search.Count))) return;
        _seeking?.Cancel();
        _pageCts?.Cancel();
        using var cts = _seeking = new CancellationTokenSource();
        var ct = cts.Token;
        try
        {
            await _pageGate.WaitAsync(ct);
            try
            {
                ct.ThrowIfCancellationRequested();
                _pageCts = cts;
                _rangeVersion++;
                ReplaySearch.Hit? hit = null;
                if (id.HasValue)
                {
                    hit = await Task.Run(() => search!.FindAsync(_mapping, ordinal, ct), ct);
                    row = hit.Row;
                }
                ct.ThrowIfCancellationRequested();
                row = Math.Clamp(row, 0, index.Count - 1);
                // 已加载区域内直接定位；跨窗口时只重建目标附近的一页。
                if (_windowStart is not long current || row < current || row >= current + _history.Count ||
                    (row > current + _history.Count - 100 && _hasMoreNewer))
                {
                    long first = Math.Clamp(row - ChunkLines / 2, 0, Math.Max(0, index.Count - ChunkLines));
                    var page = await Task.Run(() => index.Read(_mapping, first, ChunkLines, ct).ToList(), ct);
                    ct.ThrowIfCancellationRequested();
                    if (first + page.Count <= row || index.Range.CaptureGeneration != ReplayQuery.StorageIdentity(_mapping))
                        throw new IOException("Replay snapshot invalidated");
                    _history.Clear();
                    _history.AddRange(page);
                    _windowStart = first;
                    _hasMoreOlder = first != 0;
                    _hasMoreNewer = first + page.Count < index.Count || _range?.Bytes != index.Range.Bytes;
                    _tailPending = first + page.Count == index.Count && !page[^1].Complete;
                    await SendSetHistoryAsync(_history, new { target = row - first });
                }
                ct.ThrowIfCancellationRequested();
                NotifyPage(new { type = "reveal", local = row - _windowStart, id, occurrence = hit?.Occurrence, ordinal });
                await SyncOverviewAsync();
            }
            finally
            {
                _pageCts = null;
                _pageGate.Release();
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (ct.IsCancellationRequested) return;
            if (id.HasValue) NotifyPage(new { type = "searchError", id });
            StatusText.Text = "定位失败：" + ex.Message;
        }
        finally { if (_seeking == cts) _seeking = null; }
    }
}
