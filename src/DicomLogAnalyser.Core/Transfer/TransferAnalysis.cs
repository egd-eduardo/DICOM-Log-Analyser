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
    string UploadStatus);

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

public sealed record TransferReport(
    long? FromTs,
    long? ToTs,
    IReadOnlyList<ModalityThroughput> Modalities,
    IReadOnlyList<DestinationThroughput> Destinations,
    IReadOnlyList<TransferBatch> Recent,
    int Batches,
    bool Truncated,
    double Seconds);

/// <summary>
/// Transfer speeds from B3D Gateway logs: how fast each modality sends images to the gateway, how fast and how soon the
/// gateway uploads (integrates) them, and how fast it forwards studies to DICOM destinations. Receiving lines carry an
/// image count and a duration but no size, so receiving MB/s is estimated from the size the same batch later uploads.
/// </summary>
public sealed partial class TransferAnalysis(IndexDatabase db)
{
    public const int MaxEvents = 400_000;
    public const int MaxRecent = 200;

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

        if (newest is null) return new TransferReport(null, null, [], [], [], 0, false, clock.Elapsed.TotalSeconds);
        long? from = hours is { } h ? newest.Value - (h * 3_600_000L) : null;

        var sessions = new Dictionary<string, Session>(StringComparer.Ordinal);
        var batches = new List<Batch>();
        var sends = new Dictionary<string, (int Sends, long Files, double Seconds, double? Slowest, long Failed)>(StringComparer.OrdinalIgnoreCase);
        var truncated = false;
        long? firstTs = null;
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = "SELECT e.sort_ts, e.id, e.message, s.label FROM events e JOIN sources s ON s.id = e.source_id " +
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
                    Read(ts, r.GetInt64(1), r.GetString(2), r.GetString(3), sessions, batches, sends);
                }
                catch (RegexMatchTimeoutException)
                {
                    // Pathological line: skipped.
                }
            }
        }

        var recent = batches.OrderByDescending(b => b.Ts).Take(MaxRecent).Select(ToRecord).ToList();
        var modalities = batches.GroupBy(b => b.Aet, StringComparer.OrdinalIgnoreCase).Select(Summarise)
            .OrderBy(m => m.CallingAe, StringComparer.OrdinalIgnoreCase).ToList();
        var destinations = sends.Select(kv => new DestinationThroughput(kv.Key, kv.Value.Sends, kv.Value.Files, Math.Round(kv.Value.Seconds, 1),
                kv.Value.Seconds > 0 ? Math.Round(kv.Value.Files / kv.Value.Seconds, 1) : null, kv.Value.Slowest is { } s ? Math.Round(s, 1) : null, kv.Value.Failed))
            .OrderBy(d => d.DestinationAe, StringComparer.OrdinalIgnoreCase).ToList();
        return new TransferReport(firstTs, newest, modalities, destinations, recent, batches.Count, truncated, clock.Elapsed.TotalSeconds);
    }

    private static void Read(long ts, long id, string message, string source, Dictionary<string, Session> sessions, List<Batch> batches,
        Dictionary<string, (int Sends, long Files, double Seconds, double? Slowest, long Failed)> sends)
    {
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
                EventId = id,
                Source = source,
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

    private static TransferBatch ToRecord(Batch b)
    {
        double? ips = b.ReceiveSeconds > 0 ? Math.Round(b.Images / b.ReceiveSeconds.Value, 1) : null;
        double? estMb = b.ReceiveSeconds > 0 && b.SizeMb is { } mb ? Math.Round(mb / b.ReceiveSeconds.Value, 1) : null;
        double? queue = b.BeginTs is { } beg ? Math.Max(0, (beg - b.Ts) / 1000.0) : null;
        double? integration = b.EndTs is { } end && b.ReceiveEndTs is { } rec ? Math.Max(0, (end - rec) / 1000.0) : null;
        return new TransferBatch(b.ReceiveEndTs ?? b.Ts, b.EndTs, b.EventId, b.Source, b.Aet, b.Modality, b.Accession, b.StudyUid, b.Images,
            b.ReceiveSeconds is { } rs ? Math.Round(rs, 1) : null, ips, b.SizeMb is { } s ? Math.Round(s, 1) : null, estMb,
            b.UploadSeconds, b.UploadMbit is { } u ? Math.Round(u, 1) : null, b.CompressSeconds, queue, integration, b.Status);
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
