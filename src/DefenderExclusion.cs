using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using Microsoft.Win32;

namespace DiD;

/// <summary>
/// Settings' "For performance, exclude iDryve letter from Microsoft Defender".
/// On a drive Defender scans, opening many files for the first time keeps Defender busy on most of a processor core,
/// and each first open is much slower than a second open of the same file. Excluding the letter is meant to remove
/// that cost.
///
/// Changing Defender's exclusions needs administrator rights and DiD runs without them, so each change runs one
/// PowerShell command through Windows' administrator prompt. Windows also hides the exclusion list from programs
/// without those rights, so the same command records what it set in the registry (HKLM, which DiD can read but not
/// write). That record is what Settings shows and what Setup's uninstaller removes. Exclusions changed by hand in
/// Windows Security are not seen here.
/// </summary>
internal static class DefenderExclusion
{
    /// <summary>The key Setup also keeps its own note in (installer\DiD.iss, CertFlagKey).</summary>
    public const string KeyPath = @"SOFTWARE\DragynX Development\DiD";
    public const string ValueName = "DefenderExclusions";

    /// <summary>The administrator prompt was answered No.</summary>
    public const int Declined = -1;
    public const int CouldNotStart = -2;
    public const int TimedOut = -3;

    /// <summary>"P:" becomes "P:\", the form Defender lists a whole drive in. Null for anything that is not a drive letter.</summary>
    public static string? For(string? drive) => Settings.NormalizeDrive(drive) is string letter ? letter + "\\" : null;

    private static bool IsDriveRoot(string path) =>
        path.Length == 3 && path[0] is >= 'A' and <= 'Z' && path[1] == ':' && path[2] == '\\';

    /// <summary>The drives DiD last had excluded, from its record in the registry. Never throws.</summary>
    public static IReadOnlyList<string> Current()
    {
        try
        {
            using RegistryKey? key = Registry.LocalMachine.OpenSubKey(KeyPath);
            return Parse(key?.GetValue(ValueName) as string);
        }
        catch (Exception ex)
        {
            Log.Info($"Reading iDryve's record of its Microsoft Defender exclusions failed: {ex.Message}");
            return Array.Empty<string>();
        }
    }

    /// <summary>"P:\;Q:\" as a list. Anything that is not a drive root is left out.</summary>
    internal static IReadOnlyList<string> Parse(string? recorded) =>
        (recorded ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Where(IsDriveRoot).Distinct().ToList();

    /// <summary>What has to be removed from and added to Defender's list to get from one set of drives to another.</summary>
    public static (List<string> Remove, List<string> Add) Plan(IEnumerable<string> current, IEnumerable<string> wanted)
    {
        var now = current.ToList();
        var next = wanted.ToList();
        return (now.Where(path => !next.Contains(path)).ToList(), next.Where(path => !now.Contains(path)).ToList());
    }

    /// <summary>
    /// The PowerShell command for one change. It checks its own result in Defender's list and only then writes the
    /// record. Exit codes: 0 done; 2 Defender refused or is not running; 3 an added drive is not in the list
    /// afterwards; 4 a removed drive still is.
    /// </summary>
    /// <param name="wanted">Everything that is to be excluded afterwards: what the record will say.</param>
    internal static string Script(IReadOnlyList<string> remove, IReadOnlyList<string> add, IReadOnlyList<string> wanted)
    {
        // Only "X:\" ever reaches the command line, whatever the caller was given.
        foreach (string path in remove.Concat(add).Concat(wanted))
            if (!IsDriveRoot(path)) throw new ArgumentException($"'{path}' is not a drive such as P:\\");

        static string Quoted(IEnumerable<string> paths) => string.Join(",", paths.Select(path => $"'{path}'"));
        string key = $"'HKLM:\\{KeyPath}'";
        var steps = new List<string>();
        if (remove.Count > 0) steps.Add($"Remove-MpPreference -ExclusionPath {Quoted(remove)}");
        if (add.Count > 0) steps.Add($"Add-MpPreference -ExclusionPath {Quoted(add)}");
        steps.Add("$now = @((Get-MpPreference).ExclusionPath)");
        if (add.Count > 0) steps.Add($"foreach ($p in @({Quoted(add)})) {{ if ($now -notcontains $p) {{ exit 3 }} }}");
        if (remove.Count > 0) steps.Add($"foreach ($p in @({Quoted(remove)})) {{ if ($now -contains $p) {{ exit 4 }} }}");
        if (wanted.Count > 0)
        {
            // Not New-Item -Force on a key that exists: that would empty it, Setup's note included.
            steps.Add($"if (-not (Test-Path {key})) {{ New-Item -Path {key} -Force | Out-Null }}");
            steps.Add($"Set-ItemProperty -Path {key} -Name {ValueName} -Value '{string.Join(";", wanted)}'");
        }
        else
        {
            steps.Add($"if (Test-Path {key}) {{ Remove-ItemProperty -Path {key} -Name {ValueName} -ErrorAction SilentlyContinue }}");
        }
        return "$ErrorActionPreference = 'Stop'; try { " + string.Join("; ", steps) + "; exit 0 } catch { exit 2 }";
    }

    /// <summary>
    /// Makes the change through Windows' administrator prompt and waits for it. Returns the command's exit code
    /// (see <see cref="Script"/>), or <see cref="Declined"/>, <see cref="CouldNotStart"/> or <see cref="TimedOut"/>.
    /// </summary>
    public static int Change(IReadOnlyList<string> current, IReadOnlyList<string> wanted)
    {
        var (remove, add) = Plan(current, wanted);
        if (remove.Count == 0 && add.Count == 0) return 0;
        try
        {
            // The command holds no double quote, so it can sit inside one pair of them.
            var start = new ProcessStartInfo(
                System.IO.Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"),
                $"-NoProfile -NonInteractive -WindowStyle Hidden -Command \"{Script(remove, add, wanted)}\"")
            {
                UseShellExecute = true, // needed for the administrator prompt
                Verb = "runas",
                WindowStyle = ProcessWindowStyle.Hidden,
            };
            using Process? process = Process.Start(start);
            if (process == null) return CouldNotStart;
            if (!process.WaitForExit(60_000)) return TimedOut;
            return process.ExitCode;
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223) // ERROR_CANCELLED
        {
            return Declined;
        }
        catch (Exception ex)
        {
            Log.Info($"Could not start the command that changes Microsoft Defender's exclusions: {ex.GetType().Name}: {ex.Message}");
            return CouldNotStart;
        }
    }

    /// <summary>What an unsuccessful <see cref="Change"/> means, for the user.</summary>
    public static string Explain(int code) => code switch
    {
        0 => "",
        Declined => "Windows' administrator prompt was answered No, so nothing was changed.",
        CouldNotStart => "The command could not be started, so nothing was changed. iDryve's log has the reason.",
        TimedOut => "The command did not finish within a minute. Check the list in Windows Security > Virus & threat " +
                    "protection > Exclusions.",
        2 => "Microsoft Defender did not accept the change (exit code 2). It may be switched off, replaced by another " +
             "antivirus program, or managed by an organisation.",
        3 => "The command ran, but the drives are not in Microsoft Defender's list (exit code 3). A policy or Tamper " +
             "Protection may be overriding it.",
        4 => "The command ran, but Microsoft Defender still lists the drives (exit code 4). A policy may be adding them.",
        _ => $"The command ended with exit code {code}. Check the list in Windows Security > Virus & threat protection > " +
             "Exclusions.",
    };
}
