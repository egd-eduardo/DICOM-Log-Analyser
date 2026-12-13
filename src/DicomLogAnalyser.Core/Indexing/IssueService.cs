using System.Globalization;

namespace DicomLogAnalyser.Core.Indexing;

/// <summary>A recognised kind of problem: the wording that reveals it in any log, and what it usually means.</summary>
public sealed record IssueRule(string Id, string Title, string Severity, IReadOnlyList<string> Phrases, string Meaning, string WhatToCheck);

/// <summary>Where a known issue was found in the indexed logs.</summary>
public sealed record IssueFinding(
    string Id,
    string Title,
    string Severity,
    string Meaning,
    string WhatToCheck,
    long Count,
    long Errors,
    long FirstTs,
    long LastTs,
    bool Ongoing,
    long? AverageIntervalSeconds,
    long LatestEventId,
    IReadOnlyList<string> Where);

public sealed record IssueReport(IReadOnlyList<IssueFinding> Findings, long? NewestTs, double Seconds, IReadOnlyList<IssueCheck> Checked);

/// <summary>One entry of the catalogue, for the "what is checked" list.</summary>
public sealed record IssueCheck(string Id, string Title, string Severity);

/// <summary>
/// Known issues: problems recognised by their wording wherever they appear (message, stack trace or category), such as a
/// TLS certificate that is not trusted or has expired, refused connections or a full disk. Each event counts for the
/// first matching issue in catalogue order only, so a certificate failure reported as "the underlying connection was
/// closed: could not establish trust relationship" is a trust problem, not a dropped connection. Phrases are matched
/// as substrings ignoring case and accents, through the full-text index.
/// </summary>
public sealed class IssueService(IndexDatabase db)
{
    /// <summary>
    /// How close to the end of a log file (its newest indexed event) the issue's last occurrence in that file must be for
    /// the issue to count as still occurring.
    /// </summary>
    public static readonly TimeSpan OngoingWindow = TimeSpan.FromMinutes(30);

    public static readonly IReadOnlyList<IssueRule> Catalogue =
    [
        new("cert-expired", "Certificate expired or not valid yet", "critical",
            ["certificate has expired", "certificate expired", "expired certificate", "CERT_DATE_INVALID", "NotTimeValid", "certificate is not yet valid", "certificate is not valid yet", "CertificateExpired", "certificate will expire", "certificate expires"],
            "A TLS certificate is outside its validity dates (or about to be), so secure connections that use it fail or will fail.",
            "Check the validity dates of the certificate of the server named in the event (open its address in a browser, or the certificate store of the computer that presents it) and renew it. Also check the clock of both computers."),
        new("tls-trust", "SSL/TLS certificate not trusted", "critical",
            ["Could not establish trust relationship for the SSL/TLS secure channel", "The remote certificate is invalid", "RemoteCertificateChainErrors", "RemoteCertificateNameMismatch", "certificate verify failed", "unable to get local issuer certificate", "self signed certificate", "self-signed certificate", "PKIX path building failed", "untrusted root"],
            "A secure (HTTPS/TLS) connection was refused because this computer does not trust the other side's certificate: unknown or missing issuing authority, a host name that does not match, or an expired certificate.",
            "From the computer that writes this log, open the target address in a browser and view the certificate: issuer, host name and validity dates. Install the issuing root and intermediate certificates in the Local Computer store (Trusted Root / Intermediate Certification Authorities), or replace the server certificate. Recurring every few minutes usually means a scheduled call that keeps failing."),
        new("tls-handshake", "SSL/TLS handshake or protocol failure", "high",
            ["Could not create SSL/TLS secure channel", "Authentication failed because the remote party has closed the transport stream", "do not possess a common algorithm", "SSL handshake failed", "handshake failure", "The handshake failed", "SEC_E_", "SSL routines"],
            "The two sides could not agree on a secure connection: TLS versions or cipher suites do not match, or the other side closed the connection during the handshake.",
            "Compare the TLS versions enabled on both computers (for example TLS 1.2 on older Windows Server and .NET Framework applications) and the certificate's key type. A recent hardening change on either side is a common cause."),
        new("conn-refused", "Connection refused or host not reachable", "high",
            ["actively refused", "Connection refused", "No such host is known", "The remote name could not be resolved", "host is unreachable", "network is unreachable", "No route to host", "Name or service not known"],
            "A service could not reach another computer: nothing is listening on that port, a firewall blocks it, or the host name does not resolve.",
            "Check that the target service is running and listening on the expected port, the firewall rules between the two computers, and DNS for the host name."),
        new("disk-full", "Disk full", "critical",
            ["There is not enough space on the disk", "No space left on device", "disk is full", "disk full", "insufficient disk space"],
            "A disk used by the service is full, so files (images, temporary files, logs) cannot be written.",
            "Free space on the disk named in the event, and check retention or clean-up jobs on that volume."),
        new("out-of-memory", "Out of memory", "high",
            ["OutOfMemoryException", "Out of memory", "Insufficient memory", "not enough memory"],
            "A process ran out of memory, so the operation failed and the service may have become unstable.",
            "Check the memory use of the service and of the server around the time shown; restart the service if it does not recover."),
        new("db-error", "Database connection or deadlock", "high",
            ["deadlock", "Cannot open database", "Login failed for user", "error occurred while establishing a connection to SQL Server", "Timeout expired.  The timeout period elapsed"],
            "The service could not use its database: the database server is unreachable, the login was refused, or queries blocked each other.",
            "Check that the database server is running and reachable, the service account's login, and long-running or blocking queries at that time."),
        new("auth-refused", "Access or authentication refused", "medium",
            ["(401) Unauthorized", "401 Unauthorized", "(403) Forbidden", "Access is denied", "Access denied", "authentication failed", "Invalid credentials", "invalid username or password"],
            "A request or file access was refused: wrong or expired credentials, missing permissions, or a changed account.",
            "Check the account the service runs as, its password or token, and its permissions on the target system or folder."),
        new("dicom-rejected", "DICOM association rejected or aborted", "high",
            ["A-ASSOCIATE-RJ", "Association rejected", "association rejected", "A-ABORT", "Association aborted", "association aborted", "AE title not recognized", "AE title not recognised", "called AE title"],
            "A DICOM peer refused or aborted the connection, often because an AE title, address or port is not configured on the other side.",
            "Compare the calling and called AE titles, IP address and port in the event with the configuration of both DICOM nodes."),
        new("b3d-msi-not-ready", "B3D MSI service not ready", "high",
            ["MSI not ready", "MSI could not load data", "WaitForStateSessionCreated failed"],
            "The B3D viewer could not use its MSI (server-side rendering) service: sessions time out and studies do not load in the viewer.",
            "Check that the MSI service is running on the B3D server and look at the MSI log of the same time; certificate or TLS failures in the MSI log are a common cause."),
        new("b3d-image-mismatch", "B3D image count differs between disk and database", "medium",
            ["Number of images on disk are different", "different from image in disk"],
            "For some studies the number of images stored on disk differs from the database, so clean-up or synchronisation skips them.",
            "List the StudyDBIDs in the events and check those studies in the B3D administration tools before any manual deletion."),
        new("timeout", "Operation timed out", "medium",
            ["timed out", "The operation has timed out", "Timeout expired", "reached timeout"],
            "An operation waited too long for another service, a database or the network and gave up.",
            "Look at what the other side was doing at that time (load, network, restarts). Timeouts that recur at a fixed interval usually point to a scheduled task."),
        new("conn-dropped", "Connection closed or reset", "medium",
            ["The underlying connection was closed", "An existing connection was forcibly closed", "Connection reset", "Unable to read data from the transport connection", "connection was aborted"],
            "An established connection ended unexpectedly: the other side restarted, a firewall or proxy cut it, or the network dropped.",
            "Check whether the other service restarted at that time, and idle or session timeouts on firewalls and proxies between the two computers."),
    ];

    private static readonly IReadOnlyList<IssueCheck> Checks = Catalogue.Select(r => new IssueCheck(r.Id, r.Title, r.Severity)).ToList();

    private readonly Lock _lock = new();
    private (long Version, IssueReport Value)? _cache;

    public static IssueRule? Find(string? id) => Catalogue.FirstOrDefault(r => string.Equals(r.Id, id, StringComparison.Ordinal));

    /// <summary>
    /// The full-text expression selecting the events of one issue: any of its phrases, and none of the phrases of the
    /// issues before it in the catalogue.
    /// </summary>
    public static string MatchExpression(IssueRule rule)
    {
        ArgumentNullException.ThrowIfNull(rule);
        static string Any(IEnumerable<string> phrases) => "(" + string.Join(" OR ", phrases.Select(p => "\"" + p.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"")) + ")";
        var earlier = Catalogue.TakeWhile(r => !ReferenceEquals(r, rule) && r.Id != rule.Id).SelectMany(r => r.Phrases).ToList();
        return earlier.Count == 0 ? Any(rule.Phrases) : Any(rule.Phrases) + " NOT " + Any(earlier);
    }

    public IssueReport Build()
    {
        var version = db.DataVersion;
        lock (_lock)
        {
            if (_cache is { } cached && cached.Version == version) return cached.Value;
        }

        var value = Compute();
        lock (_lock) _cache = (version, value);
        return value;
    }

    private IssueReport Compute()
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        using var c = db.Open();
        using var snapshot = ReadSnapshot.Begin(c);
        long? newest;
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = "SELECT max(sort_ts) FROM events";
            var v = cmd.ExecuteScalar();
            newest = v is long l ? l : null;
        }

        var findings = new List<IssueFinding>();
        if (newest is null) return new IssueReport(findings, null, clock.Elapsed.TotalSeconds, Checks);
        foreach (var rule in Catalogue)
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText = """
                SELECT count(*), ifnull(sum(e.level >= 5), 0), min(e.sort_ts), max(e.sort_ts), max(e.id)
                FROM events e WHERE e.id IN (SELECT rowid FROM events_fts WHERE events_fts MATCH $m)
                """;
            cmd.Parameters.AddWithValue("$m", MatchExpression(rule));
            long count, errors, first, last, latest;
            using (var r = cmd.ExecuteReader())
            {
                if (!r.Read() || r.GetInt64(0) == 0) continue;
                (count, errors, first, last, latest) = (r.GetInt64(0), r.GetInt64(1), r.GetInt64(2), r.GetInt64(3), r.GetInt64(4));
            }

            var where = new List<string>();
            using (var w = c.CreateCommand())
            {
                w.CommandText = """
                    SELECT s.label, f.rel_path, count(*) FROM events e JOIN files f ON f.id = e.file_id JOIN sources s ON s.id = e.source_id
                    WHERE e.id IN (SELECT rowid FROM events_fts WHERE events_fts MATCH $m)
                    GROUP BY s.label, f.rel_path ORDER BY count(*) DESC LIMIT 5
                    """;
                w.Parameters.AddWithValue("$m", MatchExpression(rule));
                using var r = w.ExecuteReader();
                while (r.Read()) where.Add(string.Create(CultureInfo.InvariantCulture, $"{r.GetString(0)}: {r.GetString(1)} ({r.GetInt64(2)})"));
            }

            // Still occurring when, in at least one log file, the last occurrence is near the end of that file.
            var ongoing = false;
            using (var e = c.CreateCommand())
            {
                e.CommandText = """
                    SELECT m.last_ts, (SELECT max(sort_ts) FROM events x WHERE x.file_id = m.file_id) FROM (
                        SELECT file_id, max(sort_ts) last_ts FROM events WHERE id IN (SELECT rowid FROM events_fts WHERE events_fts MATCH $m) GROUP BY file_id) m
                    """;
                e.Parameters.AddWithValue("$m", MatchExpression(rule));
                using var r = e.ExecuteReader();
                while (r.Read() && !ongoing) ongoing = r.GetInt64(1) - r.GetInt64(0) <= (long)OngoingWindow.TotalMilliseconds;
            }

            long? interval = count >= 3 && last > first ? (last - first) / (count - 1) / 1000 : null;
            findings.Add(new IssueFinding(rule.Id, rule.Title, rule.Severity, rule.Meaning, rule.WhatToCheck, count, errors, first, last, ongoing, interval, latest, where));
        }

        static int Rank(string s) => s switch { "critical" => 0, "high" => 1, _ => 2 };
        findings.Sort((a, b) => a.Ongoing != b.Ongoing ? (a.Ongoing ? -1 : 1) : Rank(a.Severity) != Rank(b.Severity) ? Rank(a.Severity) - Rank(b.Severity) : b.LastTs.CompareTo(a.LastTs));
        return new IssueReport(findings, newest, clock.Elapsed.TotalSeconds, Checks);
    }
}
