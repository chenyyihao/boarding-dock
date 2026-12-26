using System.Reflection;

namespace BoardingDockInstaller;

internal static class Program
{
    public static string AppVersion
    {
        get
        {
            try
            {
                var asm = Assembly.GetExecutingAssembly();
                var info = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
                if (!string.IsNullOrWhiteSpace(info))
                {
                    var plus = info.IndexOf('+');
                    var v = (plus > 0 ? info[..plus] : info).TrimStart('v', 'V').Trim();
                    if (!string.IsNullOrEmpty(v)) return v;
                }
                var ver = asm.GetName().Version;
                if (ver != null) return $"{ver.Major}.{ver.Minor}.{Math.Max(0, ver.Build)}";
            }
            catch { }
            return "1.0.1";
        }
    }

    [STAThread]
    private static void Main(string[] args)
    {
        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);

        var opts = InstallerOptions.Parse(args);
        if (opts.IsUninstall)
        {
            RunUninstall(opts);
            return;
        }

        Application.Run(new SetupForm(opts));
    }

    private static void RunUninstall(InstallerOptions opts)
    {
        var dir = string.IsNullOrWhiteSpace(opts.TargetDir)
            ? InstallEngine.DetectExistingInstallDir() ?? InstallEngine.DefaultInstallDir
            : opts.TargetDir;

        var confirm = MessageBox.Show(
            $"确定要卸载「机场航班大屏 (Boarding Dock)」吗？\n\n安装目录：{dir}",
            "卸载确认",
            MessageBoxButtons.YesNo,
            MessageBoxIcon.Question);

        if (confirm != DialogResult.Yes) return;

        try
        {
            InstallEngine.Uninstall(dir);
            MessageBox.Show("已卸载「机场航班大屏 (Boarding Dock)」。", "卸载完成", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show($"卸载过程中遇到错误：\n{ex.Message}", "卸载失败", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }
}

internal sealed class InstallerOptions
{
    public bool IsUpdate { get; init; }
    public bool IsUninstall { get; init; }
    public bool AutoLaunch { get; init; }
    public string TargetDir { get; init; } = "";
    public int WaitPid { get; init; }

    public static InstallerOptions Parse(string[] args)
    {
        bool isUpdate = false, isUninstall = false, autoLaunch = false;
        string targetDir = "";
        int waitPid = 0;

        foreach (var raw in args)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            var a = raw.Trim();
            if (a.Equals("--update", StringComparison.OrdinalIgnoreCase)) isUpdate = true;
            else if (a.Equals("--uninstall", StringComparison.OrdinalIgnoreCase)) isUninstall = true;
            else if (a.Equals("--launch", StringComparison.OrdinalIgnoreCase)) autoLaunch = true;
            else if (a.StartsWith("--dir=", StringComparison.OrdinalIgnoreCase))
                targetDir = a["--dir=".Length..].Trim().Trim('"');
            else if (a.StartsWith("--pid=", StringComparison.OrdinalIgnoreCase))
                int.TryParse(a["--pid=".Length..].Trim(), out waitPid);
        }

        return new InstallerOptions
        {
            IsUpdate = isUpdate,
            IsUninstall = isUninstall,
            AutoLaunch = autoLaunch,
            TargetDir = targetDir,
            WaitPid = waitPid
        };
    }
}
