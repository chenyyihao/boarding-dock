using System.Text.RegularExpressions;

namespace AirportFIDS;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);

        var options = LaunchOptions.Parse(args);
        Application.Run(new MainForm(options));
    }
}

internal sealed class LaunchOptions
{
    public bool? ForceFullscreen { get; init; }
    public Dictionary<string, string> QueryOverrides { get; } = new(StringComparer.OrdinalIgnoreCase);

    public static LaunchOptions Parse(string[] args)
    {
        bool? forceFullscreen = null;
        var result = new LaunchOptions();

        foreach (var raw in args)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            var arg = raw.Trim();

            if (arg.Equals("--fullscreen", StringComparison.OrdinalIgnoreCase) ||
                arg.Equals("-f", StringComparison.OrdinalIgnoreCase))
            {
                forceFullscreen = true;
                continue;
            }

            if (arg.Equals("--windowed", StringComparison.OrdinalIgnoreCase) ||
                arg.Equals("-w", StringComparison.OrdinalIgnoreCase))
            {
                forceFullscreen = false;
                continue;
            }

            var match = Regex.Match(arg, @"^--([a-zA-Z0-9_-]+)=(.+)$");
            if (match.Success)
            {
                var key = match.Groups[1].Value;
                var value = match.Groups[2].Value.Trim('"');
                if (!string.IsNullOrEmpty(value))
                {
                    result.QueryOverrides[key] = value;
                }
            }
        }

        return new LaunchOptions
        {
            ForceFullscreen = forceFullscreen
        }.CopyOverridesFrom(result);
    }

    private LaunchOptions CopyOverridesFrom(LaunchOptions other)
    {
        foreach (var kv in other.QueryOverrides)
        {
            QueryOverrides[kv.Key] = kv.Value;
        }
        return this;
    }
}
