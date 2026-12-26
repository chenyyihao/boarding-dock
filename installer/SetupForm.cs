using System.Drawing.Drawing2D;

namespace BoardingDockInstaller;

/// <summary>
/// Apple 极简设计风格 Windows 安装/升级向导：
/// - 高 DPI 清晰 ClearType 排版，零额外依赖
/// - 支持常规安装与 --update 无损自动升级模式
/// </summary>
internal sealed class SetupForm : Form
{
    private readonly InstallerOptions _options;
    private readonly TextBox _dirBox;
    private readonly CheckBox _chkDesktop;
    private readonly CheckBox _chkStartMenu;
    private readonly CheckBox _chkAutoStart;
    private readonly Button _btnBrowse;
    private readonly Button _btnPrimary;
    private readonly Button _btnCancel;
    private readonly ProgressBar _progressBar;
    private readonly Label _statusLabel;
    private readonly Panel _optionsPanel;

    private CancellationTokenSource? _cts;
    private bool _completed;
    private string _installedDir = "";

    public SetupForm(InstallerOptions options)
    {
        _options = options;

        var existingDir = string.IsNullOrWhiteSpace(options.TargetDir)
            ? InstallEngine.DetectExistingInstallDir()
            : options.TargetDir;
        var initialDir = existingDir ?? InstallEngine.DefaultInstallDir;
        var installedVer = InstallEngine.DetectInstalledVersion();

        Text = options.IsUpdate
            ? $"正在升级 机场航班大屏 v{Program.AppVersion}"
            : $"机场航班大屏 (Boarding Dock) v{Program.AppVersion}";
        StartPosition = FormStartPosition.CenterScreen;
        FormBorderStyle = FormBorderStyle.FixedSingle;
        MaximizeBox = false;
        MinimizeBox = true;
        ClientSize = new Size(520, options.IsUpdate ? 240 : 410);
        BackColor = Color.FromArgb(248, 249, 252);
        ForeColor = Color.FromArgb(24, 28, 38);
        Font = new Font("Microsoft YaHei UI", 9.5f, FontStyle.Regular);
        DoubleBuffered = true;

        var header = new Panel
        {
            Dock = DockStyle.Top,
            Height = 96,
            BackColor = Color.FromArgb(14, 19, 32),
            Padding = new Padding(26, 20, 26, 16)
        };
        var title = new Label
        {
            Text = "机场航班大屏 · Boarding Dock",
            ForeColor = Color.FromArgb(247, 217, 58),
            Font = new Font("Microsoft YaHei UI", 14.5f, FontStyle.Bold),
            AutoSize = true,
            Location = new Point(26, 20)
        };
        var subtitleText = options.IsUpdate
            ? $"正在无损升级至 v{Program.AppVersion}（自动保留个人配置与 API Key）"
            : !string.IsNullOrEmpty(installedVer)
                ? $"检测到已安装 v{installedVer}，本次将无损升级至 v{Program.AppVersion}"
                : $"v{Program.AppVersion} · 实时机场航班桌面小组件与任务栏侧边栏";
        var subtitle = new Label
        {
            Text = subtitleText,
            ForeColor = Color.FromArgb(204, 214, 232),
            Font = new Font("Microsoft YaHei UI", 9.2f, FontStyle.Regular),
            AutoSize = true,
            Location = new Point(28, 56)
        };
        header.Controls.Add(title);
        header.Controls.Add(subtitle);
        Controls.Add(header);

        _optionsPanel = new Panel
        {
            Location = new Point(26, 114),
            Size = new Size(468, 174),
            BackColor = Color.White,
            Visible = !options.IsUpdate
        };
        _optionsPanel.Paint += (_, e) =>
        {
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            using var pen = new Pen(Color.FromArgb(226, 231, 240), 1);
            e.Graphics.DrawRectangle(pen, 0, 0, _optionsPanel.Width - 1, _optionsPanel.Height - 1);
        };

        var dirLabel = new Label
        {
            Text = "安装位置（无需管理员权限）",
            Location = new Point(16, 14),
            AutoSize = true,
            Font = new Font("Microsoft YaHei UI", 9.2f, FontStyle.Bold),
            ForeColor = Color.FromArgb(40, 46, 60)
        };
        _dirBox = new TextBox
        {
            Text = initialDir,
            Location = new Point(16, 39),
            Size = new Size(348, 28),
            Font = new Font("Microsoft YaHei UI", 9.2f)
        };
        _btnBrowse = new Button
        {
            Text = "浏览…",
            Location = new Point(372, 38),
            Size = new Size(78, 28),
            FlatStyle = FlatStyle.System
        };
        _btnBrowse.Click += (_, _) =>
        {
            using var dlg = new FolderBrowserDialog
            {
                Description = "选择机场航班大屏安装目录",
                SelectedPath = _dirBox.Text
            };
            if (dlg.ShowDialog(this) == DialogResult.OK)
            {
                _dirBox.Text = dlg.SelectedPath;
            }
        };

        _chkDesktop = new CheckBox
        {
            Text = "创建桌面快捷方式",
            Checked = true,
            AutoSize = true,
            Location = new Point(16, 82)
        };
        _chkStartMenu = new CheckBox
        {
            Text = "创建开始菜单快捷方式",
            Checked = true,
            AutoSize = true,
            Location = new Point(16, 110)
        };
        _chkAutoStart = new CheckBox
        {
            Text = "开机自动启动",
            Checked = false,
            AutoSize = true,
            Location = new Point(16, 138)
        };

        _optionsPanel.Controls.AddRange(new Control[]
        {
            dirLabel, _dirBox, _btnBrowse, _chkDesktop, _chkStartMenu, _chkAutoStart
        });
        Controls.Add(_optionsPanel);

        var progressY = options.IsUpdate ? 124 : 302;
        _statusLabel = new Label
        {
            Text = options.IsUpdate ? "准备升级…" : "点击「立即安装」开始部署，过程仅需数秒。",
            Location = new Point(26, progressY),
            Size = new Size(468, 22),
            ForeColor = Color.FromArgb(72, 82, 102)
        };
        _progressBar = new ProgressBar
        {
            Location = new Point(26, progressY + 26),
            Size = new Size(468, 12),
            Style = ProgressBarStyle.Continuous,
            Minimum = 0,
            Maximum = 100
        };
        Controls.Add(_statusLabel);
        Controls.Add(_progressBar);

        var btnY = options.IsUpdate ? 184 : 352;
        _btnPrimary = new Button
        {
            Text = options.IsUpdate ? "正在升级…" : (!string.IsNullOrEmpty(installedVer) ? "立即无损升级" : "立即安装"),
            Location = new Point(358, btnY),
            Size = new Size(136, 36),
            BackColor = Color.FromArgb(14, 19, 32),
            ForeColor = Color.FromArgb(247, 217, 58),
            FlatStyle = FlatStyle.Flat,
            Font = new Font("Microsoft YaHei UI", 9.5f, FontStyle.Bold),
            Cursor = Cursors.Hand
        };
        _btnPrimary.FlatAppearance.BorderSize = 0;
        _btnPrimary.Click += async (_, _) =>
        {
            if (_completed)
            {
                InstallEngine.LaunchApp(_installedDir);
                Close();
                return;
            }
            await StartInstallAsync();
        };

        _btnCancel = new Button
        {
            Text = "取消",
            Location = new Point(258, btnY),
            Size = new Size(90, 36),
            FlatStyle = FlatStyle.Flat,
            BackColor = Color.White,
            ForeColor = Color.FromArgb(60, 68, 84),
            Cursor = Cursors.Hand
        };
        _btnCancel.FlatAppearance.BorderColor = Color.FromArgb(210, 216, 228);
        _btnCancel.Click += (_, _) =>
        {
            _cts?.Cancel();
            Close();
        };

        Controls.Add(_btnPrimary);
        Controls.Add(_btnCancel);

        if (options.IsUpdate)
        {
            Shown += async (_, _) => await StartInstallAsync();
        }
    }

    private async Task StartInstallAsync()
    {
        var dir = _dirBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(dir))
        {
            MessageBox.Show(this, "请先选择有效的安装目录。", "提示", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        _btnPrimary.Enabled = false;
        _btnBrowse.Enabled = false;
        _dirBox.Enabled = false;
        _chkDesktop.Enabled = false;
        _chkStartMenu.Enabled = false;
        _chkAutoStart.Enabled = false;
        _cts = new CancellationTokenSource();

        var progress = new Progress<(int Percent, string Status)>(p =>
        {
            _progressBar.Value = Math.Clamp(p.Percent, 0, 100);
            _statusLabel.Text = p.Status;
        });

        try
        {
            var req = new InstallRequest(
                InstallDir: dir,
                CreateDesktopShortcut: _chkDesktop.Checked,
                CreateStartMenuShortcut: _chkStartMenu.Checked,
                AutoStart: _chkAutoStart.Checked,
                IsUpdate: _options.IsUpdate,
                WaitPid: _options.WaitPid);

            await InstallEngine.InstallAsync(req, progress, _cts.Token);
            _installedDir = dir;
            _completed = true;

            if (_options.IsUpdate && _options.AutoLaunch)
            {
                InstallEngine.LaunchApp(dir);
                Close();
                return;
            }

            _btnPrimary.Text = "启动大屏";
            _btnPrimary.Enabled = true;
            _btnCancel.Text = "完成";
        }
        catch (OperationCanceledException)
        {
            _statusLabel.Text = "已取消安装";
            _btnPrimary.Enabled = true;
        }
        catch (Exception ex)
        {
            _statusLabel.Text = "安装失败";
            MessageBox.Show(this, $"安装过程出错：\n{ex.Message}", "安装失败", MessageBoxButtons.OK, MessageBoxIcon.Error);
            _btnPrimary.Enabled = true;
            _btnBrowse.Enabled = true;
            _dirBox.Enabled = true;
        }
    }
}
