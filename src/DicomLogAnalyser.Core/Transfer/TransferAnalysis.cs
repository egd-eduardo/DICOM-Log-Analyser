using System.Globalization;
using System.Text.RegularExpressions;
using DicomLogAnalyser.Core.Indexing;

namespace DicomLogAnalyser.Core.Transfer;

/// <summary>
/// One batch of images of a study: received from a modality, then uploaded (integrated) by the gateway. The image count
/// comes from the gateway's upload job ("to be uploaded 987"); the receiving time from its "Receiving" progress lines
/// (Elapsed Time of each association); the upload figures from its "End upload" line (fSize, uTime, uSpeed).
/// </summary>
public sealed record TransferBatch(
    long ReceivedTs,
    long? UploadedTs,
    long EventId,
    string SourceLabel,
    string CallingAe,
    string? Modality,
    string? Accession,
    string StudyUid,
    int Images,
    double? ReceiveSeconds,
    double? ImagesPerSecond,
    double? SizeMb,
    double? EstimatedReceiveMbPerSecond,
    double? UploadSeconds,
    double? UploadMbitPerSecond,
    double? CompressSeconds,
    double? QueueSeconds,
    double? IntegrationSeconds,
    string UploadStatus,
    string Gateway,
    int LinkMbps,
    double? LinkUsePercent);

/// <summary>Receiving and upload figures of one calling AE title (one modality, or several sharing a title).</summary>
public sealed record ModalityThroughput(
    string CallingAe,
    IReadOnlyList<string> Modalities,
    int Batches,
    long Images,
    double ReceiveSeconds,
    double? ImagesPerSecond,
    double? SlowestImagesPerSecond,
    double? EstimatedReceiveMbPerSecond,
    double? UploadMb,
    double? UploadMbitPerSecond,
    double? SlowestUploadMbitPerSecond,
    double? AverageQueueSeconds,
    double? AverageIntegrationSeconds,
    double? LongestIntegrationSeconds,
    int UploadsFailed,
    int UploadsPending);

/// <summary>C-STORE sends from the gateway to one destination AE title.</summary>
public sealed record DestinationThroughput(string DestinationAe, int Sends, long Files, double SendSeconds, double? FilesPerSecond, double? SlowestFilesPerSecond, long FailedFiles);

/// <summary>
/// Uploads of one gateway (a gateway folder of a source, such as <c>Gateway/Litoral</c>) compared with the capacity of
/// the link it uploads through.
/// </summary>
public sealed record GatewayThroughput(
    long SourceId,
    string Folder,
    string Gateway,
    int LinkMbps,
    bool LinkSet,
    int Uploads,
    double UploadMb,
    double? UploadMbitPerSecond,
    double? LinkUsePercent,
    int LowUploads,
    double? FastestMbitPerSecond);

/// <summary>Uploads that ended during one hour of the day (in each source's time zone), all days of the period together.</summary>
public sealed record HourlyUpload(int Hour, int Uploads, double? UploadMbitPerSecond, double? LinkUsePercent);

/// <summary>One time slot of the combined upload throughput of all gateways.</summary>
public sealed record CombinedSlot(long StartMs, double AverageMbitPerSecond, double PeakMbitPerSecond, int MostAtOnce);

/// <summary>
/// The upload throughput of all gateways together, minute by minute: what the shared path to the data centre and the
/// cloud carries at once. Each upload contributes its size spread over its upload time.
/// </summary>
public sealed record CombinedThroughput(
    long SlotMs,
    IReadOnlyList<CombinedSlot> Slots,
    double PeakMbitPerSecond,
    long? PeakTs,
    int PeakUploadsAtOnce,
    int MostUploadsAtOnce,
    int TotalLinkMbps,
    bool LocalTimes);

public sealed record TransferReport(
    long? FromTs,
    long? ToTs,
    IReadOnlyList<ModalityThroughput> Modalities,
    IReadOnlyList<DestinationThroughput> Destinations,
    IReadOnlyList<TransferBatch> Recent,
    int Batches,
    bool Truncated,
    double Seconds,
    IReadOnlyList<GatewayThroughput> Gateways,
    IReadOnlyList<HourlyUpload> Hours,
    CombinedThroughput? Combined,
    int LowLinkUsePercent,
    int DefaultLinkMbps);

/// <summary>
/// Transfer speeds from B3D Gateway logs: how fast each modality sends images to the gateway, how fast and how soon the
/// gateway uploads (integrates) them, and how fast it forwards studies to DICOM destinations. Receiving lines carry an
/// image count and a duration but no size, so receiving MB/s is estimated from the size the same batch later uploads.
/// </summary>
public sealed partial class TransferAnalysis(IndexDatabase db)
{
    public const int MaxEvents = 400_000;
    public const int MaxRecent = 200;

    /// <summary>Uploads using less than this share of their link are pointed out.</summary>
    public const int LowLinkUsePercent = 30;

    public const int MaxCombinedSlots = 100;

    [GeneratedRegex(@"\bReceiving \(\d+\) \.\.\..*?\bMod (?<mod>[A-Z][A-Z0-9]{0,9}), (?<aet>[^\s,]{1,16}) (?<ip>\d{1,3}(?:\.\d{1,3}){3}):(?<port>\d{1,5}) -> .*?Elapsed Time (?<el>\d+(?:[.,]\d+)?)s, StUID (?<st>\d+(?:\.\d+)+),.*?(?<start>\d{2}/\d{2}/\d{4} \d{2}:\d{2}:\d{2}) - ", RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture, 250)]
    private static partial Regex Receiving();

    [GeneratedRegex(@"\bAdding upload job (?<aet>\S{1,16}) (?<st>\d+(?:\.\d+)+) (?<anr>\S*) \S+ to be uploaded (?<n>\d+) skipped (?<sk>\d+)", RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture, 250)]
    private static partial Regex UploadJob();

    [GeneratedRegex(@"\bBeg upload \((?<n>\d+)\).*?\s(?<st>\d+(?:\.\d+){2,})\s", RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture, 250)]
    private static partial Regex UploadBegin();

    [GeneratedRegex(@"\bEnd upload \((?<n>\d+)\).*?\s(?<st>\d+(?:\.\d+){2,})\s(?<rest>.*)$", RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture, 250)]
    private static partial Regex UploadEnd();

    [GeneratedRegex(@"fSize (?<size>\d+(?:[.,]\d+)?)(?<unit>[KMG]B)\b.*?cTime (?<c>\d+)s\b.*?uTime (?<u>\d+)s\b(?:.*?uSpeed (?<sp>\d+(?:[.,]\d+)?) (?<spu>[KMG])b/s)?", RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture, 250)]
    private static partial Regex UploadFigures();

    [GeneratedRegex(@"\bC-STORE-RQ\b.*?\bDest AET (?<dest>[^\s,]{1,16}),.*?(?<msgs>\d+) messages \((?<ok>\d+) OK, (?<warn>\d+) Warn, (?<fail>\d+) Fail\).*?Elapsed Time (?<prep>\d+)ms \(Prep\) / (?<send>\d+)ms \(SEND\)", RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture, 250)]
    private static partial Regex StoreSend();

    private const string Match = "\"Receiving (\" OR \"upload job\" OR \"Beg upload\" OR \"End upload\" OR \"C-STORE-RQ\"";

    private sealed class Session
    {
        public required string Aet { get; init; }
        public required string StudyUid { get; init; }
        public string? Modality { get; set; }
        public double Seconds { get; set; }
        public long LastTs { get; set; }
        public bool Claimed { get; set; }
    }

    private sealed class Batch
    {
        public required long Ts { get; init; }
        public required long EventId { get; init; }
        public required string Source { get; init; }
        public required long SourceId { get; init; }
        public required string Folder { get; init; }
        public bool EndUtcKnown { get; set; }
        public TimeZoneInfo? Zone { get; set; }
        public required string Aet { get; init; }
        public required string StudyUid { get; init; }
        public string? Accession { get; init; }
        public required int Images { get; init; }
        public string? Modality { get; set; }
        public double? ReceiveSeconds { get; set; }
        public long? ReceiveEndTs { get; set; }
        public long? BeginTs { get; set; }
        public long? EndTs { get; set; }
        public double? SizeMb { get; set; }
        public double? CompressSeconds { get; set; }
        public double? UploadSeconds { get; set; }
        public double? UploadMbit { get; set; }
        public string Status { get; set; } = "pending";
    }

    /// <summary>Analyses the last <paramref name="hours"/> of the logs (ending at the newest relevant line), or everything when null.</summary>
    public TransferReport Analyse(IReadOnlyCollection<long>? sourceIds, int? hours)
    {
        if (hours is < 1 or > 24 * 366) throw new ArgumentOutOfRangeException(nameof(hours));
        var clock = System.Diagnostics.Stopwatch.StartNew();
        using var c = db.Open();
        using var snapshot = ReadSnapshot.Begin(c);
        var filter = "";
        var ids = sourceIds?.Take(100).ToList() ?? [];
        if (ids.Count > 0) filter = " AND e.source_id IN (" + string.Join(',', ids.Select((_, i) => "$s" + i.ToString(CultureInfo.InvariantCulture))) + ")";

        long? newest;
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = "SELECT max(e.sort_ts) FROM events e WHERE e.id IN (SELECT rowid FROM events_fts WHERE events_fts MATCH $m)" + filter;
            cmd.Parameters.AddWithValue("$m", Match);
            for (var i = 0; i < ids.Count; i++) cmd.Parameters.AddWithValue("$s" + i.ToString(CultureInfo.InvariantCulture), ids[i]);
            newest = cmd.ExecuteScalar() is long l ? l : null;
        }

        if (newest is null) return new TransferReport(null, null, [], [], [], 0, false, clock.Elapsed.TotalSeconds, [], [], null, LowLinkUsePercent, UploadLinks.DefaultMbps);
        long? from = hours is { } h ? newest.Value - (h * 3_600_000L) : null;

        var sessions = new Dictionary<string, Session>(StringComparer.Ordinal);
        var batches = new List<Batch>();
        var sends = new Dictionary<string, (int Sends, long Files, double Seconds, double? Slowest, long Failed)>(StringComparer.OrdinalIgnoreCase);
        var truncated = false;
        long? firstTs = null;
        var zones = new Dictionary<long, TimeZoneInfo?>();
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = "SELECT e.sort_ts, e.id, e.message, s.label, e.source_id, f.rel_path, e.utc_known, s.time_zone FROM events e JOIN sources s ON s.id = e.source_id JOIN files f ON f.id = e.file_id " +
                "WHERE e.id IN (SELECT rowid FROM events_fts WHERE events_fts MATCH $m)" + filter + (from is null ? "" : " AND e.sort_ts >= $from") +
                " ORDER BY e.sort_ts, e.id LIMIT " + (MaxEvents + 1).ToString(CultureInfo.InvariantCulture);
            cmd.Parameters.AddWithValue("$m", Match);
            for (var i = 0; i < ids.Count; i++) cmd.Parameters.AddWithValue("$s" + i.ToString(CultureInfo.InvariantCulture), ids[i]);
            if (from is not null) cmd.Parameters.AddWithValue("$from", from.Value);
            using var r = cmd.ExecuteReader();
            var n = 0;
            while (r.Read())
            {
                if (++n > MaxEvents)
                {
                    truncated = true;
                    break;
                }

                var ts = r.GetInt64(0);
                firstTs ??= ts;
                try
                {
                    var sourceId = r.GetInt64(4);
                    if (!zones.TryGetValue(sourceId, out var zone)) zones[sourceId] = zone = Ingestor.ResolveTimeZone(r.IsDBNull(7) ? null : r.GetString(7));
                    var rel = r.GetString(5);
                    var line = new Line(ts, r.GetInt64(1), r.GetString(3), sourceId, rel.LastIndexOf('/') is var i and > 0 ? rel[..i] : "", r.GetInt64(6) != 0, zone);
                    Read(line, r.GetString(2), sessions, batches, sends);
                }
                catch (RegexMatchTimeoutException)
                {
                    // Pathological line: skipped.
                }
            }
        }

        var links = new UploadLinks(db).All();
        int Link(Batch b) => links.TryGetValue((b.SourceId, b.Folder), out var m) ? m : UploadLinks.DefaultMbps;
        var recent = batches.OrderByDescending(b => b.Ts).Take(MaxRecent).Select(b => ToRecord(b, Link(b))).ToList();
        var modalities = batches.GroupBy(b => b.Aet, StringComparer.OrdinalIgnoreCase).Select(Summarise)
            .OrderBy(m => m.CallingAe, StringComparer.OrdinalIgnoreCase).ToList();
        var destinations = sends.Select(kv => new DestinationThroughput(kv.Key, kv.Value.Sends, kv.Value.Files, Math.Round(kv.Value.Seconds, 1),
                kv.Value.Seconds > 0 ? Math.Round(kv.Value.Files / kv.Value.Seconds, 1) : null, kv.Value.Slowest is { } s ? Math.Round(s, 1) : null, kv.Value.Failed))
            .OrderBy(d => d.DestinationAe, StringComparer.OrdinalIgnoreCase).ToList();
        var uploaded = batches.Where(b => b.Status == "uploaded" && b.SizeMb > 0 && b.UploadSeconds > 0 && b.EndTs is not null).ToList();
        var gateways = batches.GroupBy(b => (b.SourceId, b.Folder)).Select(g =>
        {
            var link = Link(g.First());
            var up = g.Where(uploaded.Contains).ToList();
            var mb = up.Sum(b => b.SizeMb!.Value);
            var sec = up.Sum(b => b.UploadSeconds!.Value);
            double? mbit = sec > 0 ? mb * 8 / sec : null;
            return new GatewayThroughput(g.Key.SourceId, g.Key.Folder, Name(g.First()), link, links.ContainsKey(g.Key), up.Count, Math.Round(mb, 1),
                mbit is { } x ? Math.Round(x, 1) : null, mbit is { } y ? Math.Round(100 * y / link, 0) : null,
                up.Count(b => 100 * Rate(b) / link < LowLinkUsePercent), up.Count > 0 ? Math.Round(up.Max(Rate), 1) : null);
        }).OrderBy(g => g.Gateway, StringComparer.OrdinalIgnoreCase).ToList();

        // Hour of the day in which each upload ended, in its source's time zone (local wall-clock times are used as written).
        var byHour = Enumerable.Range(0, 24).Select(hour =>
        {
            var up = uploaded.Where(b => LocalHour(b) == hour).ToList();
            var mb = up.Sum(b => b.SizeMb!.Value);
            var sec = up.Sum(b => b.UploadSeconds!.Value);
            return new HourlyUpload(hour, up.Count, sec > 0 ? Math.Round(mb * 8 / sec, 1) : null,
                up.Count > 0 ? Math.Round(up.Average(b => 100 * Rate(b) / Link(b)), 0) : null);
        }).ToList();

        var totalLink = batches.Select(b => (b.SourceId, b.Folder)).Distinct().Sum(k => links.TryGetValue(k, out var m) ? m : UploadLinks.DefaultMbps);
        var combined = Combine(uploaded, totalLink);
        return new TransferReport(firstTs, newest, modalities, destinations, recent, batches.Count, truncated, clock.Elapsed.TotalSeconds,
            gateways, byHour, combined, LowLinkUsePercent, UploadLinks.DefaultMbps);
    }

    private readonly record struct Line(long Ts, long Id, string Source, long SourceId, string Folder, bool UtcKnown, TimeZoneInfo? Zone);

    private static string Name(Batch b) => b.Folder.Length == 0 ? b.Source : b.Source + ": " + b.Folder;

    /// <summary>Upload speed of one batch in Mbit/s: as logged, or size x 8 / upload time.</summary>
    private static double Rate(Batch b) => b.UploadMbit ?? (b.SizeMb!.Value * 8 / b.UploadSeconds!.Value);

    private static int LocalHour(Batch b)
    {
        var at = DateTimeOffset.FromUnixTimeMilliseconds(b.EndTs!.Value);
        return b.EndUtcKnown && b.Zone is { } z ? TimeZoneInfo.ConvertTime(at, z).Hour : at.UtcDateTime.Hour;
    }

    /// <summary>
    /// Spreads each upload's megabits evenly over its upload time (ending at its End upload line), sums all gateways per
    /// minute, then groups minutes into at most <see cref="MaxCombinedSlots"/> slots (average and busiest minute).
    /// </summary>
    private static CombinedThroughput? Combine(List<Batch> uploaded, int totalLink)
    {
        if (uploaded.Count == 0) return null;
        const long Minute = 60_000;
        var spans = uploaded.Select(b => (End: b.EndTs!.Value, Start: b.EndTs!.Value - (long)(b.UploadSeconds!.Value * 1000), Mbit: Rate(b))).ToList();
        var first = spans.Min(x => x.Start) / Minute;
        var last = spans.Max(x => x.End) / Minute;
        var minutes = (int)Math.Min(last - first + 1, 60L * 24 * 400);
        var load = new double[minutes];
        var count = new int[minutes];
        foreach (var (end, start, mbit) in spans)
        {
            for (var m = start / Minute; m <= end / Minute; m++)
            {
                var i = m - first;
                if (i < 0 || i >= minutes) continue;
                var overlap = Math.Min(end, (m + 1) * Minute) - Math.Max(start, m * Minute);
                if (overlap <= 0) continue;
                load[i] += mbit * overlap / Minute;
                count[i]++;
            }
        }

        long[] sizes = [1, 5, 10, 15, 30, 60, 120, 180, 360, 720, 1440, 2880, 10080];
        var slot = sizes.FirstOrDefault(sz => (minutes + sz - 1) / sz <= MaxCombinedSlots, sizes[^1]);
        var slots = new List<CombinedSlot>();
        for (var i = 0; i < minutes; i += (int)slot)
        {
            var n = (int)Math.Min(slot, minutes - i);
            double sum = 0, peak = 0;
            var most = 0;
            for (var k = i; k < i + n; k++)
            {
                sum += load[k];
                peak = Math.Max(peak, load[k]);
                most = Math.Max(most, count[k]);
            }

            slots.Add(new CombinedSlot((first + i) * Minute, Math.Round(sum / n, 1), Math.Round(peak, 1), most));
        }

        var top = Array.IndexOf(load, load.Max());
        return new CombinedThroughput(slot * Minute, slots, Math.Round(load[top], 1), (first + top) * Minute, count[top], count.Max(), totalLink,
            uploaded.Any(b => !b.EndUtcKnown));
    }

    private static void Read(Line line, string message, Dictionary<string, Session> sessions, List<Batch> batches,
        Dictionary<string, (int Sends, long Files, double Seconds, double? Slowest, long Failed)> sends)
    {
        var ts = line.Ts;
        if (message.Contains("Receiving (", StringComparison.Ordinal) && Receiving().Match(message) is { Success: true } rm)
        {
            // One association: same study, same calling AE and port, same start time. Elapsed Time grows with each line.
            var key = string.Join('|', rm.Groups["st"].Value, rm.Groups["aet"].Value, rm.Groups["port"].Value, rm.Groups["start"].Value);
            if (!sessions.TryGetValue(key, out var s))
            {
                s = new Session { Aet = rm.Groups["aet"].Value, StudyUid = rm.Groups["st"].Value };
                sessions[key] = s;
            }

            s.Modality = rm.Groups["mod"].Value;
            s.Seconds = Math.Max(s.Seconds, Number(rm.Groups["el"].Value));
            s.LastTs = ts;
            return;
        }

        if (message.Contains("upload job", StringComparison.Ordinal) && UploadJob().Match(message) is { Success: true } jm)
        {
            var study = jm.Groups["st"].Value;
            var batch = new Batch
            {
                Ts = ts,
                EventId = line.Id,
                Source = line.Source,
                SourceId = line.SourceId,
                Folder = line.Folder,
                Aet = jm.Groups["aet"].Value,
                StudyUid = study,
                Accession = jm.Groups["anr"].Value.Length > 0 ? jm.Groups["anr"].Value : null,
                Images = int.Parse(jm.Groups["n"].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture),
            };

            // The images of this batch were received by the associations of this study not yet counted in an earlier batch.
            var received = sessions.Values.Where(x => !x.Claimed && x.StudyUid == study && x.LastTs <= ts).ToList();
            if (received.Count > 0)
            {
                batch.ReceiveSeconds = received.Sum(x => x.Seconds);
                batch.ReceiveEndTs = received.Max(x => x.LastTs);
                batch.Modality = received.Last().Modality;
                foreach (var x in received) x.Claimed = true;
            }

            batches.Add(batch);
            return;
        }

        if (message.Contains("Beg upload", StringComparison.Ordinal) && UploadBegin().Match(message) is { Success: true } bm)
        {
            var target = Pending(batches, bm.Groups["st"].Value, bm.Groups["n"].Value, b => b.BeginTs is null);
            if (target is not null) target.BeginTs = ts;
            return;
        }

        if (message.Contains("End upload", StringComparison.Ordinal) && UploadEnd().Match(message) is { Success: true } em)
        {
            var target = Pending(batches, em.Groups["st"].Value, em.Groups["n"].Value, b => b.EndTs is null);
            if (target is null) return;
            target.EndTs = ts;
            target.EndUtcKnown = line.UtcKnown;
            target.Zone = line.Zone;
            var rest = em.Groups["rest"].Value;
            target.Status = rest.Contains("successfully", StringComparison.OrdinalIgnoreCase) ? "uploaded" : "failed";
            if (UploadFigures().Match(rest) is { Success: true } fm)
            {
                var size = Number(fm.Groups["size"].Value);
                target.SizeMb = fm.Groups["unit"].Value switch { "KB" => size / 1024, "GB" => size * 1024, _ => size };
                target.CompressSeconds = Number(fm.Groups["c"].Value);
                target.UploadSeconds = Number(fm.Groups["u"].Value);
                if (fm.Groups["sp"].Success)
                {
                    var sp = Number(fm.Groups["sp"].Value);
                    target.UploadMbit = fm.Groups["spu"].Value switch { "K" => sp / 1000, "G" => sp * 1000, _ => sp };
                }
                else if (target.UploadSeconds > 0)
                {
                    target.UploadMbit = target.SizeMb * 8 / target.UploadSeconds;
                }
            }

            return;
        }

        if (message.Contains("C-STORE-RQ", StringComparison.Ordinal) && StoreSend().Match(message) is { Success: true } sm)
        {
            var dest = sm.Groups["dest"].Value;
            var files = long.Parse(sm.Groups["ok"].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture) + long.Parse(sm.Groups["warn"].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture);
            var failed = long.Parse(sm.Groups["fail"].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture);
            var seconds = long.Parse(sm.Groups["send"].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture) / 1000.0;
            var rate = seconds > 0 ? files / seconds : (double?)null;
            sends.TryGetValue(dest, out var d);
            sends[dest] = (d.Sends + 1, d.Files + files, d.Seconds + seconds, rate is null ? d.Slowest : d.Slowest is null ? rate : Math.Min(d.Slowest.Value, rate.Value), d.Failed + failed);
        }
    }

    /// <summary>The oldest batch of that study with that image count still waiting for this upload step.</summary>
    private static Batch? Pending(List<Batch> batches, string study, string count, Func<Batch, bool> waiting)
    {
        var n = int.Parse(count, NumberStyles.None, CultureInfo.InvariantCulture);
        return batches.FirstOrDefault(b => b.StudyUid == study && b.Images == n && waiting(b))
            ?? batches.FirstOrDefault(b => b.StudyUid == study && waiting(b));
    }

    private static double Number(string text) => double.Parse(text.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture);

    private static TransferBatch ToRecord(Batch b, int link)
    {
        double? ips = b.ReceiveSeconds > 0 ? Math.Round(b.Images / b.ReceiveSeconds.Value, 1) : null;
        double? estMb = b.ReceiveSeconds > 0 && b.SizeMb is { } mb ? Math.Round(mb / b.ReceiveSeconds.Value, 1) : null;
        double? queue = b.BeginTs is { } beg ? Math.Max(0, (beg - b.Ts) / 1000.0) : null;
        double? integration = b.EndTs is { } end && b.ReceiveEndTs is { } rec ? Math.Max(0, (end - rec) / 1000.0) : null;
        return new TransferBatch(b.ReceiveEndTs ?? b.Ts, b.EndTs, b.EventId, b.Source, b.Aet, b.Modality, b.Accession, b.StudyUid, b.Images,
            b.ReceiveSeconds is { } rs ? Math.Round(rs, 1) : null, ips, b.SizeMb is { } s ? Math.Round(s, 1) : null, estMb,
            b.UploadSeconds, b.UploadMbit is { } u ? Math.Round(u, 1) : null, b.CompressSeconds, queue, integration, b.Status,
            Name(b), link, b.Status == "uploaded" && b.SizeMb > 0 && b.UploadSeconds > 0 ? Math.Round(100 * Rate(b) / link, 0) : null);
    }

    private static ModalityThroughput Summarise(IGrouping<string, Batch> g)
    {
        var timed = g.Where(b => b.ReceiveSeconds > 0).ToList();
        var images = timed.Sum(b => (long)b.Images);
        var seconds = timed.Sum(b => b.ReceiveSeconds!.Value);
        var sized = timed.Where(b => b.SizeMb is not null).ToList();
        var uploaded = g.Where(b => b.Status == "uploaded" && b.SizeMb is not null && b.UploadSeconds > 0).ToList();
        var uploadMb = uploaded.Sum(b => b.SizeMb!.Value);
        var uploadSeconds = uploaded.Sum(b => b.UploadSeconds!.Value);
        var queued = g.Where(b => b.BeginTs is not null).Select(b => (b.BeginTs!.Value - b.Ts) / 1000.0).ToList();
        var integration = g.Where(b => b.EndTs is not null && b.ReceiveEndTs is not null).Select(b => Math.Max(0, (b.EndTs!.Value - b.ReceiveEndTs!.Value) / 1000.0)).ToList();
        static double? R(double? v) => v is { } x ? Math.Round(x, 1) : null;
        return new ModalityThroughput(
            g.First().Aet,
            g.Select(b => b.Modality).OfType<string>().Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList(),
            g.Count(),
            g.Sum(b => (long)b.Images),
            Math.Round(seconds, 1),
            R(seconds > 0 ? images / seconds : null),
            R(timed.Count > 0 ? timed.Min(b => b.Images / b.ReceiveSeconds!.Value) : null),
            R(sized.Sum(b => b.ReceiveSeconds!.Value) is var ss and > 0 ? sized.Sum(b => b.SizeMb!.Value) / ss : null),
            uploaded.Count > 0 ? Math.Round(uploadMb, 1) : null,
            R(uploadSeconds > 0 ? uploadMb * 8 / uploadSeconds : null),
            R(uploaded.Count > 0 ? uploaded.Min(b => b.UploadMbit ?? (b.SizeMb!.Value * 8 / b.UploadSeconds!.Value)) : null),
            R(queued.Count > 0 ? queued.Average() : null),
            R(integration.Count > 0 ? integration.Average() : null),
            R(integration.Count > 0 ? integration.Max() : null),
            g.Count(b => b.Status == "failed"),
            g.Count(b => b.Status == "pending"));
    }
}
