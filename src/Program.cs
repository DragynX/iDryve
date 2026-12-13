using System;
using System.Globalization;
using System.Reflection;
using System.Threading;
using System.Windows.Forms;

namespace DiD;

internal static class Program
{
    public const string DefaultDrive = "P:";

    [STAThread]
    private static int Main(string[] args)
    {
        using var mutex = new Mutex(true, @"Local\DiD-single-instance", out bool firstInstance);
        if (!firstInstance) return 0;

        Application.SetHighDpiMode(HighDpiMode.SystemAware);
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);

        bool trace = Array.IndexOf(args, "--trace") >= 0;
        if (trace) args = Array.FindAll(args, a => a != "--trace");

        if (!TryParseDrive(args, out string? driveOverride))
        {
            MessageBox.Show("Usage: DiD.exe [--drive X:] [--trace]\n" +
                            "--drive uses X: for the photos drive this time, instead of the letter in Settings (default " +
                            DefaultDrive + ").\n--trace records every read to a CSV next to the logs (also in Settings).",
                "iDryve", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return 1;
        }

        Settings settings = Settings.Load(out string? settingsProblem);
        string? logProblem = Log.Configure(settings.LogDir);
        string drive = driveOverride ?? settings.Drive;
        Log.Info($"iDryve {Version()} starting (built {BuildInfo.Date()?.ToString("yyyy-MM-dd") ?? "on an unknown day"}), drive {drive}" +
                 (driveOverride != null ? " (from the command line)" : "") +
                 $", Windows {Environment.OSVersion.Version}");
        if (settingsProblem != null) Log.Info(settingsProblem);
        if (logProblem != null) Log.Info(logProblem);
        if (trace) ReadTrace.Start();

        // Without these a crash leaves no trace in the log.
        Application.ThreadException += (_, e) => Log.Error("Unhandled exception on the tray thread", e.Exception);
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            Log.Info($"Unhandled exception, iDryve is closing: {e.ExceptionObject}");

        Application.Run(new TrayApp(settings, driveOverride));
        Log.Info("iDryve exited");
        return 0;
    }

    /// <summary>The &lt;Version&gt; from DiD.csproj, without any "+build" suffix the SDK may append.</summary>
    internal static string Version() => Application.ProductVersion.Split('+')[0];

    /// <summary>Accepts "P", "P:", "--drive P:". <paramref name="drive"/> is null when no letter was given.</summary>
    private static bool TryParseDrive(string[] args, out string? drive)
    {
        drive = null;
        string? value = null;
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] is "--drive" or "-d")
            {
                if (i + 1 >= args.Length) return false;
                value = args[++i];
            }
            else
            {
                value ??= args[i];
            }
        }
        if (value == null) return true;
        drive = Settings.NormalizeDrive(value);
        return drive != null;
    }
}
