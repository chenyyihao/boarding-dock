using System.Collections.Concurrent;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;
using Microsoft.Win32;

namespace AirportFIDS;

internal sealed class MainForm : Form
{
    private const string VirtualHost = "fids.local";
    private const string AutoStartRegPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string AutoStartValueName = "AirportFIDSWidget";
    private const long MissingLogoTtlMs = 7L * 24 * 3600 * 1000;
    private static readonly UTF8Encoding Utf8NoBom = new(false);
    private static readonly HttpClient LogoHttpClient = CreateLogoHttpClient();

    private static HttpClient CreateLogoHttpClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(8) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AirportFIDS/1.0");
        return client;
    }

    private const int WM_NCLBUTTONDOWN = 0x00A1;
    private const int WM_WINDOWPOSCHANGING = 0x0046;
    private const int WM_HOTKEY = 0x0312;
    private const int HOTKEY_ID_SIDEBAR = 0x51D3;
    private const uint MOD_ALT = 0x0001;
    private const uint MOD_NOREPEAT = 0x4000;
    private const int SidebarMargin = 12;
    private const int HTCAPTION = 2;
    private const int HTLEFT = 10;
    private const int HTRIGHT = 11;
    private const int HTTOP = 12;
    private const int HTTOPLEFT = 13;
    private const int HTTOPRIGHT = 14;
    private const int HTBOTTOM = 15;
    private const int HTBOTTOMLEFT = 16;
    private const int HTBOTTOMRIGHT = 17;

    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOMOVE = 0x0002;
    private const uint SWP_NOZORDER = 0x0004;
    private const uint SWP_NOACTIVATE = 0x0010;
    private static readonly IntPtr HWND_BOTTOM = new(1);

    private const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
    private const int DWMWCP_ROUND = 2; // Windows 11 标准小组件圆角（8px 逻辑弧度）

    [DllImport("user32.dll")]
    private static extern bool ReleaseCapture();

    [DllImport("user32.dll")]
    private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);

    private const uint SPI_GETCLIENTAREAANIMATION = 0x1042;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SystemParametersInfo(uint uiAction, uint uiParam, out bool pvParam, uint fWinIni);

    private static bool IsClientAreaAnimationEnabled()
    {
        return !SystemParametersInfo(SPI_GETCLIENTAREAANIMATION, 0, out var enabled, 0) || enabled;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int WS_EX_APPWINDOW = 0x00040000;

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtr")]
    private static extern IntPtr GetWindowLongPtr64(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtr")]
    private static extern IntPtr SetWindowLongPtr64(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    [DllImport("dwmapi.dll")]
    private static extern int DwmFlush();

    [StructLayout(LayoutKind.Sequential)]
    private struct WINDOWPOS
    {
        public IntPtr hwnd;
        public IntPtr hwndInsertAfter;
        public int x;
        public int y;
        public int cx;
        public int cy;
        public uint flags;
    }

    private readonly LaunchOptions _options;
    private readonly WebView2 _webView;
    private readonly string _appRoot;
    private readonly string _dataDir;
    private readonly string _settingsPath;
    private readonly string _missingLogosPath;
    private readonly ConcurrentDictionary<string, byte> _logoDownloadsInFlight = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, long> _missingLogoCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _nativeFetchCts = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _logoDownloadGate = new(3, 3);
    private readonly object _missingLogoFileLock = new();
    private readonly object _springLock = new();
    private HttpClient _cfApiHttpClient;
    private bool _directConnect = true;
    private string _preferredCfIps = string.Empty;
    private readonly System.Windows.Forms.Timer _boundsSaveTimer;
    private readonly NotifyIcon _trayIcon;
    private readonly ToolStripMenuItem _trayPrimaryItem;
    private readonly ToolStripMenuItem _trayModeWidgetItem;
    private readonly ToolStripMenuItem _trayModeSidebarItem;
    private readonly ToolStripMenuItem _trayLockItem;
    private readonly ToolStripMenuItem _trayLayerBottomItem;
    private readonly ToolStripMenuItem _trayLayerNormalItem;
    private readonly ToolStripMenuItem _trayLayerTopItem;
    private readonly ToolStripMenuItem _trayAutoStartItem;
    private readonly ToolStripMenuItem _trayFullscreenItem;
    private readonly ToolStripMenuItem _trayCheckUpdateItem;
    private SidebarHandleForm? _sidebarHandle;

    private JsonObject _settingsJson = new();
    private bool _isFullscreen;
    private bool _settingsOpen;
    private bool _updateModalOpen;
    private bool _autoCheckUpdates = true;
    private string _skippedUpdateVersion = string.Empty;
    private string _updateRepo = UpdateService.DefaultRepo;
    private UpdateInfo? _latestUpdateInfo;
    private CancellationTokenSource? _updateDownloadCts;
    private int _updateCheckRunning;
    private bool _lockPosition;
    private string _windowLayer = "normal"; // "bottom" | "normal" | "topmost"
    private bool _showInTaskbar = false;
    private double _widgetOpacity = 0.96;
    private Rectangle _widgetBounds;
    private string _displayMode = "widget"; // "widget" | "sidebar"
    private string _sidebarEdge = "left";   // "left" | "right"
    private int _sidebarWidth = 760;
    private int _sidebarHeight = 0;         // 0 = 自适应工作区全高
    private bool _sidebarAutoHide = true;
    private bool _sidebarShowEdgeHandle = true;
    private int _sidebarButtonX = -1;
    private bool _sidebarButtonLocked;
    private string _badgeAirportCode = "PEK";
    private string _badgeAirportLabel = "北京首都";
    private string _badgeViewMode = "dep";
    private bool _sidebarOpen = true;
    private volatile bool _sidebarAnimating;
    private volatile bool _sidebarAnimOpening;
    private int _springGeneration;
    private double _springX;
    private double _springV;
    private double _springTargetX;
    private double _springResponse = 0.34;
    private double _springDamping = 0.85;
    private int _springY;
    private bool _springReducedFade;
    private double _springOp;
    private double _springTargetOp;
    private int _posDispatchPending;
    private bool _isResizingSidebar;
    private bool _hotKeyRegistered;
    private long _sidebarOpenedTick;
    private long _sidebarClosedTick;
    private long _lastDeactivateCloseTick;
    private bool _initializing = true;
    private bool _isExiting;
    private bool _webReady;
    private long _lastFullscreenToggleTick;
    private long _tempFrontUntilTick;

    public MainForm(LaunchOptions options)
    {
        _options = options;
        _appRoot = ResolveAppRoot();
        _dataDir = Path.Combine(_appRoot, "data");
        _settingsPath = Path.Combine(_dataDir, "settings.json");
        _missingLogosPath = Path.Combine(_dataDir, "cache", "missing_logos.json");

        Directory.CreateDirectory(Path.Combine(_dataDir, "airlines"));
        Directory.CreateDirectory(Path.Combine(_dataDir, "cache"));
        Directory.CreateDirectory(Path.Combine(_dataDir, "webview2"));

        LoadSettingsFromDisk();
        LoadMissingLogoCache();
        _cfApiHttpClient = DirectHttpEngine.CreateClient(_directConnect, DirectHttpEngine.ParsePreferredIps(_preferredCfIps));
        _ = Task.Run(() => UpdateService.CleanupOldDownloadedInstallers(_dataDir));

        Text = "机场航班桌面小组件";
        BackColor = Color.FromArgb(5, 7, 14);
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        MinimumSize = new Size(520, 280);
        KeyPreview = true;

        try
        {
            Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
        }
        catch
        {
            // 图标读取失败时使用默认图标
        }

        _widgetBounds = ComputeInitialWidgetBounds();
        Bounds = _displayMode == "sidebar" ? ComputeSidebarOpenBounds() : _widgetBounds;
        Opacity = _widgetOpacity;
        ShowInTaskbar = _displayMode == "sidebar" ? false : _showInTaskbar;
        TopMost = _displayMode == "sidebar" || _windowLayer == "topmost";

        _webView = new WebView2
        {
            Dock = DockStyle.Fill,
            DefaultBackgroundColor = Color.FromArgb(5, 7, 14)
        };
        Controls.Add(_webView);

        _boundsSaveTimer = new System.Windows.Forms.Timer { Interval = 350 };
        _boundsSaveTimer.Tick += (_, _) =>
        {
            _boundsSaveTimer.Stop();
            PersistWindowGeometry();
            NotifyFrontendWindowState();
        };

        // 系统托盘图标与右键菜单（保证贴附桌面或侧边栏收起时随时可展开、切换模式与退出）
        var trayMenu = new ContextMenuStrip();
        _trayPrimaryItem = new ToolStripMenuItem("显示 / 聚焦小组件", null, (_, _) => OnTrayPrimaryAction());
        trayMenu.Items.Add(_trayPrimaryItem);
        trayMenu.Items.Add("打开设置面板", null, (_, _) => OpenSettingsFromTray());

        var modeMenu = new ToolStripMenuItem("显示模式");
        _trayModeWidgetItem = new ToolStripMenuItem("桌面小组件模式", null, (_, _) => SetDisplayMode("widget", persist: true));
        _trayModeSidebarItem = new ToolStripMenuItem("Windows 弹出侧边栏模式", null, (_, _) => SetDisplayMode("sidebar", persist: true));
        modeMenu.DropDownItems.AddRange(new ToolStripItem[] { _trayModeWidgetItem, _trayModeSidebarItem });
        trayMenu.Items.Add(modeMenu);

        trayMenu.Items.Add(new ToolStripSeparator());
        trayMenu.Items.Add("切换出港 / 进港", null, (_, _) => SendHostCommand("toggleView"));
        trayMenu.Items.Add("立即刷新航班", null, (_, _) => SendHostCommand("refresh"));
        trayMenu.Items.Add(new ToolStripSeparator());

        _trayLockItem = new ToolStripMenuItem("锁定位置与大小") { CheckOnClick = false };
        _trayLockItem.Click += (_, _) => SetLockPosition(!_lockPosition, persist: true);
        trayMenu.Items.Add(_trayLockItem);

        var layerMenu = new ToolStripMenuItem("桌面层级");
        _trayLayerBottomItem = new ToolStripMenuItem("贴附桌面底层", null, (_, _) => SetWindowLayer("bottom", persist: true));
        _trayLayerNormalItem = new ToolStripMenuItem("普通浮动窗口", null, (_, _) => SetWindowLayer("normal", persist: true));
        _trayLayerTopItem = new ToolStripMenuItem("始终置顶显示", null, (_, _) => SetWindowLayer("topmost", persist: true));
        layerMenu.DropDownItems.AddRange(new ToolStripItem[] { _trayLayerBottomItem, _trayLayerNormalItem, _trayLayerTopItem });
        trayMenu.Items.Add(layerMenu);

        _trayFullscreenItem = new ToolStripMenuItem("全屏大屏模式 (F11)", null, (_, _) => ToggleFullscreenDebounced());
        trayMenu.Items.Add(_trayFullscreenItem);
        trayMenu.Items.Add("重置默认位置与大小", null, (_, _) => ResetWidgetBounds());
        trayMenu.Items.Add("打开数据与缓存目录", null, (_, _) => OpenDataFolder());
        trayMenu.Items.Add(new ToolStripSeparator());

        _trayAutoStartItem = new ToolStripMenuItem("开机自动启动") { CheckOnClick = false };
        _trayAutoStartItem.Click += (_, _) => ToggleAutoStart();
        trayMenu.Items.Add(_trayAutoStartItem);

        trayMenu.Items.Add(new ToolStripSeparator());
        _trayCheckUpdateItem = new ToolStripMenuItem($"检查软件更新 (v{UpdateService.GetCurrentVersion()})", null, (_, _) => TriggerUpdateCheckFromTray());
        trayMenu.Items.Add(_trayCheckUpdateItem);
        trayMenu.Items.Add("退出程序", null, (_, _) => ExitApplication());

        _trayIcon = new NotifyIcon
        {
            Text = "机场航班桌面小组件",
            Icon = Icon ?? SystemIcons.Application,
            ContextMenuStrip = trayMenu,
            Visible = true
        };
        _trayIcon.MouseClick += (_, me) =>
        {
            if (me.Button != MouseButtons.Left) return;
            if (_displayMode == "sidebar")
            {
                if (!_sidebarOpen && Environment.TickCount64 - _sidebarClosedTick < 360) return;
                ToggleSidebar();
            }
        };
        _trayIcon.DoubleClick += (_, _) =>
        {
            if (_displayMode == "widget") ShowWidgetFromTray();
        };
        _trayIcon.BalloonTipClicked += (_, _) =>
        {
            if (_latestUpdateInfo is { HasUpdate: true })
            {
                RevealWindowForUpdate();
                SendUpdateCheckResult(_latestUpdateInfo, manual: true);
            }
        };

        SyncTrayMenuChecks();

        Load += OnFormLoad;
        Move += OnBoundsMutated;
        Resize += OnBoundsMutated;
        Deactivate += OnFormDeactivate;
        FormClosing += OnFormClosing;
    }

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            // 在隐藏任务栏图标或侧边栏模式下设为工具窗口样式，避免出现在 Alt+Tab 干扰列表
            if ((_displayMode == "sidebar" || !_showInTaskbar) && !_isFullscreen)
            {
                cp.ExStyle |= WS_EX_TOOLWINDOW;
            }
            return cp;
        }
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        ApplyDwmCorners();
        _hotKeyRegistered = RegisterHotKey(Handle, HOTKEY_ID_SIDEBAR, MOD_ALT | MOD_NOREPEAT, (uint)Keys.W);
    }

    protected override void OnHandleDestroyed(EventArgs e)
    {
        if (_hotKeyRegistered)
        {
            UnregisterHotKey(Handle, HOTKEY_ID_SIDEBAR);
            _hotKeyRegistered = false;
        }
        base.OnHandleDestroyed(e);
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == WM_HOTKEY && m.WParam.ToInt32() == HOTKEY_ID_SIDEBAR)
        {
            if (_displayMode == "sidebar")
            {
                ToggleSidebar();
            }
            else
            {
                ShowWidgetFromTray();
            }
            return;
        }
        if (m.Msg == WM_WINDOWPOSCHANGING && !_isFullscreen && _displayMode == "widget" && _windowLayer == "bottom" && Environment.TickCount64 > _tempFrontUntilTick)
        {
            var pos = Marshal.PtrToStructure<WINDOWPOS>(m.LParam);
            pos.hwndInsertAfter = HWND_BOTTOM;
            Marshal.StructureToPtr(pos, m.LParam, true);
        }
        base.WndProc(ref m);
    }

    private void ApplyDwmCorners()
    {
        try
        {
            var pref = _isFullscreen ? 1 : DWMWCP_ROUND; // 1 = DWMWCP_DONOTROUND, 2 = DWMWCP_ROUND (8px)
            DwmSetWindowAttribute(Handle, DWMWA_WINDOW_CORNER_PREFERENCE, ref pref, sizeof(int));
        }
        catch
        {
            // Windows 10 不支持该 DWM 属性时静默忽略
        }
    }

    private async void OnFormLoad(object? sender, EventArgs e)
    {
        _initializing = false;

        var shouldStartFullscreen = _options.ForceFullscreen ?? ReadStartFullscreenDefault();
        if (shouldStartFullscreen)
        {
            SetFullscreen(true);
        }
        else if (_displayMode == "sidebar")
        {
            EnsureSidebarHandleCreated();
            OpenSidebar(animate: true);
        }
        else if (_windowLayer == "bottom")
        {
            SendToDesktopBottom();
        }

        var webEntry = Path.Combine(_appRoot, "web", "index.html");
        if (!File.Exists(webEntry))
        {
            MessageBox.Show(
                $"未找到大屏前端文件：\n{webEntry}\n\n请确认 web 文件夹与程序位于同一目录。",
                "机场航班桌面小组件",
                MessageBoxButtons.OK,
                MessageBoxIcon.Error);
            ExitApplication();
            return;
        }

        try
        {
            var airlinesDir = Path.Combine(_dataDir, "airlines");
            var userDataDir = Path.Combine(_dataDir, "webview2");

            var envOptions = new CoreWebView2EnvironmentOptions
            {
                AdditionalBrowserArguments = "--enable-precise-memory-info --disable-background-timer-throttling=false"
            };

            var env = await CoreWebView2Environment.CreateAsync(null, userDataDir, envOptions);
            await _webView.EnsureCoreWebView2Async(env);

            var core = _webView.CoreWebView2;

            core.SetVirtualHostNameToFolderMapping(
                VirtualHost,
                _appRoot,
                CoreWebView2HostResourceAccessKind.Allow);

            // 自动扫描 data\airlines\*.png、已保存设置与当前窗口状态注入前端，实现首帧零闪烁
            var localLogos = Directory.EnumerateFiles(airlinesDir, "*.png")
                .Select(p => Path.GetFileNameWithoutExtension(p).ToUpperInvariant())
                .Where(code => !string.IsNullOrWhiteSpace(code))
                .Distinct()
                .ToArray();

            var bootScript =
                $"window.FIDS_IS_DESKTOP_HOST = true;\n" +
                $"window.FIDS_LOCAL_AIRLINE_LOGOS = {JsonSerializer.Serialize(localLogos)};\n" +
                $"window.FIDS_SAVED_SETTINGS = {_settingsJson.ToJsonString()};\n" +
                $"window.FIDS_WINDOW_STATE = {BuildWindowStateJson()};\n";
            await core.AddScriptToExecuteOnDocumentCreatedAsync(bootScript);

            core.Settings.AreDefaultContextMenusEnabled = false;
            core.Settings.IsStatusBarEnabled = false;
            core.Settings.IsZoomControlEnabled = false;
            core.Settings.IsPinchZoomEnabled = false;
            core.Settings.IsSwipeNavigationEnabled = false;
            core.Settings.AreBrowserAcceleratorKeysEnabled = true;
            core.Settings.AreDevToolsEnabled = true;

            core.WebMessageReceived += OnWebMessageReceived;
            _webView.KeyDown += OnAnyKeyDown;

            _webReady = true;
            core.Navigate(BuildStartUrl());

            if (_autoCheckUpdates)
            {
                _ = Task.Run(async () =>
                {
                    await Task.Delay(4500).ConfigureAwait(false);
                    if (!IsDisposed && !_isExiting)
                    {
                        await RunUpdateCheckAsync(manual: false).ConfigureAwait(false);
                    }
                });
            }
        }
        catch (WebView2RuntimeNotFoundException)
        {
            MessageBox.Show(
                "当前系统未检测到 Microsoft Edge WebView2 运行时。\n请前往微软官网安装 WebView2 Runtime 后重新启动程序。",
                "缺少运行组件",
                MessageBoxButtons.OK,
                MessageBoxIcon.Warning);
            ExitApplication();
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                $"小组件内核初始化失败：\n{ex.Message}",
                "启动异常",
                MessageBoxButtons.OK,
                MessageBoxIcon.Error);
            ExitApplication();
        }
    }

    private void OnBoundsMutated(object? sender, EventArgs e)
    {
        if (_initializing || _isFullscreen || _sidebarAnimating || WindowState != FormWindowState.Normal) return;
        if (_displayMode == "sidebar")
        {
            if (!_sidebarOpen) return;
            var wa = GetSidebarScreen().WorkingArea;
            var bottomReserve = GetSidebarBottomReserve();
            var maxH = Math.Max(MinimumSize.Height, wa.Height - SidebarMargin - bottomReserve);
            _sidebarWidth = Math.Clamp(Bounds.Width, MinimumSize.Width, Math.Max(MinimumSize.Width, wa.Width - SidebarMargin * 2));
            _sidebarHeight = Math.Abs(Bounds.Height - maxH) <= 10 ? 0 : Math.Clamp(Bounds.Height, MinimumSize.Height, maxH);
            _boundsSaveTimer.Stop();
            _boundsSaveTimer.Start();
            return;
        }
        _widgetBounds = Bounds;
        _boundsSaveTimer.Stop();
        _boundsSaveTimer.Start();
    }

    private void OnFormClosing(object? sender, FormClosingEventArgs e)
    {
        if (!_isExiting && e.CloseReason == CloseReason.UserClosing)
        {
            PersistWindowGeometry();
        }
        StopSidebarSpring();
        _boundsSaveTimer.Stop();
        foreach (var kv in _nativeFetchCts)
        {
            try { kv.Value.Cancel(); } catch { }
        }
        _nativeFetchCts.Clear();
        try { _updateDownloadCts?.Cancel(); } catch { }
        _updateDownloadCts?.Dispose();
        _updateDownloadCts = null;
        if (_sidebarHandle != null && !_sidebarHandle.IsDisposed)
        {
            _sidebarHandle.Close();
            _sidebarHandle.Dispose();
            _sidebarHandle = null;
        }
        _trayIcon.Visible = false;
        _trayIcon.Dispose();
    }

    private string BuildStartUrl()
    {
        var baseUrl = $"https://{VirtualHost}/web/index.html";
        if (_options.QueryOverrides.Count == 0) return baseUrl;

        var parts = _options.QueryOverrides.Select(kv =>
            $"{Uri.EscapeDataString(kv.Key)}={Uri.EscapeDataString(kv.Value)}");
        return $"{baseUrl}?{string.Join("&", parts)}";
    }

    private void OnWebMessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        try
        {
            var raw = e.TryGetWebMessageAsString();
            if (string.IsNullOrWhiteSpace(raw)) return;
            using var doc = JsonDocument.Parse(raw);
            var root = doc.RootElement;
            if (!root.TryGetProperty("type", out var typeProp)) return;

            var type = typeProp.GetString();
            switch (type)
            {
                case "startDrag":
                    BeginInvoke(() =>
                    {
                        if (_isFullscreen || _lockPosition || _displayMode == "sidebar") return;
                        ReleaseCapture();
                        SendMessage(Handle, WM_NCLBUTTONDOWN, (IntPtr)HTCAPTION, IntPtr.Zero);
                    });
                    break;

                case "startResize":
                    if (root.TryGetProperty("edge", out var edgeProp))
                    {
                        var edge = edgeProp.GetString() ?? "";
                        BeginInvoke(() =>
                        {
                            if (_isFullscreen) return;
                            if (_displayMode == "widget" && _lockPosition) return;
                            if (_displayMode == "sidebar")
                            {
                                // 侧边栏仅允许拖动非停靠侧与上下边调整尺寸
                                if (_sidebarEdge == "left" && edge.Contains('w')) return;
                                if (_sidebarEdge == "right" && edge.Contains('e')) return;
                            }
                            var ht = edge switch
                            {
                                "n" => HTTOP,
                                "s" => HTBOTTOM,
                                "w" => HTLEFT,
                                "e" => HTRIGHT,
                                "nw" => HTTOPLEFT,
                                "ne" => HTTOPRIGHT,
                                "sw" => HTBOTTOMLEFT,
                                "se" => HTBOTTOMRIGHT,
                                _ => 0
                            };
                            if (ht != 0)
                            {
                                _isResizingSidebar = _displayMode == "sidebar";
                                try
                                {
                                    ReleaseCapture();
                                    SendMessage(Handle, WM_NCLBUTTONDOWN, (IntPtr)ht, IntPtr.Zero);
                                }
                                finally
                                {
                                    _isResizingSidebar = false;
                                }
                            }
                        });
                    }
                    break;

                case "setDisplayMode":
                    if (root.TryGetProperty("mode", out var modeProp))
                    {
                        var nextMode = modeProp.GetString() ?? "widget";
                        BeginInvoke(() => SetDisplayMode(nextMode, persist: true));
                    }
                    break;

                case "toggleSidebar":
                    BeginInvoke(ToggleSidebar);
                    break;

                case "closeSidebar":
                    BeginInvoke(() =>
                    {
                        if (_displayMode == "sidebar") CloseSidebar(animate: true);
                    });
                    break;

                case "previewSidebarBounds":
                    {
                        var cloned = root.Clone();
                        BeginInvoke(() => PreviewSidebarBoundsFromJson(cloned));
                    }
                    break;

                case "previewTaskbarButton":
                    {
                        var cloned = root.Clone();
                        BeginInvoke(() => PreviewTaskbarButtonFromJson(cloned));
                    }
                    break;

                case "setSidebarEdge":
                    if (root.TryGetProperty("edge", out var sbEdgeProp))
                    {
                        var nextEdge = sbEdgeProp.GetString() ?? "left";
                        BeginInvoke(() => SetSidebarEdge(nextEdge, persist: true));
                    }
                    break;

                case "updateBadgeInfo":
                    {
                        var code = root.TryGetProperty("code", out var cp) ? (cp.GetString() ?? "") : "";
                        var label = root.TryGetProperty("label", out var lp) ? (lp.GetString() ?? "") : "";
                        var view = root.TryGetProperty("view", out var vp) ? (vp.GetString() ?? "dep") : "dep";
                        BeginInvoke(() =>
                        {
                            if (!string.IsNullOrWhiteSpace(code)) _badgeAirportCode = code.Trim().ToUpperInvariant();
                            if (!string.IsNullOrWhiteSpace(label)) _badgeAirportLabel = label.Trim();
                            _badgeViewMode = view == "arr" ? "arr" : "dep";
                            _sidebarHandle?.UpdateBadgeInfo(_badgeAirportCode, _badgeAirportLabel, _badgeViewMode);
                        });
                    }
                    break;

                case "toggleFullscreen":
                    BeginInvoke(ToggleFullscreenDebounced);
                    break;

                case "exitFullscreen":
                    BeginInvoke(() =>
                    {
                        if (_isFullscreen) SetFullscreen(false);
                    });
                    break;

                case "setOpacity":
                    if (root.TryGetProperty("opacity", out var opProp) && opProp.TryGetDouble(out var opVal))
                    {
                        BeginInvoke(() =>
                        {
                            _widgetOpacity = Math.Clamp(opVal, 0.45, 1.0);
                            Opacity = _widgetOpacity;
                        });
                    }
                    break;

                case "setLockPosition":
                    if (root.TryGetProperty("locked", out var lockProp))
                    {
                        var locked = lockProp.GetBoolean();
                        BeginInvoke(() => SetLockPosition(locked, persist: true));
                    }
                    break;

                case "setWindowLayer":
                    if (root.TryGetProperty("layer", out var layerProp))
                    {
                        var layer = layerProp.GetString() ?? "normal";
                        BeginInvoke(() => SetWindowLayer(layer, persist: true));
                    }
                    break;

                case "applyWindowBounds":
                    {
                        var cloned = root.Clone();
                        BeginInvoke(() => ApplyBoundsFromJson(cloned, persist: false));
                    }
                    break;

                case "resetWindowBounds":
                    BeginInvoke(ResetWidgetBounds);
                    break;

                case "saveSettings":
                    if (root.TryGetProperty("settings", out var settingsProp))
                    {
                        var rawSettings = settingsProp.GetRawText();
                        BeginInvoke(() => ApplyAndSaveSettings(rawSettings));
                    }
                    break;

                case "openDataFolder":
                    BeginInvoke(OpenDataFolder);
                    break;

                case "settingsState":
                    if (root.TryGetProperty("open", out var openProp))
                    {
                        _settingsOpen = openProp.GetBoolean();
                    }
                    break;

                case "updateModalState":
                    if (root.TryGetProperty("open", out var upOpenProp))
                    {
                        _updateModalOpen = upOpenProp.GetBoolean();
                    }
                    break;

                case "checkForUpdates":
                    {
                        var manual = !root.TryGetProperty("manual", out var mp) || mp.ValueKind != JsonValueKind.False;
                        _ = Task.Run(() => RunUpdateCheckAsync(manual));
                    }
                    break;

                case "startUpdateDownload":
                    _ = Task.Run(StartUpdateDownloadAsync);
                    break;

                case "cancelUpdateDownload":
                    try { _updateDownloadCts?.Cancel(); } catch { }
                    break;

                case "skipUpdateVersion":
                    if (root.TryGetProperty("version", out var svProp))
                    {
                        var ver = UpdateService.NormalizeVersion(svProp.GetString());
                        BeginInvoke(() =>
                        {
                            _skippedUpdateVersion = ver;
                            _settingsJson["skippedUpdateVersion"] = ver;
                            WriteSettingsToDisk();
                            NotifyFrontendWindowState();
                        });
                    }
                    break;

                case "openExternalUrl":
                    if (root.TryGetProperty("url", out var urlProp))
                    {
                        var url = (urlProp.GetString() ?? "").Trim();
                        BeginInvoke(() => OpenExternalUrlSafe(url));
                    }
                    break;

                case "minimizeToTray":
                    BeginInvoke(() =>
                    {
                        if (_isFullscreen) SetFullscreen(false);
                        if (_displayMode == "sidebar")
                        {
                            _lastDeactivateCloseTick = Environment.TickCount64;
                CloseSidebar(animate: true);
                        }
                        else
                        {
                            Hide();
                        }
                    });
                    break;

                case "closeApp":
                    BeginInvoke(ExitApplication);
                    break;

                case "saveCache":
                    if (root.TryGetProperty("file", out var fileProp) &&
                        root.TryGetProperty("payload", out var payloadProp))
                    {
                        var fileName = fileProp.GetString() ?? string.Empty;
                        var payloadText = payloadProp.GetString() ?? string.Empty;
                        if (Regex.IsMatch(fileName, @"^[A-Za-z0-9_-]{1,48}\.json$") && payloadText.Length <= 2_000_000)
                        {
                            _ = Task.Run(() => WriteCacheFileSafe(fileName, payloadText));
                        }
                    }
                    break;

                case "cacheAirlineLogo":
                    if (root.TryGetProperty("code", out var codeProp))
                    {
                        var rawCode = codeProp.GetString() ?? string.Empty;
                        QueueAirlineLogoCache(rawCode);
                    }
                    break;

                case "fetchHkgFlights":
                    if (root.TryGetProperty("reqId", out var reqIdProp) &&
                        root.TryGetProperty("date", out var dateProp))
                    {
                        var reqId = reqIdProp.GetString() ?? string.Empty;
                        var dateStr = dateProp.GetString() ?? string.Empty;
                        var isArrival = root.TryGetProperty("arrival", out var arrProp) && arrProp.ValueKind == JsonValueKind.True;
                        var timeoutMs = root.TryGetProperty("timeoutMs", out var tProp) && tProp.TryGetInt32(out var tv) ? tv : 15000;
                        if (reqId.Length > 0 && reqId.Length <= 64)
                        {
                            _ = Task.Run(() => FetchHkgFlightsAsync(reqId, dateStr, isArrival, timeoutMs));
                        }
                    }
                    break;

                case "fetchAirLabsFlights":
                    if (root.TryGetProperty("reqId", out var alReqProp) &&
                        root.TryGetProperty("paramName", out var alParamProp) &&
                        root.TryGetProperty("airport", out var alAirportProp) &&
                        root.TryGetProperty("apiKey", out var alKeyProp))
                    {
                        var reqId = alReqProp.GetString() ?? string.Empty;
                        var paramName = alParamProp.GetString() ?? string.Empty;
                        var airport = alAirportProp.GetString() ?? string.Empty;
                        var apiKey = alKeyProp.GetString() ?? string.Empty;
                        var statusFilter = root.TryGetProperty("status", out var alStProp) ? (alStProp.GetString() ?? string.Empty) : string.Empty;
                        var timeoutMs = root.TryGetProperty("timeoutMs", out var alTProp) && alTProp.TryGetInt32(out var alTv) ? alTv : 25000;
                        if (reqId.Length > 0 && reqId.Length <= 64)
                        {
                            _ = Task.Run(() => FetchAirLabsFlightsAsync(reqId, paramName, airport, statusFilter, apiKey, timeoutMs));
                        }
                    }
                    break;

                case "cancelNativeFetch":
                    if (root.TryGetProperty("reqId", out var cancelIdProp))
                    {
                        var cancelId = cancelIdProp.GetString() ?? string.Empty;
                        if (_nativeFetchCts.TryRemove(cancelId, out var cts))
                        {
                            try { cts.Cancel(); } catch { }
                        }
                    }
                    break;

                case "probeCloudflareIps":
                    _ = Task.Run(ProbeCloudflareIpsForUiAsync);
                    break;
            }
        }
        catch
        {
            // 忽略非法消息
        }
    }

    private void ApplyBoundsFromJson(JsonElement root, bool persist)
    {
        if (_displayMode == "sidebar") return;
        var wa = Screen.FromControl(this).WorkingArea;
        var w = root.TryGetProperty("width", out var wp) && wp.TryGetInt32(out var wi) ? wi : _widgetBounds.Width;
        var h = root.TryGetProperty("height", out var hp) && hp.TryGetInt32(out var hi) ? hi : _widgetBounds.Height;
        var x = root.TryGetProperty("x", out var xp) && xp.TryGetInt32(out var xi) ? xi : _widgetBounds.X;
        var y = root.TryGetProperty("y", out var yp) && yp.TryGetInt32(out var yi) ? yi : _widgetBounds.Y;

        w = Math.Clamp(w, MinimumSize.Width, Math.Max(MinimumSize.Width, wa.Width));
        h = Math.Clamp(h, MinimumSize.Height, Math.Max(MinimumSize.Height, wa.Height));

        var rect = ClampToVisibleScreens(new Rectangle(x, y, w, h));
        _widgetBounds = rect;
        if (_isFullscreen)
        {
            SetFullscreen(false);
        }
        Bounds = rect;
        if (persist) PersistWindowGeometry();
        NotifyFrontendWindowState();
    }

    private void PreviewSidebarBoundsFromJson(JsonElement root)
    {
        if (_displayMode != "sidebar") return;
        if (root.TryGetProperty("edge", out var ep))
        {
            var e = ep.GetString();
            if (e is "left" or "right" && e != _sidebarEdge)
            {
                _sidebarEdge = e;
            }
        }
        if (root.TryGetProperty("width", out var wp) && wp.TryGetInt32(out var wi))
        {
            _sidebarWidth = Math.Max(MinimumSize.Width, wi);
        }
        if (root.TryGetProperty("height", out var hp) && hp.TryGetInt32(out var hi))
        {
            _sidebarHeight = hi <= 0 ? 0 : Math.Max(MinimumSize.Height, hi);
        }
        if (!_isFullscreen)
        {
            var rect = ComputeSidebarOpenBounds();
            _sidebarOpen = true;
            StopSidebarSpring();
            Bounds = rect;
            if (!Visible) Show();
            Opacity = _widgetOpacity;
            ApplyDwmCorners();
            UpdateSidebarHandleVisibility();
            NotifyFrontendWindowState();
        }
    }

    private void PreviewTaskbarButtonFromJson(JsonElement root)
    {
        if (_displayMode != "sidebar") return;
        EnsureSidebarHandleCreated();
        if (_sidebarHandle == null) return;

        if (root.TryGetProperty("locked", out var lockProp) &&
            (lockProp.ValueKind == JsonValueKind.True || lockProp.ValueKind == JsonValueKind.False))
        {
            _sidebarButtonLocked = lockProp.GetBoolean();
        }

        if (root.TryGetProperty("preset", out var presetProp))
        {
            var preset = presetProp.GetString() ?? "auto";
            _sidebarButtonX = preset == "auto" ? -1 : _sidebarHandle.ComputePresetOffsetDip(preset);
        }
        else if (root.TryGetProperty("offsetDip", out var offProp) && offProp.TryGetInt32(out var offVal))
        {
            _sidebarButtonX = offVal < 0 ? -1 : offVal;
        }

        UpdateSidebarHandleVisibility();
        NotifyFrontendWindowState();
    }

    private void ApplyAndSaveSettings(string rawJson)
    {
        try
        {
            var node = JsonNode.Parse(rawJson) as JsonObject;
            if (node == null) return;

            foreach (var kv in node)
            {
                _settingsJson[kv.Key] = kv.Value?.DeepClone();
            }

            if (TryGetDouble(_settingsJson, "windowOpacity", out var op))
            {
                _widgetOpacity = Math.Clamp(op, 0.45, 1.0);
                if (!_sidebarAnimating) Opacity = _widgetOpacity;
            }

            if (TryGetBool(_settingsJson, "lockPosition", out var locked))
            {
                _lockPosition = locked;
            }

            if (TryGetString(_settingsJson, "sidebarEdge", out var sEdge) && (sEdge is "left" or "right"))
            {
                _sidebarEdge = sEdge;
            }
            if (TryGetInt(_settingsJson, "sidebarWidth", out var sw))
            {
                _sidebarWidth = Math.Max(MinimumSize.Width, sw);
            }
            if (TryGetInt(_settingsJson, "sidebarHeight", out var sh))
            {
                _sidebarHeight = sh <= 0 ? 0 : Math.Max(MinimumSize.Height, sh);
            }
            if (TryGetBool(_settingsJson, "sidebarAutoHide", out var sAutoHide))
            {
                _sidebarAutoHide = sAutoHide;
            }
            if (TryGetBool(_settingsJson, "sidebarShowEdgeHandle", out var sShowHandle))
            {
                _sidebarShowEdgeHandle = sShowHandle;
            }
            if (TryGetInt(_settingsJson, "sidebarButtonX", out var sBtnX))
            {
                _sidebarButtonX = sBtnX < 0 ? -1 : sBtnX;
            }
            if (TryGetBool(_settingsJson, "sidebarButtonLocked", out var sBtnLocked))
            {
                _sidebarButtonLocked = sBtnLocked;
            }

            var networkChanged = false;
            if (TryGetBool(_settingsJson, "directConnect", out var dc) && dc != _directConnect)
            {
                _directConnect = dc;
                networkChanged = true;
            }
            if (TryGetString(_settingsJson, "preferredCloudflareIps", out var cfIps))
            {
                var normalizedIps = cfIps.Trim();
                if (!string.Equals(normalizedIps, _preferredCfIps, StringComparison.Ordinal))
                {
                    _preferredCfIps = normalizedIps;
                    networkChanged = true;
                }
            }
            if (networkChanged)
            {
                RebuildCfHttpClient();
            }

            var requestedMode = TryGetString(_settingsJson, "displayMode", out var dm) && dm == "sidebar" ? "sidebar" : "widget";
            var modeChanged = requestedMode != _displayMode;

            if (TryGetString(_settingsJson, "windowLayer", out var layer))
            {
                _windowLayer = layer is "bottom" or "topmost" ? layer : "normal";
            }

            if (TryGetBool(_settingsJson, "showInTaskbar", out var taskbar))
            {
                _showInTaskbar = taskbar;
            }

            if (TryGetBool(_settingsJson, "autoStart", out var autoStart))
            {
                SetAutoStartRegistry(autoStart);
            }

            if (TryGetBool(_settingsJson, "autoCheckUpdates", out var autoUpd))
            {
                _autoCheckUpdates = autoUpd;
            }

            if (TryGetInt(_settingsJson, "windowX", out var gx) &&
                TryGetInt(_settingsJson, "windowY", out var gy) &&
                TryGetInt(_settingsJson, "windowWidth", out var gw) &&
                TryGetInt(_settingsJson, "windowHeight", out var gh))
            {
                var rect = ClampToVisibleScreens(new Rectangle(
                    gx,
                    gy,
                    Math.Max(MinimumSize.Width, gw),
                    Math.Max(MinimumSize.Height, gh)));
                _widgetBounds = rect;
                _settingsJson["windowX"] = rect.X;
                _settingsJson["windowY"] = rect.Y;
                _settingsJson["windowWidth"] = rect.Width;
                _settingsJson["windowHeight"] = rect.Height;
            }

            if (modeChanged)
            {
                SetDisplayMode(requestedMode, persist: false);
            }
            else if (_displayMode == "sidebar")
            {
                if (!_isFullscreen && _sidebarOpen)
                {
                    Bounds = ComputeSidebarOpenBounds();
                    ApplyDwmCorners();
                }
                UpdateSidebarHandleVisibility();
            }
            else
            {
                if (!_isFullscreen)
                {
                    Bounds = _widgetBounds;
                    TopMost = _windowLayer == "topmost";
                    if (_windowLayer == "bottom") SendToDesktopBottom();
                    ApplyTaskbarExStyle(_showInTaskbar);
                }
            }

            WriteSettingsToDisk();
            SyncTrayMenuChecks();
            NotifyFrontendWindowState();
        }
        catch
        {
            // 保存设置异常时保持运行稳定
        }
    }

    private void ApplyTaskbarExStyle(bool showInTaskbar)
    {
        try
        {
            if (!IsHandleCreated) return;
            var style = GetWindowLongPtr64(Handle, GWL_EXSTYLE).ToInt64();
            var currentlyShown = (style & WS_EX_APPWINDOW) != 0 && (style & WS_EX_TOOLWINDOW) == 0;
            if (currentlyShown == showInTaskbar) return;

            if (showInTaskbar)
            {
                style = (style & ~WS_EX_TOOLWINDOW) | WS_EX_APPWINDOW;
            }
            else
            {
                style = (style & ~WS_EX_APPWINDOW) | WS_EX_TOOLWINDOW;
            }
            var wasVisible = Visible;
            if (wasVisible) Hide();
            SetWindowLongPtr64(Handle, GWL_EXSTYLE, new IntPtr(style));
            if (wasVisible) Show();
            if (_displayMode == "widget" && _windowLayer == "bottom" && !_isFullscreen) SendToDesktopBottom();
        }
        catch
        {
            // 忽略样式切换异常，重启后自动生效
        }
    }

    private void SetDisplayMode(string mode, bool persist)
    {
        var normalized = mode == "sidebar" ? "sidebar" : "widget";
        if (_displayMode == normalized)
        {
            if (normalized == "sidebar" && !_sidebarOpen) OpenSidebar(animate: true);
            return;
        }

        if (_isFullscreen) SetFullscreen(false);

        if (_displayMode == "widget" && Visible && Bounds.Width >= MinimumSize.Width && Bounds.Height >= MinimumSize.Height)
        {
            _widgetBounds = Bounds;
        }

        _displayMode = normalized;
        _settingsJson["displayMode"] = normalized;

        if (normalized == "sidebar")
        {
            ApplyTaskbarExStyle(false);
            EnsureSidebarHandleCreated();
            OpenSidebar(animate: true);
        }
        else
        {
            StopSidebarSpring();
            _sidebarOpen = true;
            if (_sidebarHandle != null && !_sidebarHandle.IsDisposed) _sidebarHandle.SetDesiredVisibility(false);

            Bounds = ClampToVisibleScreens(_widgetBounds);
            Opacity = _widgetOpacity;
            TopMost = _windowLayer == "topmost";
            ApplyTaskbarExStyle(_showInTaskbar);
            if (!Visible) Show();
            if (_windowLayer == "bottom") SendToDesktopBottom();
            ApplyDwmCorners();
        }

        if (persist) PersistWindowGeometry();
        SyncTrayMenuChecks();
        NotifyFrontendWindowState();
    }

    private Screen GetSidebarScreen()
    {
        return Screen.FromRectangle(_widgetBounds) ?? Screen.PrimaryScreen ?? Screen.AllScreens[0];
    }

    private int GetSidebarBottomReserve()
    {
        // 按钮已直接停靠在 Windows 系统任务栏内部，不再占用桌面工作区底部的额外高度
        return SidebarMargin;
    }

    private Rectangle ComputeSidebarOpenBounds()
    {
        var wa = GetSidebarScreen().WorkingArea;
        var maxW = Math.Max(MinimumSize.Width, wa.Width - SidebarMargin * 2);
        var bottomReserve = GetSidebarBottomReserve();
        var maxH = Math.Max(MinimumSize.Height, wa.Height - SidebarMargin - bottomReserve);
        var w = Math.Clamp(_sidebarWidth, MinimumSize.Width, maxW);
        var h = _sidebarHeight > 0 ? Math.Clamp(_sidebarHeight, MinimumSize.Height, maxH) : maxH;
        var x = _sidebarEdge == "right" ? wa.Right - w - SidebarMargin : wa.Left + SidebarMargin;
        var y = _sidebarHeight > 0
            ? Math.Max(wa.Top + SidebarMargin, wa.Bottom - bottomReserve - h)
            : wa.Top + SidebarMargin;
        return new Rectangle(x, y, w, h);
    }

    private int ComputeSidebarClosedX(Rectangle openBounds)
    {
        var wa = GetSidebarScreen().WorkingArea;
        return _sidebarEdge == "right" ? wa.Right + 2 : wa.Left - openBounds.Width - 2;
    }

    private void SetSidebarEdge(string edge, bool persist)
    {
        var normalized = edge == "right" ? "right" : "left";
        if (_sidebarEdge == normalized) return;
        _sidebarEdge = normalized;
        _settingsJson["sidebarEdge"] = normalized;
        if (persist) WriteSettingsToDisk();

        UpdateSidebarHandleVisibility();
        if (_displayMode == "sidebar" && _sidebarOpen && !_isFullscreen)
        {
            // 切换弹出方向后从新方向丝滑弹簧弹出，直观呈现新方向效果
            StopSidebarSpring();
            OpenSidebar(animate: true);
        }
        else
        {
            NotifyFrontendWindowState();
        }
    }

    private void EnsureSidebarHandleCreated()
    {
        if (_sidebarHandle != null && !_sidebarHandle.IsDisposed) return;
        var iconPath = Path.Combine(_appRoot, "web", "assets", "app-icon.png");
        _sidebarHandle = new SidebarHandleForm(iconPath, Handle);
        _sidebarHandle.UpdateBadgeInfo(_badgeAirportCode, _badgeAirportLabel, _badgeViewMode);
        _sidebarHandle.UpdateOpenState(_sidebarOpen);
        _sidebarHandle.Clicked += () => BeginInvoke(() =>
        {
            // 若刚刚因失焦自动收起，防止 MouseUp 立刻把它重新弹开；主动点击按钮中途反向不受影响
            if (!_sidebarOpen && Environment.TickCount64 - _lastDeactivateCloseTick < 320) return;
            ToggleSidebar();
        });
        _sidebarHandle.HorizontalPositionChanged += (offsetDip) => BeginInvoke(() =>
        {
            _sidebarButtonX = offsetDip;
            _settingsJson["sidebarButtonX"] = offsetDip;
            WriteSettingsToDisk();
            NotifyFrontendWindowState();
        });
        _sidebarHandle.PositionLockChanged += (locked) => BeginInvoke(() =>
        {
            _sidebarButtonLocked = locked;
            _settingsJson["sidebarButtonLocked"] = locked;
            WriteSettingsToDisk();
            NotifyFrontendWindowState();
        });
        _sidebarHandle.ResetPositionRequested += () => BeginInvoke(() =>
        {
            _sidebarButtonX = -1;
            _settingsJson["sidebarButtonX"] = -1;
            WriteSettingsToDisk();
            UpdateSidebarHandleVisibility();
            NotifyFrontendWindowState();
        });
        _sidebarHandle.EdgeSelected += (edge) => BeginInvoke(() => SetSidebarEdge(edge, persist: true));
        _sidebarHandle.SwitchToWidgetRequested += () => BeginInvoke(() => SetDisplayMode("widget", persist: true));
        _sidebarHandle.OpenSettingsRequested += () => BeginInvoke(OpenSettingsFromTray);
        _sidebarHandle.ExitRequested += () => BeginInvoke(ExitApplication);
    }

    private void UpdateSidebarHandleVisibility()
    {
        if (_displayMode != "sidebar" || _isFullscreen || !_sidebarShowEdgeHandle)
        {
            if (_sidebarHandle != null && !_sidebarHandle.IsDisposed)
            {
                _sidebarHandle.SetDesiredVisibility(false);
            }
            return;
        }

        EnsureSidebarHandleCreated();
        if (_sidebarHandle == null) return;
        _sidebarHandle.UpdatePlacement(_sidebarEdge, GetSidebarScreen(), _sidebarButtonX, _sidebarButtonLocked, DeviceDpi);
        _sidebarHandle.UpdateOpenState(_sidebarOpen);
        _sidebarHandle.SetDesiredVisibility(true);
    }

    private void StopSidebarSpring()
    {
        lock (_springLock)
        {
            _springGeneration++;
            _sidebarAnimating = false;
            _springV = 0;
        }
    }

    private void SendSidebarMotion(string phase)
    {
        if (!_webReady || _webView.CoreWebView2 == null) return;
        try
        {
            var payload = JsonSerializer.Serialize(new
            {
                type = "sidebarMotion",
                phase,
                edge = _sidebarEdge
            });
            _webView.CoreWebView2.PostWebMessageAsJson(payload);
        }
        catch
        {
            // 忽略前端未就绪时的消息
        }
    }

    private void ToggleSidebar()
    {
        if (_displayMode != "sidebar") return;
        if (_sidebarAnimating)
        {
            if (_sidebarAnimOpening) CloseSidebar(animate: true);
            else OpenSidebar(animate: true);
            return;
        }
        if (_sidebarOpen && Visible) CloseSidebar(animate: true);
        else OpenSidebar(animate: true);
    }

    private void OpenSidebar(bool animate)
    {
        if (_displayMode != "sidebar") return;
        if (_isFullscreen) SetFullscreen(false);

        var openBounds = ComputeSidebarOpenBounds();
        var closedX = ComputeSidebarClosedX(openBounds);
        var useSlide = animate && IsClientAreaAnimationEnabled();

        TopMost = true;
        _sidebarOpen = true;
        _sidebarOpenedTick = Environment.TickCount64;
        UpdateSidebarHandleVisibility();

        if (!animate)
        {
            StopSidebarSpring();
            Bounds = openBounds;
            Opacity = _widgetOpacity;
            if (!Visible) Show();
            ApplyDwmCorners();
            Activate();
            BringToFront();
            SendSidebarMotion("settled");
            SyncTrayMenuChecks();
            NotifyFrontendWindowState();
            return;
        }

        // Apple WWDC 2018 流体交互弹簧：中途打断时直接继承实时位置与速度，绝无硬折返
        bool startNewLoop;
        int gen;
        lock (_springLock)
        {
            var wasRunning = _sidebarAnimating && Visible;
            _sidebarAnimOpening = true;
            _springY = openBounds.Y;
            _springReducedFade = !useSlide;
            _springResponse = useSlide ? 0.34 : 0.14;
            _springDamping = useSlide ? 0.85 : 1.0;

            if (!wasRunning)
            {
                _springX = useSlide ? closedX : openBounds.X;
                _springV = 0;
                _springOp = useSlide ? _widgetOpacity : 0.0;
                _springGeneration++;
                startNewLoop = true;
            }
            else
            {
                startNewLoop = false;
            }

            _springTargetX = openBounds.X;
            _springTargetOp = _widgetOpacity;
            _sidebarAnimating = true;
            gen = _springGeneration;
        }

        if (startNewLoop)
        {
            // 先在屏外就位再 Show()，避免任何首帧闪现；全程保持 Opacity 恒定，彻底杜绝分层窗口卡顿
            var initX = useSlide ? closedX : openBounds.X;
            Bounds = new Rectangle(initX, openBounds.Y, openBounds.Width, openBounds.Height);
            Opacity = useSlide ? _widgetOpacity : 0.0;
            if (!Visible) Show();
            ApplyDwmCorners();
            Activate();
            BringToFront();
            _ = Task.Run(() => RunSidebarSpringLoopAsync(gen));
        }
        else
        {
            Activate();
            BringToFront();
        }

        SendSidebarMotion("open");
        SyncTrayMenuChecks();
        NotifyFrontendWindowState();
    }

    private void CloseSidebar(bool animate)
    {
        if (_displayMode != "sidebar" || _isFullscreen) return;

        _sidebarOpen = false;
        _sidebarClosedTick = Environment.TickCount64;
        UpdateSidebarHandleVisibility();

        if (!animate || !Visible)
        {
            StopSidebarSpring();
            Hide();
            Opacity = _widgetOpacity;
            UpdateSidebarHandleVisibility();
            SyncTrayMenuChecks();
            NotifyFrontendWindowState();
            return;
        }

        var curBounds = Bounds;
        var closedX = ComputeSidebarClosedX(curBounds);
        var useSlide = IsClientAreaAnimationEnabled();

        bool startNewLoop;
        int gen;
        lock (_springLock)
        {
            var wasRunning = _sidebarAnimating;
            _sidebarAnimOpening = false;
            _springY = curBounds.Y;
            _springReducedFade = !useSlide;
            // 收起使用临界阻尼（无回弹、果断利落），严格沿原路径退回同侧屏幕边缘
            _springResponse = useSlide ? 0.24 : 0.11;
            _springDamping = 1.0;

            if (!wasRunning)
            {
                _springX = curBounds.X;
                _springV = 0;
                _springOp = Opacity;
                _springGeneration++;
                startNewLoop = true;
            }
            else
            {
                startNewLoop = false;
            }

            _springTargetX = useSlide ? closedX : curBounds.X;
            _springTargetOp = 0.0;
            _sidebarAnimating = true;
            gen = _springGeneration;
        }

        SendSidebarMotion("close");
        if (startNewLoop)
        {
            _ = Task.Run(() => RunSidebarSpringLoopAsync(gen));
        }

        SyncTrayMenuChecks();
        NotifyFrontendWindowState();
    }

    /// <summary>
    /// 与显示器刷新率（60/120/144/240Hz）严格 VSync 锁步的 Apple 阻尼谐振弹簧循环（DwmFlush = Windows 版 CADisplayLink）。
    /// 仅在弹簧未收敛期间运行，收敛瞬间退出线程，空闲 CPU 占用严格为 0%。
    /// </summary>
    private async Task RunSidebarSpringLoopAsync(int gen)
    {
        var clock = Stopwatch.StartNew();
        var lastSec = clock.Elapsed.TotalSeconds;

        while (!IsDisposed)
        {
            // 与 DWM 垂直同步对齐；远程桌面等无 DWM 场景自动退回 8ms 节拍
            if (DwmFlush() != 0)
            {
                await Task.Delay(8).ConfigureAwait(false);
            }

            var nowSec = clock.Elapsed.TotalSeconds;
            var dt = Math.Clamp(nowSec - lastSec, 0.001, 0.032);
            lastSec = nowSec;

            int applyX;
            int applyY;
            bool applyFade;
            double applyOp;
            bool opening;
            bool settled;

            lock (_springLock)
            {
                if (!_sidebarAnimating || _springGeneration != gen) return;

                opening = _sidebarAnimOpening;
                applyY = _springY;
                applyFade = _springReducedFade;

                if (_springReducedFade)
                {
                    var rate = dt / Math.Max(0.06, _springResponse);
                    _springOp += (_springTargetOp - _springOp) * Math.Min(1.0, rate * 3.2);
                    settled = Math.Abs(_springTargetOp - _springOp) < 0.015 || nowSec > 0.45;
                    if (settled) _springOp = _springTargetOp;
                    applyX = (int)Math.Round(_springTargetX);
                    applyOp = Math.Clamp(_springOp, 0.0, 1.0);
                }
                else
                {
                    // 4 子步半隐式欧拉积分：在 30Hz~240Hz 任何刷新率下均绝对稳定、零振荡发散
                    const int subSteps = 4;
                    var subDt = dt / subSteps;
                    var omega = (2.0 * Math.PI) / Math.Max(0.08, _springResponse);
                    var omegaSq = omega * omega;
                    var twoZetaOmega = 2.0 * _springDamping * omega;

                    for (var s = 0; s < subSteps; s++)
                    {
                        var accel = -omegaSq * (_springX - _springTargetX) - twoZetaOmega * _springV;
                        _springV += accel * subDt;
                        _springX += _springV * subDt;
                    }

                    settled = (Math.Abs(_springX - _springTargetX) < 0.6 && Math.Abs(_springV) < 12.0) || nowSec > 1.25;
                    if (settled)
                    {
                        _springX = _springTargetX;
                        _springV = 0;
                    }
                    applyX = (int)Math.Round(_springX);
                    applyOp = _widgetOpacity;
                }

                if (settled)
                {
                    _sidebarAnimating = false;
                }
            }

            if (settled)
            {
                if (!IsDisposed)
                {
                    try
                    {
                        BeginInvoke(() =>
                        {
                            if (IsDisposed) return;
                            if (opening)
                            {
                                SetWindowPos(Handle, IntPtr.Zero, applyX, applyY, 0, 0, SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);
                                if (applyFade) Opacity = _widgetOpacity;
                            }
                            else
                            {
                                Hide();
                                if (applyFade) Opacity = _widgetOpacity;
                                UpdateSidebarHandleVisibility();
                            }
                        });
                    }
                    catch
                    {
                        // 忽略窗口关闭瞬间的派发
                    }
                }
                return;
            }

            if (Interlocked.Exchange(ref _posDispatchPending, 1) == 0 && !IsDisposed)
            {
                try
                {
                    BeginInvoke(() =>
                    {
                        Interlocked.Exchange(ref _posDispatchPending, 0);
                        if (IsDisposed || !_sidebarAnimating) return;
                        if (applyFade)
                        {
                            Opacity = applyOp;
                        }
                        else
                        {
                            SetWindowPos(Handle, IntPtr.Zero, applyX, applyY, 0, 0, SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);
                        }
                    });
                }
                catch
                {
                    Interlocked.Exchange(ref _posDispatchPending, 0);
                    return;
                }
            }
        }
    }

    private void OnFormDeactivate(object? sender, EventArgs e)
    {
        if (_displayMode != "sidebar" || _isFullscreen || !_sidebarOpen || !_sidebarAutoHide) return;
        if (_settingsOpen || _updateModalOpen || _isResizingSidebar || _isExiting) return;
        if (Environment.TickCount64 - _sidebarOpenedTick < 320) return;
        // 如果点击落在任务栏弹出按钮本身，交给按钮自身的 ToggleSidebar 统一处理，避免失焦收起后松手又反弹展开
        if (_sidebarHandle != null && !_sidebarHandle.IsDisposed && _sidebarHandle.Visible &&
            _sidebarHandle.Bounds.Contains(Cursor.Position))
        {
            return;
        }

        BeginInvoke(() =>
        {
            if (_displayMode == "sidebar" && _sidebarOpen && _sidebarAutoHide &&
                !_settingsOpen && !_updateModalOpen && !_isResizingSidebar && !_isFullscreen &&
                Form.ActiveForm != this)
            {
                if (_sidebarHandle != null && !_sidebarHandle.IsDisposed && _sidebarHandle.Visible &&
                    _sidebarHandle.Bounds.Contains(Cursor.Position))
                {
                    return;
                }
                _lastDeactivateCloseTick = Environment.TickCount64;
                CloseSidebar(animate: true);
            }
        });
    }

    private void OnTrayPrimaryAction()
    {
        if (_displayMode == "sidebar")
        {
            ToggleSidebar();
        }
        else
        {
            ShowWidgetFromTray();
        }
    }

    private void SetLockPosition(bool locked, bool persist)
    {
        _lockPosition = locked;
        _settingsJson["lockPosition"] = locked;
        if (persist) WriteSettingsToDisk();
        SyncTrayMenuChecks();
        NotifyFrontendWindowState();
    }

    private void SetWindowLayer(string layer, bool persist)
    {
        var normalized = layer is "bottom" or "topmost" ? layer : "normal";
        _windowLayer = normalized;
        _settingsJson["windowLayer"] = normalized;

        if (!_isFullscreen && _displayMode == "widget")
        {
            TopMost = normalized == "topmost";
            if (normalized == "bottom")
            {
                SendToDesktopBottom();
            }
        }

        if (persist) WriteSettingsToDisk();
        SyncTrayMenuChecks();
        NotifyFrontendWindowState();
    }

    private void SendToDesktopBottom()
    {
        try
        {
            SetWindowPos(Handle, HWND_BOTTOM, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
        }
        catch
        {
            // 忽略底层置底异常
        }
    }

    private void ResetWidgetBounds()
    {
        if (_isFullscreen) SetFullscreen(false);
        if (_displayMode == "sidebar")
        {
            _sidebarWidth = 760;
            _sidebarHeight = 0;
            _sidebarButtonX = -1;
            _sidebarButtonLocked = false;
            Bounds = ComputeSidebarOpenBounds();
            PersistWindowGeometry();
            UpdateSidebarHandleVisibility();
            NotifyFrontendWindowState();
            return;
        }
        var wa = Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, 1920, 1080);
        var w = Math.Min(960, Math.Max(MinimumSize.Width, wa.Width - 64));
        var h = Math.Min(520, Math.Max(MinimumSize.Height, wa.Height - 64));
        var x = wa.Right - w - 28;
        var y = wa.Top + 28;
        _widgetBounds = new Rectangle(x, y, w, h);
        Bounds = _widgetBounds;
        PersistWindowGeometry();
        NotifyFrontendWindowState();
    }

    private void ShowWidgetFromTray()
    {
        if (_displayMode == "sidebar")
        {
            OpenSidebar(animate: true);
            return;
        }
        if (!Visible) Show();
        if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
        _tempFrontUntilTick = Environment.TickCount64 + 1200;
        Activate();
        BringToFront();
    }

    private void OpenSettingsFromTray()
    {
        if (_displayMode == "sidebar")
        {
            _settingsOpen = true;
            OpenSidebar(animate: true);
        }
        else
        {
            ShowWidgetFromTray();
        }
        SendHostCommand("openSettings");
    }

    private void OpenDataFolder()
    {
        try
        {
            Directory.CreateDirectory(_dataDir);
            Process.Start(new ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = $"\"{_dataDir}\"",
                UseShellExecute = true
            });
        }
        catch
        {
            // 忽略资源管理器启动异常
        }
    }

    private void RevealWindowForUpdate()
    {
        if (_displayMode == "sidebar")
        {
            _updateModalOpen = true;
            OpenSidebar(animate: true);
        }
        else
        {
            ShowWidgetFromTray();
        }
    }

    private void TriggerUpdateCheckFromTray()
    {
        RevealWindowForUpdate();
        SendHostCommand("checkUpdates");
    }

    private async Task RunUpdateCheckAsync(bool manual)
    {
        if (Interlocked.Exchange(ref _updateCheckRunning, 1) == 1) return;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(18));
            _options.QueryOverrides.TryGetValue("update-endpoint", out var customEndpoint);
            var info = await UpdateService.CheckForUpdateAsync(_updateRepo, customEndpoint, cts.Token).ConfigureAwait(false);
            _latestUpdateInfo = info;

            if (IsDisposed || _isExiting) return;
            BeginInvoke(() =>
            {
                if (IsDisposed || _isExiting) return;
                if (info.HasUpdate)
                {
                    _trayCheckUpdateItem.Text = $"发现新版本 v{info.LatestVersion}（点击更新）";
                }
                else
                {
                    _trayCheckUpdateItem.Text = $"检查软件更新 (v{info.CurrentVersion})";
                }

                var isSkipped = !manual &&
                                info.HasUpdate &&
                                string.Equals(info.LatestVersion, _skippedUpdateVersion, StringComparison.OrdinalIgnoreCase);

                var shouldPopup = info.HasUpdate && (manual || !isSkipped);
                if (shouldPopup && (!Visible || (_displayMode == "sidebar" && !_sidebarOpen)))
                {
                    try
                    {
                        _trayIcon.ShowBalloonTip(
                            6000,
                            $"机场航班大屏发现新版本 v{info.LatestVersion}",
                            "点击此通知或右键托盘「发现新版本」查看更新内容并一键升级。",
                            ToolTipIcon.Info);
                    }
                    catch { }
                }

                SendUpdateCheckResult(info, manual, shouldPopup);
            });
        }
        catch (OperationCanceledException)
        {
            // 程序退出或主动取消，静默忽略
        }
        finally
        {
            Interlocked.Exchange(ref _updateCheckRunning, 0);
        }
    }

    private void SendUpdateCheckResult(UpdateInfo info, bool manual, bool shouldPopup = true)
    {
        if (!_webReady || _webView.CoreWebView2 == null) return;
        try
        {
            var payload = JsonSerializer.Serialize(new
            {
                type = "updateCheckResult",
                manual,
                ok = string.IsNullOrEmpty(info.ErrorMessage),
                currentVersion = info.CurrentVersion,
                latestVersion = info.LatestVersion,
                hasUpdate = info.HasUpdate,
                shouldPopup,
                releaseName = info.ReleaseName,
                releaseNotes = info.ReleaseNotes,
                publishedAt = info.PublishedAt,
                releaseUrl = info.ReleaseUrl,
                downloadUrl = info.DownloadUrl,
                assetName = info.AssetName,
                assetSize = info.AssetSize,
                hasSha256 = !string.IsNullOrWhiteSpace(info.ExpectedSha256),
                noReleaseYet = info.NoReleaseYet,
                error = info.ErrorMessage
            });
            _webView.CoreWebView2.PostWebMessageAsJson(payload);
        }
        catch { }
    }

    private void SendUpdateDownloadProgress(UpdateDownloadProgress progress, bool done = false, bool cancelled = false, string error = "")
    {
        if (!_webReady || _webView.CoreWebView2 == null) return;
        try
        {
            var payload = JsonSerializer.Serialize(new
            {
                type = "updateDownloadProgress",
                stage = progress.Stage,
                percent = progress.Percent,
                downloadedBytes = progress.DownloadedBytes,
                totalBytes = progress.TotalBytes,
                speedBytesPerSec = Math.Round(progress.SpeedBytesPerSec),
                message = progress.Message,
                done,
                cancelled,
                error
            });
            _webView.CoreWebView2.PostWebMessageAsJson(payload);
        }
        catch { }
    }

    private async Task StartUpdateDownloadAsync()
    {
        var info = _latestUpdateInfo;
        if (info == null || !info.HasUpdate)
        {
            if (!IsDisposed)
            {
                BeginInvoke(() => SendUpdateDownloadProgress(
                    new UpdateDownloadProgress("error", 0, 0, 0, 0, "未找到待下载的更新版本，请先重新检查更新。"),
                    error: "未找到待下载的更新版本，请先重新检查更新。"));
            }
            return;
        }

        CancellationTokenSource? oldCts = Interlocked.Exchange(ref _updateDownloadCts, new CancellationTokenSource());
        if (oldCts != null)
        {
            try { oldCts.Cancel(); } catch { }
            oldCts.Dispose();
        }
        var cts = _updateDownloadCts!;

        try
        {
            var installerPath = await UpdateService.DownloadInstallerAsync(
                info,
                _dataDir,
                prog =>
                {
                    if (!IsDisposed) BeginInvoke(() => SendUpdateDownloadProgress(prog));
                },
                cts.Token).ConfigureAwait(false);

            if (IsDisposed || _isExiting) return;

            BeginInvoke(() =>
            {
                try
                {
                    SendUpdateDownloadProgress(
                        new UpdateDownloadProgress("launching", 100, info.AssetSize, info.AssetSize, 0, "正在拉起安装程序完成升级，软件即将自动重启…"),
                        done: true);
                    PersistWindowGeometry();
                    UpdateService.LaunchInstallerForUpdate(installerPath, _appRoot);
                    // 短暂等待 220ms 让前端渲染出“正在拉起安装程序”后立即干净退出释放文件句柄
                    var exitTimer = new System.Windows.Forms.Timer { Interval = 220 };
                    exitTimer.Tick += (_, _) =>
                    {
                        exitTimer.Stop();
                        exitTimer.Dispose();
                        ExitApplication();
                    };
                    exitTimer.Start();
                }
                catch (Exception ex)
                {
                    SendUpdateDownloadProgress(
                        new UpdateDownloadProgress("error", 0, 0, 0, 0, $"启动安装程序失败：{ex.Message}"),
                        error: $"启动安装程序失败：{ex.Message}");
                }
            });
        }
        catch (OperationCanceledException)
        {
            if (!IsDisposed && !_isExiting)
            {
                BeginInvoke(() => SendUpdateDownloadProgress(
                    new UpdateDownloadProgress("cancelled", 0, 0, 0, 0, "已取消本次下载"),
                    cancelled: true));
            }
        }
        catch (Exception ex)
        {
            if (!IsDisposed && !_isExiting)
            {
                var msg = ex.InnerException?.Message ?? ex.Message;
                BeginInvoke(() => SendUpdateDownloadProgress(
                    new UpdateDownloadProgress("error", 0, 0, 0, 0, msg),
                    error: msg));
            }
        }
    }

    private static void OpenExternalUrlSafe(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return;
        if (uri.Scheme != Uri.UriSchemeHttps) return;
        if (!uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase) &&
            !uri.Host.EndsWith(".github.com", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = uri.AbsoluteUri,
                UseShellExecute = true
            });
        }
        catch { }
    }

    private void ToggleAutoStart()
    {
        var next = !IsAutoStartEnabled();
        SetAutoStartRegistry(next);
        _settingsJson["autoStart"] = next;
        WriteSettingsToDisk();
        SyncTrayMenuChecks();
        NotifyFrontendWindowState();
    }

    private static bool IsAutoStartEnabled()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(AutoStartRegPath, false);
            var val = key?.GetValue(AutoStartValueName) as string;
            return !string.IsNullOrWhiteSpace(val);
        }
        catch
        {
            return false;
        }
    }

    private static void SetAutoStartRegistry(bool enabled)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(AutoStartRegPath, true);
            if (key == null) return;
            if (enabled)
            {
                var exePath = Environment.ProcessPath ?? Application.ExecutablePath;
                key.SetValue(AutoStartValueName, $"\"{exePath}\"");
            }
            else
            {
                key.DeleteValue(AutoStartValueName, false);
            }
        }
        catch
        {
            // 权限受限时静默忽略
        }
    }

    private void ExitApplication()
    {
        _isExiting = true;
        PersistWindowGeometry();
        Close();
    }

    private void SyncTrayMenuChecks()
    {
        _trayPrimaryItem.Text = _displayMode == "sidebar"
            ? (_sidebarOpen ? "收起航班侧边栏 (Alt+W)" : "展开航班侧边栏 (Alt+W)")
            : "显示 / 聚焦小组件";
        _trayModeWidgetItem.Checked = _displayMode == "widget";
        _trayModeSidebarItem.Checked = _displayMode == "sidebar";
        _trayLockItem.Checked = _lockPosition;
        _trayLockItem.Enabled = _displayMode == "widget";
        _trayLayerBottomItem.Checked = _windowLayer == "bottom";
        _trayLayerNormalItem.Checked = _windowLayer == "normal";
        _trayLayerTopItem.Checked = _windowLayer == "topmost";
        _trayFullscreenItem.Checked = _isFullscreen;
        _trayAutoStartItem.Checked = IsAutoStartEnabled();
    }

    private void NotifyAirlineLogoCached(string code)
    {
        if (!_webReady || _webView.CoreWebView2 == null) return;
        try
        {
            var payload = JsonSerializer.Serialize(new { type = "airlineLogoCached", code });
            _webView.CoreWebView2.PostWebMessageAsJson(payload);
        }
        catch
        {
            // 忽略尚未就绪时的消息
        }
    }

    private HttpClient CreateFreshCfClient()
    {
        var parsedIps = DirectHttpEngine.ParsePreferredIps(_preferredCfIps);
        return DirectHttpEngine.CreateClient(_directConnect, parsedIps);
    }

    private void RebuildCfHttpClient()
    {
        DirectHttpEngine.ClearAutoPreferredIps();
        _cfApiHttpClient = CreateFreshCfClient();
    }

    private void SendNativeFetchResponse(string msgType, string reqId, bool ok, int status, string body, string error, bool timedOut = false)
    {
        if (!_webReady || _webView.CoreWebView2 == null) return;
        try
        {
            var payload = JsonSerializer.Serialize(new
            {
                type = msgType,
                reqId,
                ok,
                status,
                body,
                error,
                timedOut
            });
            _webView.CoreWebView2.PostWebMessageAsJson(payload);
        }
        catch
        {
            // 忽略尚未就绪或窗口已关闭时的消息
        }
    }

    private async Task ExecuteNativeGetAsync(string msgType, string reqId, string url, int timeoutMs, string label)
    {
        var clampedTimeout = Math.Clamp(timeoutMs, 5000, 45000);
        using var userCts = new CancellationTokenSource();
        using var totalCts = new CancellationTokenSource(clampedTimeout);
        using var linkedTotalCts = CancellationTokenSource.CreateLinkedTokenSource(userCts.Token, totalCts.Token);
        _nativeFetchCts[reqId] = userCts;

        var host = Uri.TryCreate(url, UriKind.Absolute, out var parsedUri) ? parsedUri.Host : string.Empty;
        var canAutoHeal = _directConnect && DirectHttpEngine.IsCloudflareManagedHost(host);
        var startedTick = Environment.TickCount64;

        async Task<(int StatusCode, bool IsSuccess, string Body)> SendOnceAsync(CancellationToken ct)
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, url)
            {
                Version = HttpVersion.Version20,
                VersionPolicy = HttpVersionPolicy.RequestVersionOrLower
            };
            using var resp = await _cfApiHttpClient.SendAsync(req, HttpCompletionOption.ResponseContentRead, ct).ConfigureAwait(false);
            var statusCode = (int)resp.StatusCode;
            var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            return (statusCode, resp.IsSuccessStatusCode, body);
        }

        try
        {
            (int StatusCode, bool IsSuccess, string Body) result;

            if (canAutoHeal)
            {
                // 首次尝试采用较短预算（8.5 秒）：默认 DNS IP 若在国内晚高峰黑洞/TLS 挂起，快速触发零额度自愈竞速并同请求重试
                var firstBudgetMs = Math.Min(8500, Math.Max(4500, clampedTimeout - 8000));
                using var firstAttemptCts = CancellationTokenSource.CreateLinkedTokenSource(linkedTotalCts.Token);
                firstAttemptCts.CancelAfter(firstBudgetMs);

                try
                {
                    result = await SendOnceAsync(firstAttemptCts.Token).ConfigureAwait(false);
                }
                catch (Exception ex) when (!userCts.IsCancellationRequested && !totalCts.IsCancellationRequested &&
                                           (ex is HttpRequestException || ex is OperationCanceledException))
                {
                    // 仅在网络层失败/超时（未拿到任何 HTTP 响应，0 额度损耗）时自动探测最快 Cloudflare 边缘节点并重试一次
                    DirectHttpEngine.ClearAutoPreferredIps(host);
                    var remainingMs = clampedTimeout - (int)(Environment.TickCount64 - startedTick);
                    if (remainingMs < 4000) throw;

                    var healed = await DirectHttpEngine.AutoHealHostAsync(host, linkedTotalCts.Token).ConfigureAwait(false);
                    if (healed.Count == 0) throw;

                    // 丢弃旧连接池，强制重试立即走新探测到的优选边缘 IP
                    _cfApiHttpClient = CreateFreshCfClient();
                    result = await SendOnceAsync(linkedTotalCts.Token).ConfigureAwait(false);
                }
            }
            else
            {
                result = await SendOnceAsync(linkedTotalCts.Token).ConfigureAwait(false);
            }

            if (!IsDisposed)
            {
                if (result.IsSuccess)
                {
                    BeginInvoke(() => SendNativeFetchResponse(msgType, reqId, true, result.StatusCode, result.Body, ""));
                }
                else
                {
                    BeginInvoke(() => SendNativeFetchResponse(msgType, reqId, false, result.StatusCode, result.Body, $"{label}返回状态码 {result.StatusCode}"));
                }
            }
        }
        catch (OperationCanceledException)
        {
            if (userCts.IsCancellationRequested) return; // 前端主动取消（切换/收起），静默忽略
            if (!IsDisposed)
            {
                var sec = Math.Max(1, (int)Math.Round(clampedTimeout / 1000.0));
                BeginInvoke(() => SendNativeFetchResponse(msgType, reqId, false, 0, "", $"接口响应超时（超过 {sec} 秒）", timedOut: true));
            }
        }
        catch (Exception ex)
        {
            if (!IsDisposed)
            {
                var msg = ex.InnerException != null ? $"{ex.Message} ({ex.InnerException.Message})" : ex.Message;
                BeginInvoke(() => SendNativeFetchResponse(msgType, reqId, false, 0, "", msg));
            }
        }
        finally
        {
            _nativeFetchCts.TryRemove(reqId, out _);
        }
    }

    private Task FetchHkgFlightsAsync(string reqId, string dateStr, bool isArrival, int timeoutMs)
    {
        if (!Regex.IsMatch(dateStr, @"^\d{4}-\d{2}-\d{2}$"))
        {
            if (!IsDisposed) BeginInvoke(() => SendNativeFetchResponse("hkgFlightsResponse", reqId, false, 400, "", "日期格式无效"));
            return Task.CompletedTask;
        }

        var url = $"https://www.hongkongairport.com/flightinfo-rest/rest/flights/past?date={dateStr}&lang=zh_CN&cargo=false&arrival={(isArrival ? "true" : "false")}";
        return ExecuteNativeGetAsync("hkgFlightsResponse", reqId, url, timeoutMs, "香港机场接口");
    }

    private Task FetchAirLabsFlightsAsync(string reqId, string paramName, string airport, string statusFilter, string apiKey, int timeoutMs)
    {
        var cleanAirport = airport.Trim().ToUpperInvariant();
        var cleanStatus = statusFilter.Trim().ToLowerInvariant();
        var cleanKey = apiKey.Trim();

        if ((paramName != "dep_iata" && paramName != "arr_iata") ||
            !Regex.IsMatch(cleanAirport, @"^[A-Z0-9]{3}$") ||
            (cleanStatus.Length > 0 && cleanStatus is not ("scheduled" or "active" or "landed" or "cancelled")) ||
            cleanKey.Length == 0 || cleanKey.Length > 128)
        {
            if (!IsDisposed) BeginInvoke(() => SendNativeFetchResponse("airLabsResponse", reqId, false, 400, "", "AirLabs 请求参数无效"));
            return Task.CompletedTask;
        }

        var statusPart = cleanStatus.Length > 0 ? $"&status={Uri.EscapeDataString(cleanStatus)}" : "";
        var url = $"https://airlabs.co/api/v9/schedules?api_key={Uri.EscapeDataString(cleanKey)}&{paramName}={Uri.EscapeDataString(cleanAirport)}{statusPart}";
        return ExecuteNativeGetAsync("airLabsResponse", reqId, url, timeoutMs, "AirLabs 接口");
    }

    private async Task ProbeCloudflareIpsForUiAsync()
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var items = await DirectHttpEngine.ProbeCloudflareIpsAsync(cts.Token).ConfigureAwait(false);
            var top = items.Take(3).Select(x => new { ip = x.Ip, ms = x.LatencyMs }).ToArray();
            var recommended = string.Join(", ", items.Take(2).Select(x => x.Ip));
            if (!IsDisposed && _webReady && _webView.CoreWebView2 != null)
            {
                BeginInvoke(() =>
                {
                    try
                    {
                        var payload = JsonSerializer.Serialize(new
                        {
                            type = "cloudflareProbeResult",
                            ok = top.Length > 0,
                            recommended,
                            items = top
                        });
                        _webView.CoreWebView2.PostWebMessageAsJson(payload);
                    }
                    catch { }
                });
            }
        }
        catch
        {
            if (!IsDisposed && _webReady && _webView.CoreWebView2 != null)
            {
                BeginInvoke(() =>
                {
                    try
                    {
                        var payload = JsonSerializer.Serialize(new
                        {
                            type = "cloudflareProbeResult",
                            ok = false,
                            recommended = "",
                            items = Array.Empty<object>()
                        });
                        _webView.CoreWebView2.PostWebMessageAsJson(payload);
                    }
                    catch { }
                });
            }
        }
    }

    private void QueueAirlineLogoCache(string rawCode)
    {
        var code = rawCode.Trim().ToUpperInvariant();
        if (!Regex.IsMatch(code, @"^[A-Z0-9]{2}$")) return;

        var targetPath = Path.Combine(_dataDir, "airlines", $"{code}.png");
        if (File.Exists(targetPath))
        {
            BeginInvoke(() => NotifyAirlineLogoCached(code));
            return;
        }

        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        if (_missingLogoCache.TryGetValue(code, out var missedTs) && nowMs - missedTs < MissingLogoTtlMs)
        {
            return;
        }

        if (!_logoDownloadsInFlight.TryAdd(code, 0)) return;
        _ = Task.Run(() => DownloadAndCacheAirlineLogoAsync(code, targetPath));
    }

    private async Task DownloadAndCacheAirlineLogoAsync(string code, string targetPath)
    {
        await _logoDownloadGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (File.Exists(targetPath))
            {
                if (!IsDisposed) BeginInvoke(() => NotifyAirlineLogoCached(code));
                return;
            }

            string[] urls =
            [
                $"https://pics.avs.io/al_square/64/64/{code}.png",
                $"https://images.kiwi.com/airlines/64/{code}.png"
            ];

            var anyHttpResponded = false;
            foreach (var url in urls)
            {
                try
                {
                    using var resp = await LogoHttpClient.GetAsync(url).ConfigureAwait(false);
                    anyHttpResponded = true;
                    if (!resp.IsSuccessStatusCode) continue;

                    var bytes = await resp.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
                    if (bytes.Length < 180 || bytes.Length > 512_000) continue;

                    if (TryNormalizeAndSaveLogo(bytes, targetPath))
                    {
                        _missingLogoCache.TryRemove(code, out _);
                        SaveMissingLogoCache();
                        if (!IsDisposed) BeginInvoke(() => NotifyAirlineLogoCached(code));
                        return;
                    }
                }
                catch
                {
                    // 单源失败静默切下一源
                }
            }

            // 仅在网络可达且所有图源均无有效图时写入 7 天负缓存，断网不误拉黑
            if (anyHttpResponded)
            {
                _missingLogoCache[code] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                SaveMissingLogoCache();
            }
        }
        finally
        {
            _logoDownloadGate.Release();
            _logoDownloadsInFlight.TryRemove(code, out _);
        }
    }

    private static bool TryNormalizeAndSaveLogo(byte[] rawBytes, string targetPath)
    {
        try
        {
            using var ms = new MemoryStream(rawBytes);
            using var src = Image.FromStream(ms, useEmbeddedColorManagement: false, validateImageData: true);
            if (src.Width < 16 || src.Height < 16 || src.Width > 1024 || src.Height > 1024)
            {
                return false;
            }

            using var bmp = new Bitmap(48, 48, PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(bmp))
            {
                g.Clear(Color.White);
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.SmoothingMode = SmoothingMode.HighQuality;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;

                const int pad = 3;
                const int avail = 48 - 2 * pad;
                var scale = Math.Min((double)avail / src.Width, (double)avail / src.Height);
                var w = Math.Max(1, (int)Math.Round(src.Width * scale));
                var h = Math.Max(1, (int)Math.Round(src.Height * scale));
                var x = (48 - w) / 2;
                var y = (48 - h) / 2;
                g.DrawImage(src, x, y, w, h);
            }

            // 过滤纯白/全透明无效占位图：至少包含 36 个有效非白像素
            var nonWhite = 0;
            for (var py = 3; py < 45; py++)
            {
                for (var px = 3; px < 45; px++)
                {
                    var c = bmp.GetPixel(px, py);
                    if (c.R < 242 || c.G < 242 || c.B < 242) nonWhite++;
                }
            }
            if (nonWhite < 36) return false;

            var dir = Path.GetDirectoryName(targetPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var tempPath = targetPath + ".tmp";
            bmp.Save(tempPath, ImageFormat.Png);
            File.Move(tempPath, targetPath, true);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private void LoadMissingLogoCache()
    {
        try
        {
            if (!File.Exists(_missingLogosPath)) return;
            var raw = File.ReadAllText(_missingLogosPath, Utf8NoBom);
            var dict = JsonSerializer.Deserialize<Dictionary<string, long>>(raw);
            if (dict == null) return;
            var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            foreach (var kv in dict)
            {
                if (nowMs - kv.Value < MissingLogoTtlMs)
                {
                    _missingLogoCache[kv.Key.ToUpperInvariant()] = kv.Value;
                }
            }
        }
        catch
        {
            // 忽略异常负缓存文件
        }
    }

    private void SaveMissingLogoCache()
    {
        lock (_missingLogoFileLock)
        {
            try
            {
                var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                var alive = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
                foreach (var kv in _missingLogoCache)
                {
                    if (nowMs - kv.Value < MissingLogoTtlMs) alive[kv.Key] = kv.Value;
                }
                var cacheDir = Path.GetDirectoryName(_missingLogosPath);
                if (!string.IsNullOrEmpty(cacheDir)) Directory.CreateDirectory(cacheDir);
                var temp = _missingLogosPath + ".tmp";
                File.WriteAllText(temp, JsonSerializer.Serialize(alive), Utf8NoBom);
                File.Move(temp, _missingLogosPath, true);
            }
            catch
            {
                // 静默忽略
            }
        }
    }

    private void SendHostCommand(string command)
    {
        if (!_webReady || _webView.CoreWebView2 == null) return;
        try
        {
            var payload = JsonSerializer.Serialize(new { type = "hostCommand", command });
            _webView.CoreWebView2.PostWebMessageAsJson(payload);
        }
        catch
        {
            // 忽略尚未就绪时的消息
        }
    }

    private void NotifyFrontendWindowState()
    {
        if (!_webReady || _webView.CoreWebView2 == null) return;
        try
        {
            var payload = $"{{\"type\":\"windowState\",\"state\":{BuildWindowStateJson()}}}";
            _webView.CoreWebView2.PostWebMessageAsJson(payload);
        }
        catch
        {
            // 忽略尚未就绪时的消息
        }
    }

    private string BuildWindowStateJson()
    {
        var rect = _isFullscreen || _displayMode == "sidebar" ? _widgetBounds : Bounds;
        var wa = GetSidebarScreen().WorkingArea;
        return JsonSerializer.Serialize(new
        {
            x = rect.X,
            y = rect.Y,
            width = rect.Width,
            height = rect.Height,
            screenWidth = wa.Width,
            screenHeight = wa.Height,
            opacity = Math.Round(_widgetOpacity, 2),
            layer = _windowLayer,
            locked = _lockPosition,
            fullscreen = _isFullscreen,
            showInTaskbar = _showInTaskbar,
            autoStart = IsAutoStartEnabled(),
            displayMode = _displayMode,
            sidebarEdge = _sidebarEdge,
            sidebarWidth = _sidebarWidth,
            sidebarHeight = _sidebarHeight,
            sidebarAutoHide = _sidebarAutoHide,
            sidebarShowEdgeHandle = _sidebarShowEdgeHandle,
            sidebarButtonX = _sidebarButtonX,
            sidebarButtonCurrentX = _sidebarHandle != null && !_sidebarHandle.IsDisposed ? _sidebarHandle.CurrentOffsetDip : Math.Max(0, _sidebarButtonX),
            sidebarButtonMaxX = _sidebarHandle != null && !_sidebarHandle.IsDisposed ? _sidebarHandle.MaxOffsetDip : 1400,
            sidebarButtonLocked = _sidebarButtonLocked,
            sidebarOpen = _sidebarOpen,
            dataDir = _dataDir,
            appVersion = UpdateService.GetCurrentVersion(),
            autoCheckUpdates = _autoCheckUpdates,
            skippedUpdateVersion = _skippedUpdateVersion,
            updateRepo = _updateRepo
        });
    }

    private void OnAnyKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.KeyCode == Keys.F11)
        {
            ToggleFullscreenDebounced();
            e.Handled = true;
        }
        else if (e.KeyCode == Keys.Escape && _isFullscreen && !_settingsOpen && !_updateModalOpen)
        {
            SetFullscreen(false);
            e.Handled = true;
        }
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (keyData == Keys.F11)
        {
            ToggleFullscreenDebounced();
            return true;
        }
        if (keyData == Keys.Escape && _isFullscreen && !_settingsOpen && !_updateModalOpen)
        {
            SetFullscreen(false);
            return true;
        }
        return base.ProcessCmdKey(ref msg, keyData);
    }

    private void ToggleFullscreenDebounced()
    {
        var now = Environment.TickCount64;
        if (now - _lastFullscreenToggleTick < 300) return;
        _lastFullscreenToggleTick = now;
        SetFullscreen(!_isFullscreen);
    }

    private void SetFullscreen(bool fullscreen)
    {
        if (_isFullscreen == fullscreen) return;
        _isFullscreen = fullscreen;

        SuspendLayout();
        if (fullscreen)
        {
            StopSidebarSpring();
            if (_sidebarHandle != null && !_sidebarHandle.IsDisposed) _sidebarHandle.SetDesiredVisibility(false);
            if (_displayMode == "widget" && Bounds.Width >= MinimumSize.Width && Bounds.Height >= MinimumSize.Height)
            {
                _widgetBounds = Bounds;
            }
            TopMost = false;
            FormBorderStyle = FormBorderStyle.None;
            WindowState = FormWindowState.Normal;
            Bounds = Screen.FromControl(this).Bounds;
            Opacity = _widgetOpacity;
            if (!Visible) Show();
        }
        else
        {
            FormBorderStyle = FormBorderStyle.None;
            WindowState = FormWindowState.Normal;
            if (_displayMode == "sidebar")
            {
                _sidebarOpen = true;
                Bounds = ComputeSidebarOpenBounds();
                TopMost = true;
            }
            else
            {
                Bounds = ClampToVisibleScreens(_widgetBounds);
                TopMost = _windowLayer == "topmost";
                if (_windowLayer == "bottom")
                {
                    SendToDesktopBottom();
                }
            }
        }
        ApplyDwmCorners();
        ResumeLayout(true);

        UpdateSidebarHandleVisibility();
        SyncTrayMenuChecks();
        NotifyFrontendWindowState();
    }

    private Rectangle ComputeInitialWidgetBounds()
    {
        var wa = Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, 1920, 1080);
        var defaultW = Math.Min(960, Math.Max(MinimumSize.Width, wa.Width - 64));
        var defaultH = Math.Min(520, Math.Max(MinimumSize.Height, wa.Height - 64));
        var defaultX = wa.Right - defaultW - 28;
        var defaultY = wa.Top + 28;

        var w = TryGetInt(_settingsJson, "windowWidth", out var sw) ? Math.Max(MinimumSize.Width, sw) : defaultW;
        var h = TryGetInt(_settingsJson, "windowHeight", out var sh) ? Math.Max(MinimumSize.Height, sh) : defaultH;
        var x = TryGetInt(_settingsJson, "windowX", out var sx) ? sx : defaultX;
        var y = TryGetInt(_settingsJson, "windowY", out var sy) ? sy : defaultY;

        return ClampToVisibleScreens(new Rectangle(x, y, w, h));
    }

    private Rectangle ClampToVisibleScreens(Rectangle rect)
    {
        var targetScreen = Screen.FromRectangle(rect);
        var wa = targetScreen.WorkingArea;
        var w = Math.Clamp(rect.Width, MinimumSize.Width, Math.Max(MinimumSize.Width, wa.Width));
        var h = Math.Clamp(rect.Height, MinimumSize.Height, Math.Max(MinimumSize.Height, wa.Height));

        // 保证至少有完整标题栏停留在可见工作区内，多屏拔线后绝不丢失窗口
        var minX = wa.Left - w + 160;
        var maxX = wa.Right - 160;
        var minY = wa.Top;
        var maxY = wa.Bottom - 80;

        var x = Math.Clamp(rect.X, Math.Min(minX, wa.Left), Math.Max(maxX, wa.Left));
        var y = Math.Clamp(rect.Y, minY, Math.Max(maxY, minY));
        return new Rectangle(x, y, w, h);
    }

    private void LoadSettingsFromDisk()
    {
        try
        {
            if (File.Exists(_settingsPath))
            {
                var raw = File.ReadAllText(_settingsPath, Encoding.UTF8);
                if (JsonNode.Parse(raw) is JsonObject obj)
                {
                    _settingsJson = obj;
                }
            }
        }
        catch
        {
            _settingsJson = new JsonObject();
        }

        if (TryGetDouble(_settingsJson, "windowOpacity", out var op))
            _widgetOpacity = Math.Clamp(op, 0.45, 1.0);
        if (TryGetBool(_settingsJson, "lockPosition", out var locked))
            _lockPosition = locked;
        if (TryGetString(_settingsJson, "windowLayer", out var layer) && (layer is "bottom" or "normal" or "topmost"))
            _windowLayer = layer;
        if (TryGetBool(_settingsJson, "showInTaskbar", out var tb))
            _showInTaskbar = tb;
        if (TryGetString(_settingsJson, "displayMode", out var dm) && (dm is "widget" or "sidebar"))
            _displayMode = dm;
        if (TryGetString(_settingsJson, "sidebarEdge", out var se) && (se is "left" or "right"))
            _sidebarEdge = se;
        if (TryGetInt(_settingsJson, "sidebarWidth", out var sw))
            _sidebarWidth = Math.Max(520, sw);
        if (TryGetInt(_settingsJson, "sidebarHeight", out var sh))
            _sidebarHeight = sh <= 0 ? 0 : Math.Max(280, sh);
        if (TryGetBool(_settingsJson, "sidebarAutoHide", out var sah))
            _sidebarAutoHide = sah;
        if (TryGetBool(_settingsJson, "sidebarShowEdgeHandle", out var seh))
            _sidebarShowEdgeHandle = seh;
        if (TryGetInt(_settingsJson, "sidebarButtonX", out var sbx))
            _sidebarButtonX = sbx;
        if (TryGetBool(_settingsJson, "sidebarButtonLocked", out var sbl))
            _sidebarButtonLocked = sbl;
        if (TryGetString(_settingsJson, "airportCode", out var ac) && !string.IsNullOrWhiteSpace(ac))
            _badgeAirportCode = ac.Trim().ToUpperInvariant();
        if (TryGetString(_settingsJson, "defaultView", out var dv) && dv == "arr")
            _badgeViewMode = "arr";
        if (TryGetBool(_settingsJson, "directConnect", out var dc))
            _directConnect = dc;
        if (TryGetString(_settingsJson, "preferredCloudflareIps", out var cfIps))
            _preferredCfIps = cfIps.Trim();
        if (TryGetBool(_settingsJson, "autoCheckUpdates", out var autoUpd))
            _autoCheckUpdates = autoUpd;
        if (TryGetString(_settingsJson, "skippedUpdateVersion", out var skipVer))
            _skippedUpdateVersion = UpdateService.NormalizeVersion(skipVer);
        if (TryGetString(_settingsJson, "updateRepo", out var repo) && !string.IsNullOrWhiteSpace(repo))
            _updateRepo = repo.Trim().Trim('/');
    }

    private void PersistWindowGeometry()
    {
        if (_isFullscreen) return;
        _settingsJson["displayMode"] = _displayMode;
        _settingsJson["windowX"] = _widgetBounds.X;
        _settingsJson["windowY"] = _widgetBounds.Y;
        _settingsJson["windowWidth"] = _widgetBounds.Width;
        _settingsJson["windowHeight"] = _widgetBounds.Height;
        _settingsJson["sidebarEdge"] = _sidebarEdge;
        _settingsJson["sidebarWidth"] = _sidebarWidth;
        _settingsJson["sidebarHeight"] = _sidebarHeight;
        _settingsJson["sidebarAutoHide"] = _sidebarAutoHide;
        _settingsJson["sidebarShowEdgeHandle"] = _sidebarShowEdgeHandle;
        _settingsJson["sidebarButtonX"] = _sidebarButtonX;
        _settingsJson["sidebarButtonLocked"] = _sidebarButtonLocked;
        _settingsJson["windowOpacity"] = Math.Round(_widgetOpacity, 2);
        _settingsJson["windowLayer"] = _windowLayer;
        _settingsJson["lockPosition"] = _lockPosition;
        _settingsJson["showInTaskbar"] = _showInTaskbar;
        WriteSettingsToDisk();
    }

    private void WriteSettingsToDisk()
    {
        try
        {
            Directory.CreateDirectory(_dataDir);
            var temp = _settingsPath + ".tmp";
            var json = _settingsJson.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(temp, json, Utf8NoBom);
            File.Move(temp, _settingsPath, true);
        }
        catch
        {
            // 磁盘写入失败时静默降级
        }
    }

    private void WriteCacheFileSafe(string fileName, string content)
    {
        try
        {
            var cacheDir = Path.Combine(_dataDir, "cache");
            Directory.CreateDirectory(cacheDir);
            var targetPath = Path.Combine(cacheDir, fileName);
            var tempPath = targetPath + ".tmp";
            File.WriteAllText(tempPath, content, Utf8NoBom);
            File.Move(tempPath, targetPath, true);
        }
        catch
        {
            // 磁盘写入失败时静默降级
        }
    }

    private static bool TryGetInt(JsonObject obj, string key, out int value)
    {
        value = 0;
        if (obj.TryGetPropertyValue(key, out var node) && node is JsonValue jv)
        {
            if (jv.TryGetValue<int>(out value)) return true;
            if (jv.TryGetValue<double>(out var d))
            {
                value = (int)Math.Round(d);
                return true;
            }
        }
        return false;
    }

    private static bool TryGetDouble(JsonObject obj, string key, out double value)
    {
        value = 0;
        if (obj.TryGetPropertyValue(key, out var node) && node is JsonValue jv && jv.TryGetValue<double>(out value))
        {
            return true;
        }
        return false;
    }

    private static bool TryGetBool(JsonObject obj, string key, out bool value)
    {
        value = false;
        if (obj.TryGetPropertyValue(key, out var node) && node is JsonValue jv && jv.TryGetValue<bool>(out value))
        {
            return true;
        }
        return false;
    }

    private static bool TryGetString(JsonObject obj, string key, out string value)
    {
        value = string.Empty;
        if (obj.TryGetPropertyValue(key, out var node) && node is JsonValue jv && jv.TryGetValue<string>(out var s) && s != null)
        {
            value = s;
            return true;
        }
        return false;
    }

    private static string ResolveAppRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        for (var i = 0; i < 6 && dir != null; i++)
        {
            if (File.Exists(Path.Combine(dir.FullName, "web", "index.html")))
            {
                return dir.FullName;
            }
            dir = dir.Parent;
        }
        return AppContext.BaseDirectory;
    }

    private bool ReadStartFullscreenDefault()
    {
        if (TryGetBool(_settingsJson, "startFullscreen", out var savedFs))
        {
            return savedFs;
        }
        try
        {
            var cfgPath = Path.Combine(_appRoot, "config.js");
            if (!File.Exists(cfgPath)) return false;
            var content = File.ReadAllText(cfgPath);
            var m = Regex.Match(content, @"startFullscreen\s*:\s*(true|false)", RegexOptions.IgnoreCase);
            if (m.Success)
            {
                return m.Groups[1].Value.Equals("true", StringComparison.OrdinalIgnoreCase);
            }
        }
        catch
        {
            // 默认以桌面小组件形态启动
        }
        return false;
    }
}
