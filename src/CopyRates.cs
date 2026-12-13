using System;
using System.Collections.Generic;
using System.Linq;

namespace DiD;

/// <summary>A burst of reads: the bytes programs read, and the time from its start to its latest read.</summary>
internal readonly record struct Burst(long Bytes, TimeSpan Span);

/// <summary>
/// The last few copies' rates, for "Last observed data rates" in the Settings window. Kept in memory only, so the list
/// is blank each time DiD starts. A copy still running is shown first, as its average so far, which is the figure it
/// is listed with once it ends.
/// A copy is one burst of reads on either drive (<see cref="PhoneFiles.TakeActivitySummary"/>), and its rate is the
/// bytes programs read over the time from its first read to its last: the same MB/s as the log's "Activity:" line.
/// Bursts under <see cref="MinBytes"/> are left out, so opening a folder of thumbnails in Explorer does not count.
/// </summary>
internal sealed class CopyRates
{
    public const long MinBytes = 10L * 1048576;
    public const int Kept = 3;

    /// <summary>The list DiD shows. The harness makes its own.</summary>
    public static readonly CopyRates Shared = new();

    private readonly object _gate = new();
    private readonly List<(long Bytes, double Seconds, DateTime EndLocal)> _newestFirst = new();

    /// <summary>Any thread. Records a finished burst if programs read at least <see cref="MinBytes"/> in it.</summary>
    public void Note(long bytes, TimeSpan span, DateTime endLocal)
    {
        if (bytes < MinBytes) return;
        lock (_gate)
        {
            _newestFirst.Insert(0, (bytes, Math.Max(span.TotalSeconds, 0.001), endLocal));
            if (_newestFirst.Count > Kept) _newestFirst.RemoveRange(Kept, _newestFirst.Count - Kept);
        }
    }

    /// <summary>
    /// At most <see cref="Kept"/> lines, newest first: copies still running ("Current copy: 5.8 MB/s  (379 MB so far)"),
    /// then finished ones ("57.3 MB/s  (2.41 GB, 09:31)"). Running bursts under <see cref="MinBytes"/> are left out, as
    /// they would be once finished.
    /// </summary>
    public List<string> Lines(IEnumerable<Burst>? running = null)
    {
        var lines = (running ?? Enumerable.Empty<Burst>())
            .Where(b => b.Bytes >= MinBytes)
            .OrderByDescending(b => b.Bytes)
            .Select(b => $"Current copy: {Rate(b.Bytes, b.Span.TotalSeconds)} MB/s  ({PhoneFiles.Size(b.Bytes)} so far)")
            .ToList();
        lock (_gate)
            lines.AddRange(_newestFirst.Select(r =>
                $"{Rate(r.Bytes, r.Seconds)} MB/s  ({PhoneFiles.Size(r.Bytes)}, {r.EndLocal:HH:mm})"));
        return lines.Take(Kept).ToList();
    }

    /// <summary>The log's Activity formula (PhoneFiles.Counters.Describe), so both show the same number.</summary>
    private static string Rate(long bytes, double seconds) => $"{bytes / 1048576.0 / Math.Max(seconds, 0.001):F1}";
}
