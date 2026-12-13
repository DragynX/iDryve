using System;
using System.IO;
using System.Text.Json;

namespace DiD;

/// <summary>
/// DiD's saved choices, in %LOCALAPPDATA%\DiD\settings.json (always there, even when logs go elsewhere).
/// Start with Windows lives in the registry Run key, where Setup also writes it. Trace reads is not saved: it is
/// diagnostics and starts off every time.
/// </summary>
internal sealed class Settings
{
    /// <summary>Preferred letter for the photos drive, "P:" form.</summary>
    public string Drive { get; set; } = Program.DefaultDrive;

    /// <summary>Log folder, or null for <see cref="Log.DefaultDir"/>.</summary>
    public string? LogDir { get; set; }

    /// <summary>Rainbow tray icon while programs read the drives.</summary>
    public bool AnimateIcon { get; set; } = true;

    /// <summary>Mount the apps drive (apps' shared Documents) next to the photos drive.</summary>
    public bool AppsDriveOn { get; set; } = true;

    /// <summary>Preferred letter for the apps drive, or null for the next free letter after the photos drive.</summary>
    public string? AppsDrive { get; set; }

    public static string FilePath => Path.Combine(Log.DefaultDir, "settings.json");

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    /// <summary>The saved settings, or defaults when there are none or the file cannot be read. Never throws.</summary>
    public static Settings Load(out string? problem)
    {
        problem = null;
        try
        {
            if (!File.Exists(FilePath)) return new Settings();
            var loaded = JsonSerializer.Deserialize<Settings>(File.ReadAllText(FilePath), Json) ?? new Settings();
            loaded.Drive = NormalizeDrive(loaded.Drive) ?? Program.DefaultDrive;
            loaded.AppsDrive = loaded.AppsDrive == null ? null : NormalizeDrive(loaded.AppsDrive);
            if (string.IsNullOrWhiteSpace(loaded.LogDir)) loaded.LogDir = null;
            return loaded;
        }
        catch (Exception ex)
        {
            problem = $"Could not read {FilePath} ({ex.Message}); using the defaults";
            return new Settings();
        }
    }

    /// <summary>Writes the file whole through a temporary file, so a crash never leaves half a file. Returns an error or null.</summary>
    public string? Save()
    {
        try
        {
            Directory.CreateDirectory(Log.DefaultDir);
            string temp = FilePath + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(this, Json));
            File.Move(temp, FilePath, overwrite: true);
            return null;
        }
        catch (Exception ex)
        {
            return ex.Message;
        }
    }

    public Settings Clone() => (Settings)MemberwiseClone();

    /// <summary>Accepts "P", "P:", "P:\". Returns "P:" form, or null when it is not a drive letter.</summary>
    public static string? NormalizeDrive(string? value)
    {
        value = (value ?? "").Trim().TrimEnd('\\').TrimEnd(':');
        if (value.Length != 1 || !char.IsAsciiLetter(value[0])) return null;
        return char.ToUpperInvariant(value[0]) + ":";
    }
}
