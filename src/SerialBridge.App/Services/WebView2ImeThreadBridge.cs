using System.Runtime.InteropServices;

namespace SerialBridge.App.Services;

/// <summary>
/// WebView2 的键盘焦点落在 msedgewebview2.exe 的跨进程子窗口上，第三方输入法的浮窗
/// （如搜狗状态栏）因此宿主在 WebView2 进程线程，而前台窗口线程仍是本进程的 WPF 线程。
/// Win32 只给前台窗口所属线程发放完整鼠标捕获：其他线程调用 SetCapture 只能得到受限
/// 捕获——光标离开自己窗口边界后就收不到任何鼠标消息。IME 浮窗的拖动依赖 SetCapture，
/// 于是光标一离开 150×150 的浮窗边界拖动就中断，表现为"输入法浮窗拖不动"。
/// 焦点进入 WebView2 时把 Chromium 焦点线程挂接（AttachThreadInput）到 WPF UI 线程的
/// 输入队列，使其共享前台队列的输入状态，浮窗捕获恢复完整；焦点离开或窗口关闭时解挂。
/// </summary>
internal static class WebView2ImeThreadBridge
{
    private const uint GaRoot = 2;

    private static uint? _attachedThreadId;

    /// <summary>焦点进入 WebView2 子树时调用；必须在 WPF UI 线程上执行。</summary>
    internal static void AttachForFocusInside(IntPtr rootWindow)
    {
        try
        {
            if (rootWindow == IntPtr.Zero) return;
            // GetGUIThreadInfo 文档要求调用前初始化 cbSize，并以 ref 传入。
            var info = new GUITHREADINFO();
            info.CbSize = Marshal.SizeOf<GUITHREADINFO>();
            if (!GetGUIThreadInfo(0, ref info) || info.HwndFocus == IntPtr.Zero) return;
            // 只处理焦点仍在本窗口树内的情况（含 WebView2 的跨进程子窗口）。
            if (GetAncestor(info.HwndFocus, GaRoot) != rootWindow) return;
            uint focusThread = GetWindowThreadProcessId(info.HwndFocus, out _);
            uint uiThread = GetCurrentThreadId();
            if (focusThread == uiThread)
            {
                // 焦点在 WPF 元素上：不存在跨线程边界，顺手清理遗留挂接。
                Detach();
                return;
            }
            if (_attachedThreadId == focusThread) return;
            Detach();
            if (AttachThreadInput(focusThread, uiThread, true))
                _attachedThreadId = focusThread;
        }
        catch
        {
            // 挂接只影响 IME 浮窗拖动体验，失败不应干扰焦点流程。
        }
    }

    /// <summary>焦点离开 WebView2 或窗口关闭时调用，解除输入队列挂接。</summary>
    internal static void Detach()
    {
        if (_attachedThreadId is not { } attached) return;
        _attachedThreadId = null;
        try
        {
            AttachThreadInput(attached, GetCurrentThreadId(), false);
        }
        catch
        {
            // 对端线程可能已退出；win32k 会随线程退出自行清理挂接。
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct GUITHREADINFO
    {
        public int CbSize;
        public uint Flags;
        public IntPtr HwndActive;
        public IntPtr HwndFocus;
        public IntPtr HwndCapture;
        public IntPtr HwndMenuOwner;
        public IntPtr HwndMoveSize;
        public IntPtr HwndCaret;
        public RECT RcCaret;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [DllImport("user32.dll")]
    private static extern bool GetGUIThreadInfo(uint idThread, ref GUITHREADINFO info);

    [DllImport("user32.dll")]
    private static extern IntPtr GetAncestor(IntPtr hwnd, uint flags);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint processId);

    [DllImport("user32.dll")]
    private static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool attach);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();
}
