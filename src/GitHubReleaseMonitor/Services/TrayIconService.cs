using System.Runtime.InteropServices;

namespace GitHubReleaseMonitor.Services;

/// <summary>
/// 系统托盘图标（右下角通知区域）。使用独立隐藏 Win32 窗口接收 Shell_NotifyIcon 回调，
/// 提供双击/单击恢复窗口、右键菜单（显示主窗口 / 立即检查更新 / 退出）和气泡通知。
/// 必须在 UI 线程创建和调用。
/// </summary>
public sealed class TrayIconService : IDisposable
{
    public const string WindowClassName = "GitHubReleaseMonitorTrayWindow";
    private const int TrayIconId = 1;
    private const int CallbackMessage = 0x8000 + 1; // WM_APP + 1

    // 托盘回调事件（NOTIFYICON 旧版消息语义：lParam 低字为事件码）
    private const uint WmTrayMouse = 0x0200;
    private const uint WmLButtonUp = 0x0202;
    private const uint WmLButtonDblClk = 0x0203;
    private const uint WmRButtonUp = 0x0205;
    private const uint WmContextMenu = 0x007B;
    private const uint NinBalloonUserClick = 0x0400 + 5; // NIN_BALLOONUSERCLICK

    private const uint NifMessage = 0x01;
    private const uint NifIcon = 0x02;
    private const uint NifTip = 0x04;
    private const uint NifInfo = 0x10;
    private const uint NimAdd = 0x00;
    private const uint NimModify = 0x01;
    private const uint NimDelete = 0x02;
    private const uint NiifUser = 0x04;

    private const uint MfString = 0x0000;
    private const uint MfSeparator = 0x0800;
    private const uint TpmRightButton = 0x0002;
    private const uint TpmReturnCmd = 0x0100;

    private const int MenuShow = 1;
    private const int MenuCheck = 2;
    private const int MenuExit = 3;

    private const uint ImageIcon = 1;
    private const uint LrLoadFromFile = 0x0010;
    private const int SmCxSmIcon = 49;
    private const int SmCySmIcon = 50;

    private const int WsPopup = unchecked((int)0x80000000);
    private const int WsExToolWindow = 0x00000080;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WndClassEx
    {
        public uint cbSize;
        public uint style;
        public IntPtr lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public IntPtr hInstance;
        public IntPtr hIcon;
        public IntPtr hCursor;
        public IntPtr hbrBackground;
        [MarshalAs(UnmanagedType.LPWStr)] public string? lpszMenuName;
        [MarshalAs(UnmanagedType.LPWStr)] public string lpszClassName;
        public IntPtr hIconSm;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NotifyIconData
    {
        public int cbSize;
        public IntPtr hWnd;
        public uint uID;
        public uint uFlags;
        public uint uCallbackMessage;
        public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string szTip;
        public uint dwState;
        public uint dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string szInfo;
        public uint uTimeoutOrVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string szInfoTitle;
        public uint dwInfoFlags;
        public Guid guidItem;
        public IntPtr hBalloonIcon;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Point
    {
        public int X;
        public int Y;
    }

    private delegate IntPtr WndProcDelegate(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandleW(string? lpModuleName);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern ushort RegisterClassExW(ref WndClassEx lpwcx);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool UnregisterClassW(string lpClassName, IntPtr hInstance);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateWindowExW(
        int dwExStyle, string lpClassName, string lpWindowName, int dwStyle,
        int x, int y, int nWidth, int nHeight,
        IntPtr hWndParent, IntPtr hMenu, IntPtr hInstance, IntPtr lpParam);

    [DllImport("user32.dll")]
    private static extern bool DestroyWindow(IntPtr hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr DefWindowProcW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint RegisterWindowMessageW(string lpString);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool PostMessageW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out Point lpPoint);

    [DllImport("user32.dll")]
    private static extern IntPtr CreatePopupMenu();

    [DllImport("user32.dll")]
    private static extern bool DestroyMenu(IntPtr hMenu);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool AppendMenuW(IntPtr hMenu, uint uFlags, UIntPtr uIDNewItem, string? lpNewItem);

    [DllImport("user32.dll")]
    private static extern int TrackPopupMenu(IntPtr hMenu, uint uFlags, int x, int y, int nReserved, IntPtr hWnd, IntPtr prcRect);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern bool Shell_NotifyIconW(uint dwMessage, ref NotifyIconData lpData);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr LoadImageW(IntPtr hInst, string name, uint type, int cx, int cy, uint fuLoad);

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr hIcon);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);

    private readonly WndProcDelegate _wndProc;
    private readonly IntPtr _hInstance;
    private readonly IntPtr _iconHandle;
    private readonly uint _taskbarCreatedMessage;
    private readonly string _tooltip;
    private IntPtr _hwnd;
    private bool _iconAdded;
    private bool _disposed;

    public event Action? ShowRequested;
    public event Action? CheckRequested;
    public event Action? ExitRequested;
    public event Action? BalloonClicked;

    public bool IsAvailable => _hwnd != IntPtr.Zero && _iconAdded;

    public TrayIconService(string iconPath, string tooltip = "GitHub Release 监控工具")
    {
        _tooltip = tooltip.Length > 120 ? tooltip[..120] : tooltip;
        _wndProc = WndProc;
        _hInstance = GetModuleHandleW(null);
        _taskbarCreatedMessage = RegisterWindowMessageW("TaskbarCreated");

        // 托盘小图标：优先从 ICO 文件加载；失败则用系统默认应用程序图标兜底
        if (!string.IsNullOrWhiteSpace(iconPath) && File.Exists(iconPath))
        {
            var cx = Math.Max(16, GetSystemMetrics(SmCxSmIcon));
            var cy = Math.Max(16, GetSystemMetrics(SmCySmIcon));
            _iconHandle = LoadImageW(IntPtr.Zero, iconPath, ImageIcon, cx, cy, LrLoadFromFile);
        }

        if (_iconHandle == IntPtr.Zero)
            _iconHandle = LoadImageW(IntPtr.Zero, "#32512", ImageIcon, 16, 16, 0);

        try
        {
            var wc = new WndClassEx
            {
                cbSize = (uint)Marshal.SizeOf<WndClassEx>(),
                lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProc),
                hInstance = _hInstance,
                lpszClassName = WindowClassName,
            };
            var atom = RegisterClassExW(ref wc);
            if (atom == 0)
            {
                var err = Marshal.GetLastWin32Error();
                // 类可能已被注册（例如异常重启）；尝试直接创建窗口
                AppLog.Warn($"托盘窗口类注册失败(可能已存在): Win32Error={err}");
            }

            _hwnd = CreateWindowExW(
                WsExToolWindow, WindowClassName, "GitHub Release Monitor Tray",
                WsPopup, 0, 0, 0, 0,
                IntPtr.Zero, IntPtr.Zero, _hInstance, IntPtr.Zero);

            if (_hwnd == IntPtr.Zero)
            {
                AppLog.Warn($"创建托盘隐藏窗口失败: Win32Error={Marshal.GetLastWin32Error()}");
                return;
            }

            _iconAdded = AddIcon();
            AppLog.Info(_iconAdded
                ? $"托盘图标已创建: hwnd=0x{_hwnd.ToInt64():X}"
                : $"托盘图标添加失败: hwnd=0x{_hwnd.ToInt64():X}, Win32Error={Marshal.GetLastWin32Error()}");
        }
        catch (Exception ex)
        {
            AppLog.Error($"初始化托盘图标失败: {ex.Message}", ex);
            _hwnd = IntPtr.Zero;
            _iconAdded = false;
        }
    }

    private NotifyIconData CreateIconData(uint flags)
    {
        return new NotifyIconData
        {
            cbSize = Marshal.SizeOf<NotifyIconData>(),
            hWnd = _hwnd,
            uID = TrayIconId,
            uFlags = flags,
            uCallbackMessage = CallbackMessage,
            hIcon = _iconAdded ? _iconHandle : IntPtr.Zero,
            szTip = _tooltip,
            szInfo = "",
            szInfoTitle = "",
        };
    }

    private bool AddIcon()
    {
        if (_hwnd == IntPtr.Zero) return false;
        var data = CreateIconData(NifMessage | NifIcon | NifTip);
        if (Shell_NotifyIconW(NimAdd, ref data))
        {
            _iconAdded = true;
            return true;
        }
        // 某些情况下托盘里已有残留图标：先删除再添加
        var deleteData = CreateIconData(0);
        Shell_NotifyIconW(NimDelete, ref deleteData);
        _iconAdded = Shell_NotifyIconW(NimAdd, ref data);
        return _iconAdded;
    }

    /// <summary>在右下角弹出托盘气泡通知（最多 63 字标题 + 255 字正文）。</summary>
    public bool ShowBalloon(string title, string message)
    {
        if (_disposed || _hwnd == IntPtr.Zero) return false;
        if (!_iconAdded && !AddIcon()) return false;

        var info = string.IsNullOrEmpty(message) ? "" : message.Length > 255 ? message[..252] + "..." : message;
        var infoTitle = string.IsNullOrEmpty(title) ? "" : title.Length > 60 ? title[..60] : title;

        var data = CreateIconData(NifInfo | NifIcon | NifMessage | NifTip);
        data.szInfo = info;
        data.szInfoTitle = infoTitle;
        data.dwInfoFlags = NiifUser; // 使用应用图标，不需要声音提示时保持默认
        data.hBalloonIcon = _iconHandle;
        data.uTimeoutOrVersion = 10000;

        var ok = Shell_NotifyIconW(NimModify, ref data);
        if (!ok)
        {
            AppLog.Warn($"托盘气泡发送失败: Win32Error={Marshal.GetLastWin32Error()}");
        }
        return ok;
    }

    private IntPtr WndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        try
        {
            if (_taskbarCreatedMessage != 0 && msg == _taskbarCreatedMessage)
            {
                // Explorer 重启后需要重新添加托盘图标
                _iconAdded = false;
                _iconAdded = AddIcon();
                AppLog.Info($"资源管理器重启，已重新添加托盘图标: ok={_iconAdded}");
                return IntPtr.Zero;
            }

            if (msg == CallbackMessage)
            {
                var evt = (uint)(lParam.ToInt64() & 0xFFFF);
                switch (evt)
                {
                    case WmLButtonUp:
                    case WmLButtonDblClk:
                        Invoke(ShowRequested, nameof(ShowRequested));
                        break;
                    case WmRButtonUp:
                    case WmContextMenu:
                        ShowContextMenu();
                        break;
                    case NinBalloonUserClick:
                        Invoke(BalloonClicked, nameof(BalloonClicked));
                        break;
                }
                return IntPtr.Zero;
            }

            if (msg == 0x0111) // WM_COMMAND
            {
                var id = (int)(wParam.ToInt64() & 0xFFFF);
                HandleMenuCommand(id);
                return IntPtr.Zero;
            }
        }
        catch (Exception ex)
        {
            AppLog.Error($"托盘窗口消息处理异常: msg=0x{msg:X}, {ex.Message}", ex);
        }

        return DefWindowProcW(hWnd, msg, wParam, lParam);
    }

    private static void Invoke(Action? handler, string name)
    {
        try
        {
            handler?.Invoke();
        }
        catch (Exception ex)
        {
            AppLog.Error($"托盘事件 {name} 处理异常: {ex.Message}", ex);
        }
    }

    private void ShowContextMenu()
    {
        var menu = CreatePopupMenu();
        if (menu == IntPtr.Zero) return;
        try
        {
            AppendMenuW(menu, MfString, (UIntPtr)MenuShow, "显示主窗口");
            AppendMenuW(menu, MfString, (UIntPtr)MenuCheck, "立即检查更新");
            AppendMenuW(menu, MfSeparator, UIntPtr.Zero, null);
            AppendMenuW(menu, MfString, (UIntPtr)MenuExit, "退出");
            SetForegroundWindow(_hwnd);
            GetCursorPos(out var pt);
            var cmd = TrackPopupMenu(menu, TpmReturnCmd | TpmRightButton, pt.X, pt.Y, 0, _hwnd, IntPtr.Zero);
            PostMessageW(_hwnd, 0x0000, IntPtr.Zero, IntPtr.Zero); // WM_NULL，确保菜单正确关闭
            HandleMenuCommand(cmd);
        }
        finally
        {
            DestroyMenu(menu);
        }
    }

    private void HandleMenuCommand(int id)
    {
        switch (id)
        {
            case MenuShow:
                Invoke(ShowRequested, nameof(ShowRequested));
                break;
            case MenuCheck:
                Invoke(CheckRequested, nameof(CheckRequested));
                break;
            case MenuExit:
                Invoke(ExitRequested, nameof(ExitRequested));
                break;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_hwnd != IntPtr.Zero)
        {
            try
            {
                var deleteData = CreateIconData(0);
                Shell_NotifyIconW(NimDelete, ref deleteData);
                DestroyWindow(_hwnd);
                UnregisterClassW(WindowClassName, _hInstance);
            }
            catch (Exception ex)
            {
                AppLog.Warn($"销毁托盘图标失败: {ex.Message}");
            }
            _hwnd = IntPtr.Zero;
        }
        if (_iconHandle != IntPtr.Zero)
            DestroyIcon(_iconHandle);
        _iconAdded = false;
    }
}
