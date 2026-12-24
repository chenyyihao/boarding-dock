using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace AirportFIDS;

/// <summary>
/// 直接停靠在 Windows 系统任务栏上的原生质感航班弹出按钮：
/// - 基于 WS_EX_LAYERED + UpdateLayeredWindow 逐像素透明渲染，静止态无多余黑框与 DWM 阴影，完全融入 Win11 Mica/Acrylic 任务栏
/// - 自动识别系统深色/浅色任务栏主题、任务栏实际高度（标准 48dip / 紧凑 40dip / 顶部或侧边任务栏）与多屏 DPI 缩放
/// - 监听前台事件与轻量 Z 序守卫，点击任务栏或切换应用绝不被 Shell_TrayWnd 盖住；全屏视频/游戏或任务栏自动隐藏时自动隐身
/// - 支持在任务栏上直接按住左右拖动、右键预设停靠（最左 / 偏左空位 / 托盘左侧避开时钟 / 自动适配）及设置面板滑块实时微调
/// </summary>
internal sealed class SidebarHandleForm : Form
{
    public const int LogicalWidth = 152;
    public const int LogicalDefaultHeight = 40;
    public const int LogicalEdgeMargin = 6;
    public const int DefaultLeftPresetDip = 12;

    private const int WS_EX_LAYERED = 0x00080000;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int WS_EX_NOACTIVATE = 0x08000000;
    private const int WS_EX_TOPMOST = 0x00000008;

    private const int WM_MOUSEACTIVATE = 0x0021;
    private const int MA_NOACTIVATE = 3;
    private const int WM_WINDOWPOSCHANGED = 0x0047;

    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOMOVE = 0x0002;
    private const uint SWP_NOZORDER = 0x0004;
    private const uint SWP_NOACTIVATE = 0x0010;
    private const uint SWP_SHOWWINDOW = 0x0040;
    private const uint SWP_HIDEWINDOW = 0x0080;
    private static readonly IntPtr HWND_TOPMOST = new(-1);

    private const uint GW_HWNDPREV = 3;
    private const uint EVENT_SYSTEM_FOREGROUND = 0x0003;
    private const uint WINEVENT_OUTOFCONTEXT = 0x0000;
    private const uint WINEVENT_SKIPOWNPROCESS = 0x0002;

    private const byte AC_SRC_OVER = 0x00;
    private const byte AC_SRC_ALPHA = 0x01;
    private const int ULW_ALPHA = 0x02;

    private delegate void WinEventDelegate(
        IntPtr hWinEventHook,
        uint eventType,
        IntPtr hwnd,
        int idObject,
        int idChild,
        uint dwEventThread,
        uint dwmsEventTime);

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;

        public Rectangle ToRectangle() => Rectangle.FromLTRB(Left, Top, Right, Bottom);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
        public POINT(int x, int y) { X = x; Y = y; }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SIZE
    {
        public int CX;
        public int CY;
        public SIZE(int cx, int cy) { CX = cx; CY = cy; }
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct BLENDFUNCTION
    {
        public byte BlendOp;
        public byte BlendFlags;
        public byte SourceConstantAlpha;
        public byte AlphaFormat;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindow(string? lpClassName, string? lpWindowName);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindowEx(IntPtr hwndParent, IntPtr hwndChildAfter, string? lpszClass, string? lpszWindow);

    [DllImport("user32.dll")]
    private static extern bool IsWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("user32.dll")]
    private static extern IntPtr GetWindow(IntPtr hWnd, uint uCmd);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hWnd, System.Text.StringBuilder lpClassName, int nMaxCount);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hwnd);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);

    [DllImport("user32.dll")]
    private static extern IntPtr SetWinEventHook(
        uint eventMin,
        uint eventMax,
        IntPtr hmodWinEventProc,
        WinEventDelegate lpfnWinEventProc,
        uint idProcess,
        uint idThread,
        uint dwFlags);

    [DllImport("user32.dll")]
    private static extern bool UnhookWinEvent(IntPtr hWinEventHook);

    [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern bool UpdateLayeredWindow(
        IntPtr hwnd,
        IntPtr hdcDst,
        ref POINT pptDst,
        ref SIZE psize,
        IntPtr hdcSrc,
        ref POINT pptSrc,
        int crKey,
        ref BLENDFUNCTION pblend,
        int dwFlags);

    [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern IntPtr GetDC(IntPtr hWnd);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

    [DllImport("gdi32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern IntPtr CreateCompatibleDC(IntPtr hDC);

    [DllImport("gdi32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern bool DeleteDC(IntPtr hdc);

    [DllImport("gdi32.dll", ExactSpelling = true)]
    private static extern IntPtr SelectObject(IntPtr hDC, IntPtr hObject);

    [DllImport("gdi32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern bool DeleteObject(IntPtr hObject);

    [DllImport("shell32.dll")]
    private static extern int SHQueryUserNotificationState(out int pquns);

    private readonly IntPtr _ownerMainHwnd;
    private readonly System.Windows.Forms.Timer _syncTimer;
    private WinEventDelegate? _winEventProc;
    private IntPtr _foregroundHook;

    private Screen _targetScreen = Screen.PrimaryScreen ?? Screen.AllScreens[0];
    private IntPtr _taskbarHwnd;
    private Rectangle _taskbarRect;
    private bool _isVerticalTaskbar;
    private bool _isLightTaskbar;
    private bool _desiredVisible;
    private bool _temporarilyHidden;
    private bool _inZOrderSync;

    private string _edge = "left";
    private bool _sidebarOpen;
    private bool _hovered;
    private bool _pressed;
    private bool _pointerDown;
    private bool _dragged;
    private bool _positionLocked;
    private Point _dragStartScreen;
    private int _dragStartLeft;
    private int _dragStartTop;
    private int _savedOffsetDip = -1; // -1 = 自动跟随弹出方向（左停靠在最左，右停靠在系统托盘左侧）
    private int _effectiveDpi = 96;
    private string _airportCode = "PEK";
    private string _airportLabel = "北京首都";
    private string _viewLabel = "出港";
    private Image? _iconBitmap;

    private readonly ContextMenuStrip _menu;
    private readonly ToolStripMenuItem _toggleItem;
    private readonly ToolStripMenuItem _edgeLeftItem;
    private readonly ToolStripMenuItem _edgeRightItem;
    private readonly ToolStripMenuItem _lockPosItem;

    public event Action? Clicked;
    public event Action<int>? HorizontalPositionChanged;
    public event Action<bool>? PositionLockChanged;
    public event Action? ResetPositionRequested;
    public event Action<string>? EdgeSelected;
    public event Action? SwitchToWidgetRequested;
    public event Action? OpenSettingsRequested;
    public event Action? ExitRequested;

    public SidebarHandleForm(string iconPngPath, IntPtr ownerMainHwnd)
    {
        _ownerMainHwnd = ownerMainHwnd;

        AutoScaleMode = AutoScaleMode.None;
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        ShowInTaskbar = false;
        TopMost = true;
        DoubleBuffered = false;
        Cursor = Cursors.Hand;
        Size = new Size(LogicalWidth, LogicalDefaultHeight);

        _isLightTaskbar = ReadIsLightTaskbarTheme();
        LoadIconBitmap(iconPngPath);

        _menu = new ContextMenuStrip();
        _toggleItem = new ToolStripMenuItem("展开航班侧边栏 (Alt+W)", null, (_, _) => Clicked?.Invoke());
        _menu.Items.Add(_toggleItem);
        _menu.Items.Add(new ToolStripSeparator());

        _edgeLeftItem = new ToolStripMenuItem("从屏幕左侧弹出", null, (_, _) => EdgeSelected?.Invoke("left"));
        _edgeRightItem = new ToolStripMenuItem("从屏幕右侧弹出", null, (_, _) => EdgeSelected?.Invoke("right"));
        _menu.Items.Add(_edgeLeftItem);
        _menu.Items.Add(_edgeRightItem);

        var posMenu = new ToolStripMenuItem("任务栏停靠位置");
        posMenu.DropDownItems.Add("任务栏最左侧", null, (_, _) => ApplyPresetAndNotify("left"));
        posMenu.DropDownItems.Add("任务栏偏左空位", null, (_, _) => ApplyPresetAndNotify("center-left"));
        posMenu.DropDownItems.Add("系统托盘左侧（避开时钟）", null, (_, _) => ApplyPresetAndNotify("tray-left"));
        posMenu.DropDownItems.Add("自动跟随弹出方向", null, (_, _) => ResetPositionRequested?.Invoke());
        posMenu.DropDownItems.Add(new ToolStripSeparator());
        _lockPosItem = new ToolStripMenuItem("锁定按钮位置") { CheckOnClick = false };
        _lockPosItem.Click += (_, _) =>
        {
            _positionLocked = !_positionLocked;
            SyncMenuState();
            PositionLockChanged?.Invoke(_positionLocked);
        };
        posMenu.DropDownItems.Add(_lockPosItem);
        _menu.Items.Add(posMenu);

        _menu.Items.Add(new ToolStripSeparator());
        _menu.Items.Add("切换为桌面小组件模式", null, (_, _) => SwitchToWidgetRequested?.Invoke());
        _menu.Items.Add("打开设置面板", null, (_, _) => OpenSettingsRequested?.Invoke());
        _menu.Items.Add("退出程序", null, (_, _) => ExitRequested?.Invoke());

        _syncTimer = new System.Windows.Forms.Timer { Interval = 400 };
        _syncTimer.Tick += (_, _) => SyncWithTaskbar(forceRender: false);

        MouseEnter += OnHandleMouseEnter;
        MouseLeave += OnHandleMouseLeave;
        MouseDown += OnHandleMouseDown;
        MouseMove += OnHandleMouseMove;
        MouseUp += OnHandleMouseUp;

        SystemEvents.UserPreferenceChanged += OnSystemPreferenceChanged;
        SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
    }

    protected override bool ShowWithoutActivation => true;

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= WS_EX_LAYERED | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE | WS_EX_TOPMOST;
            return cp;
        }
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        InstallForegroundHook();
        RenderLayeredSurface();
    }

    protected override void OnHandleDestroyed(EventArgs e)
    {
        UninstallForegroundHook();
        base.OnHandleDestroyed(e);
    }

    protected override void WndProc(ref Message m)
    {
        // 点击任务栏按钮绝不抢占前台焦点，避免触发主侧边栏 Deactivate 造成「收起瞬间又反弹展开」
        if (m.Msg == WM_MOUSEACTIVATE)
        {
            m.Result = (IntPtr)MA_NOACTIVATE;
            return;
        }
        base.WndProc(ref m);
        if (m.Msg == WM_WINDOWPOSCHANGED && _desiredVisible && !_temporarilyHidden && !_inZOrderSync)
        {
            EnsureAboveTaskbar();
        }
    }

    protected override void OnPaintBackground(PaintEventArgs e)
    {
        // UpdateLayeredWindow 接管整个逐像素透明表面，跳过默认背景擦除
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        // 表面由 RenderLayeredSurface() 原子提交
    }

    public float DpiScale => Math.Max(1.0f, _effectiveDpi / 96f);

    public int CurrentOffsetDip
    {
        get
        {
            if (_taskbarRect.IsEmpty) return Math.Max(0, _savedOffsetDip);
            var s = DpiScale;
            if (_isVerticalTaskbar)
            {
                return Math.Max(0, (int)Math.Round((Top - _taskbarRect.Top) / s));
            }
            return Math.Max(0, (int)Math.Round((Left - _taskbarRect.Left) / s));
        }
    }

    public int MaxOffsetDip
    {
        get
        {
            if (_taskbarRect.IsEmpty) return 1400;
            var s = DpiScale;
            var marginPx = (int)Math.Round(LogicalEdgeMargin * s);
            if (_isVerticalTaskbar)
            {
                var maxSpan = Math.Max(0, _taskbarRect.Height - Height - marginPx * 2);
                return Math.Max(0, (int)Math.Round(maxSpan / s));
            }
            var maxW = Math.Max(0, _taskbarRect.Width - Width - marginPx * 2);
            return Math.Max(0, (int)Math.Round(maxW / s));
        }
    }

    public int ComputePresetOffsetDip(string preset)
    {
        RefreshTaskbarGeometry();
        var s = DpiScale;
        var marginPx = (int)Math.Round(LogicalEdgeMargin * s);
        var btnW = Math.Max((int)Math.Round(LogicalWidth * s), Width);
        var maxDip = Math.Max(0, (int)Math.Round(Math.Max(0, _taskbarRect.Width - btnW - marginPx) / s));

        return preset switch
        {
            "left" => Math.Clamp(DefaultLeftPresetDip, LogicalEdgeMargin, Math.Max(LogicalEdgeMargin, maxDip)),
            "center-left" => Math.Clamp((int)Math.Round(_taskbarRect.Width * 0.18 / s), LogicalEdgeMargin, Math.Max(LogicalEdgeMargin, maxDip)),
            "tray-left" => ComputeTrayLeftOffsetDip(btnW, s, maxDip),
            _ => -1
        };
    }

    private int ComputeTrayLeftOffsetDip(int btnW, float s, int maxDip)
    {
        var gapPx = (int)Math.Round(8f * s);
        if (_taskbarHwnd != IntPtr.Zero && IsWindow(_taskbarHwnd))
        {
            var trayHwnd = FindWindowEx(_taskbarHwnd, IntPtr.Zero, "TrayNotifyWnd", null);
            if (trayHwnd != IntPtr.Zero && GetWindowRect(trayHwnd, out var trayRect))
            {
                var tr = trayRect.ToRectangle();
                if (tr.Width > 20 && tr.Left > _taskbarRect.Left + btnW)
                {
                    var offsetPx = tr.Left - _taskbarRect.Left - btnW - gapPx;
                    return Math.Clamp((int)Math.Round(offsetPx / s), LogicalEdgeMargin, Math.Max(LogicalEdgeMargin, maxDip));
                }
            }
        }
        // 回退估算：Win11 系统托盘+时间区通常占右侧 ~265dip
        var fallbackPx = _taskbarRect.Width - btnW - (int)Math.Round(265f * s);
        return Math.Clamp((int)Math.Round(fallbackPx / s), LogicalEdgeMargin, Math.Max(LogicalEdgeMargin, maxDip));
    }

    private void ApplyPresetAndNotify(string preset)
    {
        var offsetDip = ComputePresetOffsetDip(preset);
        _savedOffsetDip = offsetDip;
        SyncWithTaskbar(forceRender: true);
        HorizontalPositionChanged?.Invoke(offsetDip);
    }

    public void SetDesiredVisibility(bool visible)
    {
        _desiredVisible = visible;
        if (!visible)
        {
            _syncTimer.Stop();
            _temporarilyHidden = false;
            if (Visible) Hide();
            return;
        }

        _temporarilyHidden = false;
        SyncWithTaskbar(forceRender: true);
        if (!_syncTimer.Enabled) _syncTimer.Start();
    }

    public void UpdateBadgeInfo(string airportCode, string airportLabel, string viewMode)
    {
        _airportCode = string.IsNullOrWhiteSpace(airportCode) ? "PEK" : airportCode.Trim().ToUpperInvariant();
        _airportLabel = string.IsNullOrWhiteSpace(airportLabel) ? "航班大屏" : airportLabel.Trim();
        _viewLabel = viewMode == "arr" ? "进港" : "出港";
        if (IsHandleCreated && Visible) RenderLayeredSurface();
    }

    public void UpdateOpenState(bool isOpen)
    {
        if (_sidebarOpen == isOpen) return;
        _sidebarOpen = isOpen;
        SyncMenuState();
        if (IsHandleCreated && Visible) RenderLayeredSurface();
    }

    public void UpdatePlacement(string edge, Screen targetScreen, int savedOffsetDip, bool locked, int fallbackDpi = 96)
    {
        _edge = edge == "right" ? "right" : "left";
        _targetScreen = targetScreen ?? Screen.PrimaryScreen ?? Screen.AllScreens[0];
        _savedOffsetDip = savedOffsetDip;
        _positionLocked = locked;
        if (fallbackDpi >= 96 && _effectiveDpi < 96) _effectiveDpi = fallbackDpi;

        SyncMenuState();
        SyncWithTaskbar(forceRender: true);
    }

    private void SyncMenuState()
    {
        _toggleItem.Text = _sidebarOpen ? "收起航班侧边栏 (Alt+W)" : "展开航班侧边栏 (Alt+W)";
        _edgeLeftItem.Checked = _edge == "left";
        _edgeRightItem.Checked = _edge == "right";
        _lockPosItem.Checked = _positionLocked;
    }

    private void InstallForegroundHook()
    {
        if (_foregroundHook != IntPtr.Zero) return;
        _winEventProc = OnForegroundWinEvent;
        _foregroundHook = SetWinEventHook(
            EVENT_SYSTEM_FOREGROUND,
            EVENT_SYSTEM_FOREGROUND,
            IntPtr.Zero,
            _winEventProc,
            0,
            0,
            WINEVENT_OUTOFCONTEXT | WINEVENT_SKIPOWNPROCESS);
    }

    private void UninstallForegroundHook()
    {
        if (_foregroundHook != IntPtr.Zero)
        {
            try { UnhookWinEvent(_foregroundHook); } catch { }
            _foregroundHook = IntPtr.Zero;
        }
        _winEventProc = null;
    }

    private void OnForegroundWinEvent(IntPtr hWinEventHook, uint eventType, IntPtr hwnd, int idObject, int idChild, uint dwEventThread, uint dwmsEventTime)
    {
        if (!_desiredVisible || IsDisposed || !IsHandleCreated) return;
        try
        {
            BeginInvoke(() =>
            {
                if (!IsDisposed && _desiredVisible)
                {
                    SyncWithTaskbar(forceRender: false);
                }
            });
        }
        catch
        {
            // 忽略窗口关闭瞬间的派发
        }
    }

    private void OnSystemPreferenceChanged(object? sender, UserPreferenceChangedEventArgs e)
    {
        if (IsDisposed || !IsHandleCreated) return;
        try
        {
            BeginInvoke(() =>
            {
                if (IsDisposed) return;
                var light = ReadIsLightTaskbarTheme();
                if (light != _isLightTaskbar)
                {
                    _isLightTaskbar = light;
                    if (_desiredVisible && !_temporarilyHidden) RenderLayeredSurface();
                }
            });
        }
        catch { }
    }

    private void OnDisplaySettingsChanged(object? sender, EventArgs e)
    {
        if (IsDisposed || !IsHandleCreated) return;
        try
        {
            BeginInvoke(() =>
            {
                if (!IsDisposed && _desiredVisible) SyncWithTaskbar(forceRender: true);
            });
        }
        catch { }
    }

    private void RefreshTaskbarGeometry()
    {
        var screen = _targetScreen ?? Screen.PrimaryScreen ?? Screen.AllScreens[0];
        IntPtr foundHwnd = IntPtr.Zero;
        Rectangle foundRect = Rectangle.Empty;

        // 1. 优先匹配目标显示器上的主任务栏（Shell_TrayWnd）或副屏任务栏（Shell_SecondaryTrayWnd）
        var primaryTb = FindWindow("Shell_TrayWnd", null);
        if (primaryTb != IntPtr.Zero && GetWindowRect(primaryTb, out var pRect))
        {
            var pr = pRect.ToRectangle();
            if (pr.Width > 0 && pr.Height > 0 && IntersectsScreen(pr, screen.Bounds))
            {
                foundHwnd = primaryTb;
                foundRect = pr;
            }
        }

        if (foundHwnd == IntPtr.Zero)
        {
            var sec = IntPtr.Zero;
            for (var i = 0; i < 16; i++)
            {
                sec = FindWindowEx(IntPtr.Zero, sec, "Shell_SecondaryTrayWnd", null);
                if (sec == IntPtr.Zero) break;
                if (GetWindowRect(sec, out var sRect))
                {
                    var sr = sRect.ToRectangle();
                    if (sr.Width > 0 && sr.Height > 0 && IntersectsScreen(sr, screen.Bounds))
                    {
                        foundHwnd = sec;
                        foundRect = sr;
                        break;
                    }
                }
            }
        }

        // 2. 副屏未开启任务栏时，回退到主任务栏
        if (foundHwnd == IntPtr.Zero && primaryTb != IntPtr.Zero && GetWindowRect(primaryTb, out var fbRect))
        {
            var fbr = fbRect.ToRectangle();
            if (fbr.Width > 0 && fbr.Height > 0)
            {
                foundHwnd = primaryTb;
                foundRect = fbr;
            }
        }

        // 3. 兜底根据屏幕 Bounds 与 WorkingArea 推导任务栏区域
        if (foundRect.IsEmpty || foundRect.Width <= 0 || foundRect.Height <= 0)
        {
            foundRect = InferTaskbarRectFromScreen(screen);
        }

        _taskbarHwnd = foundHwnd;
        _taskbarRect = foundRect;
        _isVerticalTaskbar = _taskbarRect.Height > _taskbarRect.Width;

        // 读取任务栏所在显示器的真实 DPI，确保多屏混合缩放像素级对齐
        var dpi = 0u;
        if (_taskbarHwnd != IntPtr.Zero)
        {
            try { dpi = GetDpiForWindow(_taskbarHwnd); } catch { }
        }
        if (dpi < 96 && IsHandleCreated)
        {
            try { dpi = GetDpiForWindow(Handle); } catch { }
        }
        _effectiveDpi = dpi >= 96 ? (int)dpi : Math.Max(96, DeviceDpi);
    }

    private static bool IntersectsScreen(Rectangle rect, Rectangle screenBounds)
    {
        var inter = Rectangle.Intersect(rect, screenBounds);
        return inter.Width >= 16 && inter.Height >= 16;
    }

    private static Rectangle InferTaskbarRectFromScreen(Screen screen)
    {
        var b = screen.Bounds;
        var wa = screen.WorkingArea;
        if (b.Bottom - wa.Bottom >= 24) return new Rectangle(b.Left, wa.Bottom, b.Width, b.Bottom - wa.Bottom);
        if (wa.Top - b.Top >= 24) return new Rectangle(b.Left, b.Top, b.Width, wa.Top - b.Top);
        if (wa.Left - b.Left >= 24) return new Rectangle(b.Left, b.Top, wa.Left - b.Left, b.Height);
        if (b.Right - wa.Right >= 24) return new Rectangle(wa.Right, b.Top, b.Right - wa.Right, b.Height);
        return new Rectangle(b.Left, b.Bottom - 48, b.Width, 48);
    }

    private bool IsTaskbarHiddenOrFullscreen()
    {
        // 1. 任务栏自动隐藏滑出屏幕时同步隐藏按钮
        var tbScreen = Screen.FromRectangle(_taskbarRect);
        var visibleStrip = Rectangle.Intersect(_taskbarRect, tbScreen.Bounds);
        if (visibleStrip.Width < 18 || visibleStrip.Height < 18) return true;
        if (_taskbarHwnd != IntPtr.Zero && IsWindow(_taskbarHwnd) && !IsWindowVisible(_taskbarHwnd)) return true;

        // 2. 其他全屏应用（全屏视频、游戏、PPT 演示等）占据当前屏幕时自动隐身，绝不遮挡画面
        try
        {
            if (SHQueryUserNotificationState(out var state) == 0 && (state == 3 || state == 4))
            {
                return true;
            }
        }
        catch { }

        var fg = GetForegroundWindow();
        if (fg == IntPtr.Zero || fg == Handle || fg == _ownerMainHwnd || fg == _taskbarHwnd) return false;
        if (!IsWindowVisible(fg) || IsIconic(fg)) return false;

        var cls = new System.Text.StringBuilder(64);
        GetClassName(fg, cls, cls.Capacity);
        var clsName = cls.ToString();
        if (clsName is "Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd") return false;

        if (GetWindowRect(fg, out var fgRect))
        {
            var r = fgRect.ToRectangle();
            var sb = tbScreen.Bounds;
            if (r.Left <= sb.Left + 2 && r.Top <= sb.Top + 2 && r.Right >= sb.Right - 2 && r.Bottom >= sb.Bottom - 2)
            {
                return true;
            }
        }
        return false;
    }

    private void SyncWithTaskbar(bool forceRender)
    {
        if (!_desiredVisible || IsDisposed) return;

        var prevTbRect = _taskbarRect;
        var prevDpi = _effectiveDpi;
        RefreshTaskbarGeometry();

        if (!_pointerDown && IsTaskbarHiddenOrFullscreen())
        {
            if (!_temporarilyHidden)
            {
                _temporarilyHidden = true;
                if (Visible) Hide();
            }
            return;
        }

        var wasTempHidden = _temporarilyHidden;
        _temporarilyHidden = false;

        var s = DpiScale;
        var marginPx = (int)Math.Round(LogicalEdgeMargin * s);
        int w, h, x, y;

        if (_isVerticalTaskbar)
        {
            w = Math.Clamp(_taskbarRect.Width - (int)Math.Round(6f * s), (int)Math.Round(44f * s), (int)Math.Round(LogicalWidth * s));
            h = (int)Math.Round(52f * s);
            var minY = _taskbarRect.Top + marginPx;
            var maxY = Math.Max(minY, _taskbarRect.Bottom - h - marginPx);
            var defaultY = _edge == "right" ? maxY : minY;
            y = _savedOffsetDip >= 0
                ? Math.Clamp(_taskbarRect.Top + (int)Math.Round(_savedOffsetDip * s), minY, maxY)
                : defaultY;
            x = _taskbarRect.Left + (_taskbarRect.Width - w) / 2;
        }
        else
        {
            // 与 Win11 原生 48dip 任务栏按钮（40dip 高，上下各留 4dip 呼吸间距）严格对齐，紧凑任务栏自动等比收缩
            h = Math.Clamp(_taskbarRect.Height - (int)Math.Round(8f * s), (int)Math.Round(26f * s), (int)Math.Round(44f * s));
            w = (int)Math.Round(LogicalWidth * s);
            var minX = _taskbarRect.Left + marginPx;
            var maxX = Math.Max(minX, _taskbarRect.Right - w - marginPx);

            int targetDip;
            if (_savedOffsetDip >= 0)
            {
                targetDip = _savedOffsetDip;
            }
            else if (_edge == "right")
            {
                var maxDip = Math.Max(0, (int)Math.Round((maxX - _taskbarRect.Left) / s));
                targetDip = ComputeTrayLeftOffsetDip(w, s, maxDip);
            }
            else
            {
                targetDip = DefaultLeftPresetDip;
            }

            x = Math.Clamp(_taskbarRect.Left + (int)Math.Round(targetDip * s), minX, maxX);
            y = _taskbarRect.Top + (_taskbarRect.Height - h) / 2;
        }

        var geometryChanged =
            x != Left || y != Top || w != Width || h != Height ||
            prevTbRect != _taskbarRect || prevDpi != _effectiveDpi;

        if (!Visible)
        {
            if (!IsHandleCreated) CreateHandle();
            _inZOrderSync = true;
            try
            {
                SetWindowPos(Handle, HWND_TOPMOST, x, y, w, h, SWP_NOACTIVATE);
                RenderLayeredSurface();
                Show();
                SetWindowPos(Handle, HWND_TOPMOST, x, y, w, h, SWP_NOACTIVATE | SWP_SHOWWINDOW);
            }
            finally
            {
                _inZOrderSync = false;
            }
            RenderLayeredSurface();
            return;
        }

        if (geometryChanged && !_pointerDown)
        {
            _inZOrderSync = true;
            try
            {
                SetWindowPos(Handle, HWND_TOPMOST, x, y, w, h, SWP_NOACTIVATE);
            }
            finally
            {
                _inZOrderSync = false;
            }
            RenderLayeredSurface();
        }
        else
        {
            if (forceRender || wasTempHidden) RenderLayeredSurface();
            EnsureAboveTaskbar();
        }
    }

    private void EnsureAboveTaskbar()
    {
        if (!IsHandleCreated || !Visible || _taskbarHwnd == IntPtr.Zero || !IsWindow(_taskbarHwnd)) return;
        if (IsAboveTaskbar(_taskbarHwnd)) return;

        _inZOrderSync = true;
        try
        {
            SetWindowPos(Handle, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
        }
        finally
        {
            _inZOrderSync = false;
        }
    }

    private bool IsAboveTaskbar(IntPtr taskbarHwnd)
    {
        // 从 Shell_TrayWnd 向上（GW_HWNDPREV）遍历：只要在它上方找到自己，就说明未被任务栏遮挡，零多余调用
        var cur = GetWindow(taskbarHwnd, GW_HWNDPREV);
        for (var i = 0; i < 48 && cur != IntPtr.Zero; i++)
        {
            if (cur == Handle) return true;
            cur = GetWindow(cur, GW_HWNDPREV);
        }
        return false;
    }

    private void OnHandleMouseEnter(object? sender, EventArgs e)
    {
        if (_hovered) return;
        _hovered = true;
        RenderLayeredSurface();
    }

    private void OnHandleMouseLeave(object? sender, EventArgs e)
    {
        if (!_hovered || _pointerDown) return;
        _hovered = false;
        _pressed = false;
        RenderLayeredSurface();
    }

    private void OnHandleMouseDown(object? sender, MouseEventArgs e)
    {
        if (e.Button != MouseButtons.Left) return;
        _pointerDown = true;
        _pressed = true;
        _dragged = false;
        _dragStartScreen = Cursor.Position;
        _dragStartLeft = Left;
        _dragStartTop = Top;
        Capture = true;
        RenderLayeredSurface();
    }

    private void OnHandleMouseMove(object? sender, MouseEventArgs e)
    {
        if (!_pointerDown || _positionLocked) return;
        var cur = Cursor.Position;
        var delta = _isVerticalTaskbar ? cur.Y - _dragStartScreen.Y : cur.X - _dragStartScreen.X;
        if (!_dragged && Math.Abs(delta) >= 6)
        {
            _dragged = true;
            _pressed = false;
            Cursor = _isVerticalTaskbar ? Cursors.SizeNS : Cursors.SizeWE;
            RenderLayeredSurface();
        }
        if (_dragged)
        {
            var marginPx = (int)Math.Round(LogicalEdgeMargin * DpiScale);
            int nextX = Left;
            int nextY = Top;
            if (_isVerticalTaskbar)
            {
                var minY = _taskbarRect.Top + marginPx;
                var maxY = Math.Max(minY, _taskbarRect.Bottom - Height - marginPx);
                nextY = Math.Clamp(_dragStartTop + delta, minY, maxY);
            }
            else
            {
                var minX = _taskbarRect.Left + marginPx;
                var maxX = Math.Max(minX, _taskbarRect.Right - Width - marginPx);
                nextX = Math.Clamp(_dragStartLeft + delta, minX, maxX);
            }

            if (nextX != Left || nextY != Top)
            {
                _inZOrderSync = true;
                try
                {
                    SetWindowPos(Handle, HWND_TOPMOST, nextX, nextY, 0, 0, SWP_NOSIZE | SWP_NOACTIVATE);
                }
                finally
                {
                    _inZOrderSync = false;
                }
            }
        }
    }

    private void OnHandleMouseUp(object? sender, MouseEventArgs e)
    {
        if (e.Button == MouseButtons.Right)
        {
            SetForegroundWindow(Handle);
            _menu.Show(Cursor.Position);
            return;
        }
        if (e.Button != MouseButtons.Left || !_pointerDown) return;

        var wasDragged = _dragged;
        _pointerDown = false;
        _pressed = false;
        _dragged = false;
        Capture = false;
        Cursor = Cursors.Hand;

        if (wasDragged)
        {
            var offsetDip = CurrentOffsetDip;
            _savedOffsetDip = offsetDip;
            HorizontalPositionChanged?.Invoke(offsetDip);
            if (!ClientRectangle.Contains(PointToClient(Cursor.Position)))
            {
                _hovered = false;
            }
            RenderLayeredSurface();
        }
        else
        {
            RenderLayeredSurface();
            Clicked?.Invoke();
        }
    }

    private void RenderLayeredSurface()
    {
        if (!IsHandleCreated || IsDisposed || Width <= 0 || Height <= 0) return;

        using var bmp = new Bitmap(Width, Height, PixelFormat.Format32bppPArgb);
        using (var g = Graphics.FromImage(bmp))
        {
            g.Clear(Color.Transparent);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.CompositingQuality = CompositingQuality.HighQuality;
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            // 在 32 位透明分层位图上必须使用 AntiAliasGridFit，避免 ClearType 在透明背景留黑边
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;

            PaintTaskbarButton(g, Width, Height);
        }

        var screenDc = IntPtr.Zero;
        var memDc = IntPtr.Zero;
        var hBitmap = IntPtr.Zero;
        var oldBitmap = IntPtr.Zero;

        try
        {
            screenDc = GetDC(IntPtr.Zero);
            memDc = CreateCompatibleDC(screenDc);
            hBitmap = bmp.GetHbitmap(Color.FromArgb(0));
            oldBitmap = SelectObject(memDc, hBitmap);

            var size = new SIZE(Width, Height);
            var srcPt = new POINT(0, 0);
            var dstPt = new POINT(Left, Top);
            var blend = new BLENDFUNCTION
            {
                BlendOp = AC_SRC_OVER,
                BlendFlags = 0,
                SourceConstantAlpha = 255,
                AlphaFormat = AC_SRC_ALPHA
            };

            UpdateLayeredWindow(Handle, screenDc, ref dstPt, ref size, memDc, ref srcPt, 0, ref blend, ULW_ALPHA);
        }
        finally
        {
            if (oldBitmap != IntPtr.Zero && memDc != IntPtr.Zero) SelectObject(memDc, oldBitmap);
            if (hBitmap != IntPtr.Zero) DeleteObject(hBitmap);
            if (memDc != IntPtr.Zero) DeleteDC(memDc);
            if (screenDc != IntPtr.Zero) ReleaseDC(IntPtr.Zero, screenDc);
        }
    }

    private void PaintTaskbarButton(Graphics g, int w, int h)
    {
        var s = DpiScale;
        var cornerR = Math.Max(4f, 5f * s);
        var pillRect = new RectangleF(0.5f, 0.5f, w - 1f, h - 1f);

        // 1. 逐像素命中底板（静止态 alpha=1 肉眼完全透明，与 Win11 原生任务栏无缝融为一体，同时整块可点可悬停）
        Color fillColor;
        Color borderColor;
        if (_dragged)
        {
            fillColor = _isLightTaskbar ? Color.FromArgb(46, 10, 43, 138) : Color.FromArgb(52, 247, 217, 58);
            borderColor = _isLightTaskbar ? Color.FromArgb(220, 10, 43, 138) : Color.FromArgb(235, 247, 217, 58);
        }
        else if (_pressed)
        {
            fillColor = _isLightTaskbar ? Color.FromArgb(26, 0, 0, 0) : Color.FromArgb(20, 255, 255, 255);
            borderColor = _isLightTaskbar ? Color.FromArgb(30, 0, 0, 0) : Color.FromArgb(34, 255, 255, 255);
        }
        else if (_sidebarOpen)
        {
            fillColor = _hovered
                ? (_isLightTaskbar ? Color.FromArgb(30, 0, 0, 0) : Color.FromArgb(38, 255, 255, 255))
                : (_isLightTaskbar ? Color.FromArgb(22, 0, 0, 0) : Color.FromArgb(26, 255, 255, 255));
            borderColor = _isLightTaskbar ? Color.FromArgb(34, 0, 0, 0) : Color.FromArgb(42, 255, 255, 255);
        }
        else if (_hovered)
        {
            fillColor = _isLightTaskbar ? Color.FromArgb(18, 0, 0, 0) : Color.FromArgb(24, 255, 255, 255);
            borderColor = _isLightTaskbar ? Color.FromArgb(22, 0, 0, 0) : Color.FromArgb(28, 255, 255, 255);
        }
        else
        {
            fillColor = Color.FromArgb(1, 0, 0, 0);
            borderColor = Color.Transparent;
        }

        using (var bgPath = BuildRoundedRect(pillRect, cornerR))
        {
            using (var bgBrush = new SolidBrush(fillColor))
            {
                g.FillPath(bgBrush, bgPath);
            }
            if (borderColor.A > 0)
            {
                using var borderPen = new Pen(borderColor, Math.Max(1f, s * (_dragged ? 1.4f : 0.9f)));
                g.DrawPath(borderPen, bgPath);
            }
        }

        // 2. 展开态底部绘制 Win11 任务栏原生激活指示条（居中 16dip × 3dip 圆角胶囊）
        if (_sidebarOpen && !_dragged)
        {
            var pillW = Math.Min(w - 16f * s, 18f * s);
            var pillH = Math.Max(2.5f, 3f * s);
            var indRect = new RectangleF((w - pillW) / 2f, h - pillH - 1f, pillW, pillH);
            var indColor = _isLightTaskbar ? Color.FromArgb(240, 10, 43, 138) : Color.FromArgb(245, 247, 217, 58);
            using var indPath = BuildRoundedRect(indRect, pillH / 2f);
            using var indBrush = new SolidBrush(indColor);
            g.FillPath(indBrush, indPath);
        }

        var pressDy = _pressed ? (int)Math.Round(1f * s) : 0;

        // 3. 垂直窄任务栏紧凑模式（仅显示图标 + 机场三字码）
        if (_isVerticalTaskbar && w < (int)Math.Round(110f * s))
        {
            var vIcon = Math.Clamp((int)Math.Round(22f * s), 16, Math.Max(16, w - 12));
            var vx = (w - vIcon) / 2;
            var vy = (int)Math.Round(6f * s) + pressDy;
            DrawBadgeIcon(g, vx, vy, vIcon);

            using var vFont = new Font("Microsoft YaHei UI", Math.Max(10f, 10.5f * s), FontStyle.Bold, GraphicsUnit.Pixel);
            var vColor = _sidebarOpen
                ? (_isLightTaskbar ? Color.FromArgb(10, 43, 138) : Color.FromArgb(247, 217, 58))
                : (_isLightTaskbar ? Color.FromArgb(24, 24, 28) : Color.White);
            using var vBrush = new SolidBrush(vColor);
            using var vFmt = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
            g.DrawString(_airportCode, vFont, vBrush, new RectangleF(2, vy + vIcon + 2, w - 4, h - vy - vIcon - 4), vFmt);
            return;
        }

        // 4. 标准水平任务栏布局（按任务栏实测高度自适应，标准 40dip 与紧凑 32dip 均不裁切）
        var compact = h < (int)Math.Round(35f * s);
        var iconSize = Math.Clamp((int)Math.Round((compact ? 20f : 24f) * s), 16, Math.Max(16, h - 8));
        var iconX = (int)Math.Round(8f * s);
        var iconY = (h - iconSize) / 2 + pressDy;
        DrawBadgeIcon(g, iconX, iconY, iconSize);

        var textLeft = iconX + iconSize + 8f * s;
        var chevronReserve = 18f * s;
        var textWidth = Math.Max(36f, w - textLeft - chevronReserve);
        var titleText = $"{_airportCode} {_viewLabel}";
        var subText = _airportLabel;

        var titlePx = (compact ? 11.2f : 12.2f) * s;
        var subPx = (compact ? 9.8f : 10.8f) * s;
        var titleColor = _sidebarOpen
            ? (_isLightTaskbar ? Color.FromArgb(10, 43, 138) : Color.FromArgb(247, 217, 58))
            : (_isLightTaskbar ? Color.FromArgb(24, 24, 28) : Color.White);
        var subColor = _isLightTaskbar
            ? Color.FromArgb(178, 24, 28, 36)
            : Color.FromArgb(204, 224, 232, 248);

        using var titleFont = new Font("Microsoft YaHei UI", titlePx, FontStyle.Bold, GraphicsUnit.Pixel);
        using var subFont = new Font("Microsoft YaHei UI", subPx, FontStyle.Regular, GraphicsUnit.Pixel);
        using var titleBrush = new SolidBrush(titleColor);
        using var subBrush = new SolidBrush(subColor);
        using var fmt = new StringFormat(StringFormat.GenericTypographic)
        {
            Trimming = StringTrimming.EllipsisCharacter,
            FormatFlags = StringFormatFlags.NoWrap | StringFormatFlags.NoClip,
            LineAlignment = StringAlignment.Center
        };

        var topPad = Math.Max(2f, (h - (compact ? 26f : 32f) * s) / 2f) - (_sidebarOpen ? 1f * s : 0f);
        var lineH = (compact ? 13f : 16f) * s;
        var titleRect = new RectangleF(textLeft, topPad + pressDy, textWidth, lineH);
        var subRect = new RectangleF(textLeft, topPad + lineH + pressDy, textWidth, lineH);
        g.DrawString(titleText, titleFont, titleBrush, titleRect, fmt);
        g.DrawString(subText, subFont, subBrush, subRect, fmt);

        // 5. 右侧精简方向指示箭头
        var pointRight = (_edge == "left" && !_sidebarOpen) || (_edge == "right" && _sidebarOpen);
        var cx = w - 10.5f * s;
        var cy = h / 2f + pressDy;
        var dx = 2.2f * s;
        var dy = 4.0f * s;
        var chevronColor = _sidebarOpen || _hovered
            ? (_isLightTaskbar ? Color.FromArgb(10, 43, 138) : Color.FromArgb(247, 217, 58))
            : (_isLightTaskbar ? Color.FromArgb(130, 24, 28, 36) : Color.FromArgb(150, 224, 232, 248));

        using var chevronPen = new Pen(chevronColor, Math.Max(1.3f, 1.6f * s))
        {
            StartCap = LineCap.Round,
            EndCap = LineCap.Round,
            LineJoin = LineJoin.Round
        };
        if (pointRight)
        {
            g.DrawLines(chevronPen, new[]
            {
                new PointF(cx - dx, cy - dy),
                new PointF(cx + dx, cy),
                new PointF(cx - dx, cy + dy)
            });
        }
        else
        {
            g.DrawLines(chevronPen, new[]
            {
                new PointF(cx + dx, cy - dy),
                new PointF(cx - dx, cy),
                new PointF(cx + dx, cy + dy)
            });
        }
    }

    private void DrawBadgeIcon(Graphics g, int x, int y, int size)
    {
        if (_iconBitmap != null)
        {
            g.DrawImage(_iconBitmap, x, y, size, size);
        }
        else
        {
            using var fallbackBrush = new SolidBrush(Color.FromArgb(10, 43, 138));
            g.FillEllipse(fallbackBrush, x, y, size, size);
        }
    }

    private void LoadIconBitmap(string iconPngPath)
    {
        try
        {
            if (File.Exists(iconPngPath))
            {
                using var fs = File.OpenRead(iconPngPath);
                using var img = Image.FromStream(fs);
                _iconBitmap = new Bitmap(img);
                return;
            }
            using var exeIcon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
            if (exeIcon != null)
            {
                _iconBitmap = exeIcon.ToBitmap();
            }
        }
        catch
        {
            _iconBitmap = null;
        }
    }

    private static bool ReadIsLightTaskbarTheme()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", false);
            var val = key?.GetValue("SystemUsesLightTheme");
            return val is int i && i == 1;
        }
        catch
        {
            return false;
        }
    }

    private static GraphicsPath BuildRoundedRect(RectangleF rect, float radius)
    {
        var path = new GraphicsPath();
        var d = Math.Min(radius * 2f, Math.Min(rect.Width, rect.Height));
        if (d <= 0.5f)
        {
            path.AddRectangle(rect);
            return path;
        }
        path.AddArc(rect.X, rect.Y, d, d, 180, 90);
        path.AddArc(rect.Right - d, rect.Y, d, d, 270, 90);
        path.AddArc(rect.Right - d, rect.Bottom - d, d, d, 0, 90);
        path.AddArc(rect.X, rect.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            SystemEvents.UserPreferenceChanged -= OnSystemPreferenceChanged;
            SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
            UninstallForegroundHook();
            _syncTimer.Stop();
            _syncTimer.Dispose();
            _iconBitmap?.Dispose();
            _menu.Dispose();
        }
        base.Dispose(disposing);
    }
}
