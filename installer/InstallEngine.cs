using System.Diagnostics;
using System.IO.Compression;
using System.Reflection;
using System.Text;
using Microsoft.Win32;

namespace BoardingDockInstaller;

internal sealed record InstallRequest(
    string InstallDir,
    bool CreateDesktopShortcut,
    bool CreateStartMenuShortcut,
    bool AutoStart,
    bool IsUpdate,
    int WaitPid);

internal static class InstallEngine
{
    public const string AppDisplayName = "机场航班大屏 (Boarding Dock)";
    public const string MainExeName = "机场航班大屏.exe";
    public const string UninstallerName = "Uninstall.exe";
    private const string UninstallRegPath = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\BoardingDock";
    private const string RunRegPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunRegName = "AirportFIDS";
    private const string PayloadResourceName = "BoardingDockInstaller.payload.zip";

    public static string DefaultInstallDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BoardingDock");

    public static string? DetectExistingInstallDir()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(UninstallRegPath);
            var loc = key?.GetValue("InstallLocation") as string;
            if (!string.IsNullOrWhiteSpace(loc) && Directory.Exists(loc))
            {
                return loc;
            }
        }
        catch { }

        if (File.Exists(Path.Combine(DefaultInstallDir, MainExeName)))
        {
            return DefaultInstallDir;
        }
        return null;
    }

    public static string? DetectInstalledVersion()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(UninstallRegPath);
            var v = key?.GetValue("DisplayVersion") as string;
            if (!string.IsNullOrWhiteSpace(v)) return v.Trim();
        }
        catch { }
        return null;
    }

    public static async Task InstallAsync(
        InstallRequest req,
        IProgress<(int Percent, string Status)> progress,
        CancellationToken ct)
    {
        await Task.Run(() =>
        {
            var installDir = Path.GetFullPath(req.InstallDir.Trim());
            Directory.CreateDirectory(installDir);

            progress.Report((8, req.IsUpdate ? "正在等待旧版本退出…" : "正在准备安装环境…"));
            WaitForRunningAppToExit(installDir, req.WaitPid, ct);

            progress.Report((18, "正在读取安装包资源…"));
            using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(PayloadResourceName)
                ?? throw new InvalidOperationException("安装包内缺少程序资源文件 (payload.zip)。");

            using var archive = new ZipArchive(stream, ZipArchiveMode.Read);
            var entries = archive.Entries.Where(e => !string.IsNullOrEmpty(e.Name)).ToList();
            if (entries.Count == 0)
            {
                throw new InvalidOperationException("安装包压缩内容为空。");
            }

            int extracted = 0;
            foreach (var entry in entries)
            {
                ct.ThrowIfCancellationRequested();
                var relPath = entry.FullName.Replace('/', Path.DirectorySeparatorChar).TrimStart(Path.DirectorySeparatorChar);
                var destPath = Path.GetFullPath(Path.Combine(installDir, relPath));
                if (!destPath.StartsWith(installDir, StringComparison.OrdinalIgnoreCase)) continue;

                // 无损升级保护：已有个人配置、API Key、用户缓存数据绝不覆盖
                if (ShouldPreserveExistingFile(relPath, destPath))
                {
                    extracted++;
                    continue;
                }

                var parent = Path.GetDirectoryName(destPath);
                if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);

                ExtractWithRetry(entry, destPath);
                extracted++;

                var pct = 20 + (int)Math.Round(extracted * 62.0 / entries.Count);
                if (extracted == entries.Count || extracted % 5 == 0)
                {
                    progress.Report((Math.Clamp(pct, 20, 82), $"正在写入文件 ({extracted}/{entries.Count})…"));
                }
            }

            progress.Report((86, "正在写入卸载程序与系统注册信息…"));
            CopySelfAsUninstaller(installDir);
            RegisterUninstallEntry(installDir, Program.AppVersion);

            if (!req.IsUpdate)
            {
                var mainExe = Path.Combine(installDir, MainExeName);
                if (req.CreateDesktopShortcut)
                {
                    progress.Report((91, "正在创建桌面快捷方式…"));
                    var desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
                    CreateShortcut(Path.Combine(desktop, "机场航班大屏.lnk"), mainExe, installDir, "机场航班信息大屏 (Boarding Dock)");
                }
                if (req.CreateStartMenuShortcut)
                {
                    progress.Report((94, "正在创建开始菜单快捷方式…"));
                    var startMenu = Path.Combine(
                        Environment.GetFolderPath(Environment.SpecialFolder.Programs),
                        "Boarding Dock");
                    Directory.CreateDirectory(startMenu);
                    CreateShortcut(Path.Combine(startMenu, "机场航班大屏.lnk"), mainExe, installDir, "机场航班信息大屏 (Boarding Dock)");
                    CreateShortcut(Path.Combine(startMenu, "卸载机场航班大屏.lnk"),
                        Path.Combine(installDir, UninstallerName), installDir, "卸载机场航班大屏", $"--uninstall --dir=\"{installDir}\"");
                }
                if (req.AutoStart)
                {
                    SetAutoStart(mainExe, true);
                }
            }

            progress.Report((100, req.IsUpdate ? $"已成功升级到 v{Program.AppVersion}" : "安装完成"));
        }, ct);
    }

    public static void LaunchApp(string installDir)
    {
        var exe = Path.Combine(installDir, MainExeName);
        if (!File.Exists(exe)) return;
        Process.Start(new ProcessStartInfo
        {
            FileName = exe,
            WorkingDirectory = installDir,
            UseShellExecute = true
        });
    }

    public static void Uninstall(string installDir)
    {
        WaitForRunningAppToExit(installDir, 0, CancellationToken.None);

        try { SetAutoStart("", false); } catch { }
        try { Registry.CurrentUser.DeleteSubKeyTree(UninstallRegPath, false); } catch { }

        try
        {
            var desktopLnk = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "机场航班大屏.lnk");
            if (File.Exists(desktopLnk)) File.Delete(desktopLnk);
        }
        catch { }

        try
        {
            var startDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "Boarding Dock");
            if (Directory.Exists(startDir)) Directory.Delete(startDir, true);
        }
        catch { }

        if (Directory.Exists(installDir))
        {
            var escaped = installDir.Replace("\"", "\"\"");
            Process.Start(new ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = $"/c ping 127.0.0.1 -n 2 >nul & rmdir /s /q \"{escaped}\"",
                CreateNoWindow = true,
                UseShellExecute = false
            });
        }
    }

    private static bool ShouldPreserveExistingFile(string relPath, string destPath)
    {
        if (!File.Exists(destPath)) return false;
        var norm = relPath.Replace('\\', '/');
        if (norm.Equals("config.js", StringComparison.OrdinalIgnoreCase)) return true;
        if (norm.Equals("data/settings.json", StringComparison.OrdinalIgnoreCase)) return true;
        if (norm.StartsWith("data/cache/", StringComparison.OrdinalIgnoreCase)) return true;
        if (norm.StartsWith("data/airlines/", StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    private static void ExtractWithRetry(ZipArchiveEntry entry, string destPath)
    {
        Exception? lastEx = null;
        for (int attempt = 0; attempt < 8; attempt++)
        {
            try
            {
                entry.ExtractToFile(destPath, overwrite: true);
                return;
            }
            catch (IOException ex)
            {
                lastEx = ex;
                Thread.Sleep(250);
            }
            catch (UnauthorizedAccessException ex)
            {
                lastEx = ex;
                Thread.Sleep(250);
            }
        }
        throw lastEx ?? new IOException($"无法写入文件：{destPath}");
    }

    private static void WaitForRunningAppToExit(string installDir, int waitPid, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        if (waitPid > 0)
        {
            try
            {
                using var p = Process.GetProcessById(waitPid);
                while (!p.HasExited && DateTime.UtcNow < deadline)
                {
                    ct.ThrowIfCancellationRequested();
                    Thread.Sleep(150);
                }
            }
            catch { }
        }

        // 兜底检查同目录仍在运行的 机场航班大屏.exe
        var targetExe = Path.GetFullPath(Path.Combine(installDir, MainExeName));
        foreach (var p in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(MainExeName)))
        {
            try
            {
                var path = p.MainModule?.FileName;
                if (!string.IsNullOrEmpty(path) &&
                    string.Equals(Path.GetFullPath(path), targetExe, StringComparison.OrdinalIgnoreCase))
                {
                    p.CloseMainWindow();
                    if (!p.WaitForExit(3500))
                    {
                        p.Kill(entireProcessTree: true);
                        p.WaitForExit(2000);
                    }
                }
            }
            catch { }
            finally { p.Dispose(); }
        }
    }

    private static void CopySelfAsUninstaller(string installDir)
    {
        try
        {
            var self = Environment.ProcessPath;
            if (string.IsNullOrEmpty(self) || !File.Exists(self)) return;
            var dest = Path.Combine(installDir, UninstallerName);
            if (!string.Equals(Path.GetFullPath(self), Path.GetFullPath(dest), StringComparison.OrdinalIgnoreCase))
            {
                File.Copy(self, dest, overwrite: true);
            }
        }
        catch { }
    }

    private static void RegisterUninstallEntry(string installDir, string version)
    {
        using var key = Registry.CurrentUser.CreateSubKey(UninstallRegPath);
        if (key == null) return;
        var mainExe = Path.Combine(installDir, MainExeName);
        var uninst = Path.Combine(installDir, UninstallerName);
        key.SetValue("DisplayName", AppDisplayName);
        key.SetValue("DisplayVersion", version);
        key.SetValue("Publisher", "Boarding Dock");
        key.SetValue("InstallLocation", installDir);
        key.SetValue("DisplayIcon", mainExe);
        key.SetValue("UninstallString", $"\"{uninst}\" --uninstall --dir=\"{installDir}\"");
        key.SetValue("NoModify", 1, RegistryValueKind.DWord);
        key.SetValue("NoRepair", 1, RegistryValueKind.DWord);
    }

    private static void SetAutoStart(string exePath, bool enabled)
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunRegPath, writable: true);
        if (key == null) return;
        if (enabled && !string.IsNullOrEmpty(exePath))
        {
            key.SetValue(RunRegName, $"\"{exePath}\"");
        }
        else
        {
            key.DeleteValue(RunRegName, throwOnMissingValue: false);
        }
    }

    private static void CreateShortcut(string lnkPath, string targetExe, string workDir, string desc, string arguments = "")
    {
        static string Esc(string s) => s.Replace("'", "''");
        var script = $@"
$s = (New-Object -ComObject WScript.Shell).CreateShortcut('{Esc(lnkPath)}')
$s.TargetPath = '{Esc(targetExe)}'
$s.WorkingDirectory = '{Esc(workDir)}'
$s.Description = '{Esc(desc)}'
$s.Arguments = '{Esc(arguments)}'
$s.IconLocation = '{Esc(targetExe)},0'
$s.Save()
";
        var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
        using var proc = Process.Start(new ProcessStartInfo
        {
            FileName = "powershell.exe",
            Arguments = $"-NoProfile -NonInteractive -WindowStyle Hidden -EncodedCommand {encoded}",
            CreateNoWindow = true,
            UseShellExecute = false
        });
        proc?.WaitForExit(5000);
    }
}
