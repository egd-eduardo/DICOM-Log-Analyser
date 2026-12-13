using DicomLogAnalyser.Core.Indexing;

namespace DicomLogAnalyser.Tests;

/// <summary>Known issues recognised by their wording: certificates, TLS, connections, disks and B3D service problems.</summary>
public class IssueTests
{
    private static IndexFixture Indexed(params string[] lines)
    {
        var f = new IndexFixture();
        File.WriteAllText(Path.Combine(f.LogDir, "B3DWEB20261213.log"), string.Join("\r\n", lines) + "\r\n");
        f.Scan(f.AddSource("Europe/Lisbon"));
        return f;
    }

    [Fact]
    public void Finds_tls_trust_failures_with_their_interval_and_counts_each_line_once()
    {
        var lines = new List<string>();
        for (var i = 0; i < 6; i++)
        {
            lines.Add($"EXCEPTION 2026.12.13 15:{12 + 2 * i:00}:43 MSIServiceApp (a) Error! - ErrorMessage:The underlying connection was closed: Could not establish trust relationship for the SSL/TLS secure channel. - Source:System");
            lines.Add("   at B3Dnet.MSIServiceApp.Program.Main(String[] args)");
        }

        lines.Add("WARNING 2026.12.13 15:30:00 HttpDispatchServer read exception: The underlying connection was closed: An unexpected error occurred on a receive.");
        lines.Add("INF 2026.12.13 15:31:00 SPS - Study received from AE TESTMOD01 (192.0.2.10): Accession=SYNACC0001");
        using var f = Indexed([.. lines]);

        var report = new IssueService(f.Db).Build();
        var tls = Assert.Single(report.Findings, x => x.Id == "tls-trust");
        Assert.Equal((6, 6), (tls.Count, tls.Errors));
        Assert.Equal(120, tls.AverageIntervalSeconds);
        Assert.True(tls.Ongoing);                       // last at 15:22, the log ends at 15:31
        Assert.Contains(tls.Where, w => w.Contains("B3DWEB20261213.log (6)", StringComparison.Ordinal));
        Assert.Equal("critical", tls.Severity);

        // The closed connection without a trust problem is a separate issue; trust failures are not counted twice.
        var dropped = Assert.Single(report.Findings, x => x.Id == "conn-dropped");
        Assert.Equal(1, dropped.Count);
        Assert.Equal(2, report.Findings.Count);
        Assert.Equal("tls-trust", report.Findings[0].Id);  // ongoing and critical first

        // Search shows exactly the same events.
        Assert.Equal(6, f.Search.Search(new SearchRequest { Issue = "tls-trust" }).MatchCount);
        Assert.Equal(1, f.Search.Search(new SearchRequest { Issue = "conn-dropped" }).MatchCount);
    }

    [Theory]
    [InlineData("ERROR 2026.12.13 10:00:00 SCU - The remote certificate is invalid according to the validation procedure.", "tls-trust")]
    [InlineData("ERROR 2026.12.13 10:00:00 SCU - Certificate has expired (NotTimeValid) for host pacs.example", "cert-expired")]
    [InlineData("WARNING 2026.12.13 10:00:00 SCU - The certificate will expire in 7 days", "cert-expired")]
    [InlineData("ERROR 2026.12.13 10:00:00 SCU - The request was aborted: Could not create SSL/TLS secure channel.", "tls-handshake")]
    [InlineData("ERROR 2026.12.13 10:00:00 SCU - No connection could be made because the target machine actively refused it 192.0.2.5:104", "conn-refused")]
    [InlineData("ERROR 2026.12.13 10:00:00 SCU - There is not enough space on the disk.", "disk-full")]
    [InlineData("ERROR 2026.12.13 10:00:00 SCU - C-STORE to TESTPACS failed: A-ASSOCIATE-RJ called AE title not recognized", "dicom-rejected")]
    [InlineData("WARNING 2026.12.13 10:00:00 MCM - ProcessMessage Could not process message - MSI not ready - message skipped!", "b3d-msi-not-ready")]
    [InlineData("WARNING 2026.12.13 10:00:00 DSH - Could not delete study! Number of images on disk are different from the number of images in database.", "b3d-image-mismatch")]
    [InlineData("ERROR 2026.12.13 10:00:00 SCU - The operation has timed out", "timeout")]
    public void Recognises_each_kind_of_issue(string line, string expected)
    {
        using var f = Indexed(line);
        var finding = Assert.Single(new IssueService(f.Db).Build().Findings);
        Assert.Equal(expected, finding.Id);
    }

    [Fact]
    public void Ordinary_lines_raise_no_issue_and_an_old_issue_is_not_ongoing()
    {
        using var quiet = Indexed(
            "INF 2026.12.13 10:00:00 SPS - Study received from AE TESTMOD01 (192.0.2.10): Accession=SYNACC0001",
            "INF 2026.12.13 10:00:05 SCU - C-STORE to TESTPACS succeeded for Accession=SYNACC0001",
            "INF 2026.12.13 10:00:06 CVP - Added 1 volume(s) to core volumization queue. ActiveCount 7, Queued 1");
        Assert.Empty(new IssueService(quiet.Db).Build().Findings);

        using var old = Indexed(
            "ERROR 2026.12.13 08:00:00 SCU - There is not enough space on the disk.",
            "INF 2026.12.13 12:00:00 SPS - Study received from AE TESTMOD01 (192.0.2.10): Accession=SYNACC0002");
        Assert.False(Assert.Single(new IssueService(old.Db).Build().Findings).Ongoing);

        // Judged per file: a log that ends with the problem makes it current, even when another log goes on longer.
        using var two = new IndexFixture();
        File.WriteAllText(Path.Combine(two.LogDir, "msi.log"), "ERROR 2026.12.13 08:00:00 MSI - Could not establish trust relationship for the SSL/TLS secure channel.\n");
        File.WriteAllText(Path.Combine(two.LogDir, "iis.log"), "ERROR 2026.12.13 07:59:00 IIS - Could not establish trust relationship for the SSL/TLS secure channel.\nINF 2026.12.13 12:00:00 USR - later\n");
        two.Scan(two.AddSource("Europe/Lisbon"));
        Assert.True(Assert.Single(new IssueService(two.Db).Build().Findings).Ongoing);
    }

    [Fact]
    public void Catalogue_is_well_formed()
    {
        Assert.Equal(IssueService.Catalogue.Count, IssueService.Catalogue.Select(r => r.Id).Distinct().Count());
        Assert.All(IssueService.Catalogue, r =>
        {
            Assert.Contains(r.Severity, new[] { "critical", "high", "medium" });
            Assert.All(r.Phrases, p => Assert.True(p.Length >= 3 && !p.Contains('"', StringComparison.Ordinal)));
        });
        Assert.DoesNotContain(" NOT ", IssueService.MatchExpression(IssueService.Catalogue[0]), StringComparison.Ordinal);
        Assert.Contains(" NOT ", IssueService.MatchExpression(IssueService.Find("conn-dropped")!), StringComparison.Ordinal);
        Assert.Null(IssueService.Find("no-such-issue"));
    }
}
