using System;
using System.Globalization;
using System.Reflection;

namespace DiD;

/// <summary>The build's date, kept out of Program.cs so the harness tests the real code.</summary>
internal static class BuildInfo
{
    /// <summary>The day this exe was built, from the BuildDate metadata DiD.csproj stamps in, or null if missing.</summary>
    public static DateTime? Date()
    {
        foreach (var attribute in typeof(BuildInfo).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>())
            if (attribute.Key == "BuildDate" && DateTime.TryParseExact(attribute.Value, "yyyy-MM-dd",
                    CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime day))
                return day;
        return null;
    }

    /// <summary>The version and the build's date as DD:MM:YYYY, e.g. "1.2.3 31:12:2030".</summary>
    public static string VersionAndDate() =>
        Date() is DateTime day ? $"{Program.Version()} {day:dd}:{day:MM}:{day:yyyy}" : Program.Version();
}
