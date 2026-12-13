namespace DicomLogAnalyser.Core.Sources;

public sealed record CandidateFile(string RelPath, long Size, DateTimeOffset ModifiedUtc, DateOnly ModifiedDate);

/// <summary>
/// Which files of a folder are analysed. By default the newest file of every active log stream (see
/// <see cref="Default"/>); this choice is made again at every start of the analyser and followed while it runs. Users may
/// add older files; the chosen files' last-modified dates must lie within <see cref="MaxDays"/> consecutive calendar
/// days, counted in the source's time zone (or this computer's when none is set). The chosen files are indexed
/// completely. Imported bundles are not limited.
/// </summary>
public static class FileSelection
{
    public const int MaxDays = 5;
    public const int MaxListed = 5000;

    public static IReadOnlyList<CandidateFile> List(SourceDefinition source, TimeZoneInfo? zone)
    {
        ArgumentNullException.ThrowIfNull(source);
        var tz = zone ?? TimeZoneInfo.Local;
        return new FileEnumerator(source.Path, source.Recursive, PathValidator.SplitPatterns(source.IncludePatterns)).Enumerate()
            .Select(f => Candidate(source.Path, f, tz))
            .OrderByDescending(f => f.ModifiedUtc).ThenBy(f => f.RelPath, StringComparer.Ordinal)
            .ToList();
    }

    public static CandidateFile Candidate(string root, FileInfo file, TimeZoneInfo tz)
    {
        ArgumentNullException.ThrowIfNull(file);
        ArgumentNullException.ThrowIfNull(tz);
        var utc = new DateTimeOffset(file.LastWriteTimeUtc, TimeSpan.Zero);
        var local = TimeZoneInfo.ConvertTime(utc, tz);
        return new CandidateFile(Path.GetRelativePath(root, file.FullName).Replace('\\', '/'), file.Length, utc, DateOnly.FromDateTime(local.DateTime));
    }

    /// <summary>Number of calendar days covered by the files' modification dates (0 for none).</summary>
    public static int SpanDays(IEnumerable<CandidateFile> files)
    {
        var dates = files.Select(f => f.ModifiedDate).ToList();
        return dates.Count == 0 ? 0 : dates.Max().DayNumber - dates.Min().DayNumber + 1;
    }

    /// <summary>
    /// The default choice: the newest file of every active log stream, that is the file each service is writing now.
    /// A stream is one log of one folder: files in the same folder whose names differ only in digits and separators
    /// (dates, rotation counters such as <c>B3DWEB20261213_2.log</c> or <c>app.log.1</c>) belong to the same stream, so
    /// each gateway subfolder, IIS, VOL and MSI are streams of their own. Streams whose newest file is older than the
    /// <see cref="MaxDays"/> calendar days before the folder's newest file (for example a gateway that no longer runs)
    /// are left out.
    /// </summary>
    public static IReadOnlyList<string> Default(IReadOnlyList<CandidateFile> files)
    {
        ArgumentNullException.ThrowIfNull(files);
        if (files.Count == 0) return [];
        var first = files.Max(f => f.ModifiedDate).AddDays(-(MaxDays - 1));
        return files.GroupBy(f => StreamKey(f.RelPath), StringComparer.Ordinal)
            .Select(g => g.OrderByDescending(f => f.ModifiedUtc).ThenByDescending(f => f.RelPath, StringComparer.Ordinal).First())
            .Where(f => f.ModifiedDate >= first)
            .Select(f => f.RelPath)
            .Order(StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>
    /// Keeps a saved choice current while the analyser runs: the newest file of every active stream is always added
    /// (a log that rolled over to a new file is followed), and chosen files outside the <see cref="MaxDays"/> calendar days
    /// before the newest chosen file are dropped. Returns the choice unchanged when nothing applies.
    /// </summary>
    public static IReadOnlyList<string> Follow(IReadOnlyList<string> selected, IReadOnlyList<CandidateFile> files)
    {
        ArgumentNullException.ThrowIfNull(selected);
        ArgumentNullException.ThrowIfNull(files);
        var byPath = files.ToDictionary(f => f.RelPath, StringComparer.Ordinal);
        var chosen = selected.Concat(Default(files)).Distinct(StringComparer.Ordinal).ToList();
        var present = chosen.Where(byPath.ContainsKey).Select(p => byPath[p]).ToList();
        if (present.Count == 0) return selected;
        var first = present.Max(f => f.ModifiedDate).AddDays(-(MaxDays - 1));
        // Files no longer in the folder stay listed: rotation handling and the index decide what happens to them.
        return chosen.Where(p => !byPath.TryGetValue(p, out var f) || f.ModifiedDate >= first).Order(StringComparer.Ordinal).ToList();
    }

    /// <summary>The stream a file belongs to: its folder and its name without digits and separators.</summary>
    public static string StreamKey(string relPath)
    {
        ArgumentNullException.ThrowIfNull(relPath);
        var slash = relPath.LastIndexOf('/');
        var dir = slash < 0 ? "" : relPath[..slash];
        var name = relPath[(slash + 1)..];
        // Rotation counters after the extension (app.log.1, app.log.2.gz).
        name = System.Text.RegularExpressions.Regex.Replace(name, @"(\.\d+)+(\.gz)?$", "", System.Text.RegularExpressions.RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
        var dot = name.LastIndexOf('.');
        var ext = dot > 0 ? name[dot..] : "";
        var stem = dot > 0 ? name[..dot] : name;
        var letters = new string(stem.Where(char.IsLetter).Select(char.ToLowerInvariant).ToArray());
        return dir + "|" + letters + ext.ToLowerInvariant();
    }

    /// <summary>Returns a problem with a requested selection, or null when it is acceptable.</summary>
    public static string? Validate(IReadOnlyList<string>? selected, IReadOnlyList<CandidateFile> files)
    {
        ArgumentNullException.ThrowIfNull(files);
        if (selected is null || selected.Count == 0) return "Choose at least one file.";
        if (selected.Count > MaxListed) return "Too many files selected.";
        var byPath = files.ToDictionary(f => f.RelPath, StringComparer.Ordinal);
        var chosen = new List<CandidateFile>();
        foreach (var path in selected.Distinct(StringComparer.Ordinal))
        {
            if (!byPath.TryGetValue(path, out var f)) return "A selected file is no longer in the folder. Reload the file list and choose again.";
            chosen.Add(f);
        }

        var span = SpanDays(chosen);
        return span > MaxDays
            ? $"The selected files were modified over {span} calendar days. At most {MaxDays} days can be analysed per folder: choose files from {MaxDays} consecutive days or fewer."
            : null;
    }
}
