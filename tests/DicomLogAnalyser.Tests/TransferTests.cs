using DicomLogAnalyser.Core.Transfer;

namespace DicomLogAnalyser.Tests;

/// <summary>Receiving, upload and send speeds from the synthetic B3D Gateway exam log.</summary>
public class TransferTests
{
    private static TransferReport Analyse(int? hours = null)
    {
        using var f = new IndexFixture();
        var target = Path.Combine(f.LogDir, "Gateway-b3dweb-exam.log");
        File.Copy(IndexFixture.Fixture("exam/Gateway-b3dweb-exam.log"), target);
        File.SetLastWriteTimeUtc(target, DateTime.UtcNow);
        f.Scan(f.AddSource("Europe/Lisbon"));
        return new TransferAnalysis(f.Db).Analyse(null, hours);
    }

    [Fact]
    public void Measures_receiving_upload_and_integration_per_batch()
    {
        var r = Analyse();
        Assert.Equal(3, r.Batches);
        Assert.False(r.Truncated);

        // 987 images received in 45.98 s, uploaded as 517 MB in 57 s at 72.47 Mbit/s; upload finished 79 s after the last image.
        var first = Assert.Single(r.Recent, b => b.Images == 987);
        Assert.Equal(("TESTMOD01", "CT", "SYNA0002REP"), (first.CallingAe, first.Modality, first.Accession));
        Assert.Equal(46.0, first.ReceiveSeconds);
        Assert.Equal(21.5, first.ImagesPerSecond);
        Assert.Equal(517, first.SizeMb);
        Assert.Equal(11.2, first.EstimatedReceiveMbPerSecond);
        Assert.Equal((57.0, 72.5, 4.0), (first.UploadSeconds, first.UploadMbitPerSecond, first.CompressSeconds));
        Assert.Equal(0, first.QueueSeconds);
        Assert.Equal(79, first.IntegrationSeconds);
        Assert.Equal("uploaded", first.UploadStatus);

        // A later batch of new images for the same study (24 images, received in 2.1 s) is measured on its own.
        var update = Assert.Single(r.Recent, b => b.Images == 24);
        Assert.Equal((2.1, 11.4, 60.0), (update.ReceiveSeconds, update.ImagesPerSecond, update.IntegrationSeconds));
        Assert.Equal(r.Recent.Max(b => b.ReceivedTs), r.Recent[0].ReceivedTs);   // newest first
    }

    [Fact]
    public void Summarises_per_modality_and_per_destination()
    {
        var r = Analyse();
        var mod = Assert.Single(r.Modalities);
        Assert.Equal("TESTMOD01", mod.CallingAe);
        Assert.Equal(["CT", "SR"], mod.Modalities);
        Assert.Equal((3, 1316L), (mod.Batches, mod.Images));
        Assert.Equal(61.9, mod.ReceiveSeconds);                       // 45.98 + 13.81 + 2.10
        Assert.Equal(21.3, mod.ImagesPerSecond);                       // 1316 / 61.89
        Assert.Equal(11.4, mod.SlowestImagesPerSecond);
        Assert.Equal(580, mod.UploadMb);
        Assert.Equal(66.3, mod.UploadMbitPerSecond);                   // 580 MB * 8 / 70 s
        Assert.Equal(30, mod.SlowestUploadMbitPerSecond);
        Assert.Equal((66.0, 79.0), (mod.AverageIntegrationSeconds, mod.LongestIntegrationSeconds));
        Assert.Equal((0, 0), (mod.UploadsFailed, mod.UploadsPending));

        var dest = Assert.Single(r.Destinations);
        Assert.Equal(("TESTCACHE", 1, 5425L, 0L), (dest.DestinationAe, dest.Sends, dest.Files, dest.FailedFiles));
        Assert.Equal(39.7, dest.FilesPerSecond);
    }

    [Fact]
    public void The_period_ends_at_the_newest_transfer_line()
    {
        // The fixture's transfer lines end at 08:41: the last hour holds the three upload batches (08:13 to 08:41) but not
        // the C-STORE send of 03:09.
        var r = Analyse(hours: 1);
        Assert.Equal(3, r.Batches);
        Assert.Empty(r.Destinations);
        Assert.Single(Analyse().Destinations);
        using var empty = new IndexFixture();
        Assert.Empty(new TransferAnalysis(empty.Db).Analyse(null, null).Recent);
    }

    [Fact]
    public void Compares_uploads_with_the_link_and_by_hour()
    {
        using var f = new IndexFixture();
        var target = Path.Combine(f.LogDir, "Gateway-b3dweb-exam.log");
        File.Copy(IndexFixture.Fixture("exam/Gateway-b3dweb-exam.log"), target);
        File.SetLastWriteTimeUtc(target, DateTime.UtcNow);
        var source = f.AddSource("Europe/Lisbon");
        f.Scan(source);
        var analysis = new TransferAnalysis(f.Db);

        // Default link: 100 Mbps. Uploads at 72.47, 45.10 and 30.00 Mbit/s use 72, 45 and 30 % of it.
        var r = analysis.Analyse(null, null);
        Assert.Equal((100, 30), (r.DefaultLinkMbps, r.LowLinkUsePercent));
        var gw = Assert.Single(r.Gateways);
        Assert.Equal((100, false, 3, 66.3, 66.0, 0), (gw.LinkMbps, gw.LinkSet, gw.Uploads, gw.UploadMbitPerSecond, gw.LinkUsePercent, gw.LowUploads));
        Assert.Equal(72.0, r.Recent.Single(b => b.Images == 987).LinkUsePercent);

        // All three uploads ended between 08:00 and 08:59 in Lisbon.
        var eight = r.Hours[8];
        Assert.Equal((3, 66.3, 49.0), (eight.Uploads, eight.UploadMbitPerSecond, eight.LinkUsePercent));
        Assert.Equal(3, r.Hours.Sum(h => h.Uploads));

        // The 517 MB upload ran from 08:14:29 to 08:15:26: its 31 seconds in the 08:14 minute average 37.4 Mbit/s.
        Assert.NotNull(r.Combined);
        Assert.Equal((37.4, 1, 100), (r.Combined.PeakMbitPerSecond, r.Combined.MostUploadsAtOnce, r.Combined.TotalLinkMbps));
        Assert.Equal(new DateTimeOffset(2026, 11, 4, 8, 14, 0, TimeSpan.Zero).ToUnixTimeMilliseconds(), r.Combined.PeakTs);

        // A 200 Mbps link: the two slower uploads now use less than 30 %.
        new UploadLinks(f.Db).Set(source.Id, "", 200);
        gw = Assert.Single(analysis.Analyse(null, null).Gateways);
        Assert.Equal((200, true, 2, 33.0), (gw.LinkMbps, gw.LinkSet, gw.LowUploads, gw.LinkUsePercent));
        new UploadLinks(f.Db).Set(source.Id, "", null);
        Assert.False(Assert.Single(analysis.Analyse(null, null).Gateways).LinkSet);
        Assert.Throws<ArgumentOutOfRangeException>(() => new UploadLinks(f.Db).Set(source.Id, "", 0));
    }

    [Fact]
    public void Adds_up_the_uploads_of_all_gateways_running_at_the_same_time()
    {
        using var f = new IndexFixture();
        // Two gateways (audit subfolders) each upload 375 MB in 60 s (50 Mbit/s), at exactly the same time.
        foreach (var (gw, n) in new[] { ("A", 1), ("B", 2) })
        {
            var dir = Path.Combine(f.LogDir, "Gateway", gw);
            Directory.CreateDirectory(dir);
            var st = "2.25.88000" + n.ToString(System.Globalization.CultureInfo.InvariantCulture);
            File.WriteAllText(Path.Combine(dir, "B3DWEB20261215.log"), string.Join("\r\n",
                $"INF 2026.12.15 10:00:30 SPS - Receiving (1) ... PID SYNPID{n}, ANR SYNACC{n}, StDate 2026.12.15 10:00:00, Mod CT, TESTCT{n} 192.0.2.{n}:5000 -> GATEWAYAE 192.0.2.100:104, #Ser 1, #Img 600, #D Img 600, Elapsed Time 30,00s, StUID {st}, SeUID {st}.1, 15/12/2026 10:00:00 - 15/12/2026 10:00:30, AIT 41ms",
                $"INF 2026.12.15 10:00:30 SPS - Adding upload job TESTCT{n} {st} SYNACC{n} dicom to be uploaded 600 skipped 0",
                $"INF 2026.12.15 10:01:00 DUP - Beg upload (0600) SYNACC{n} SYNTHETIC^PATIENT CT Example Site Test^Exam (Adult) {st}  ... IsLAN:False HttpClient ",
                $"INF 2026.12.15 10:02:00 UIH - End upload (0600) SYNACC{n} SYNTHETIC^PATIENT CT Example Site Test^Exam (Adult) {st}  successfully uploaded. (fSize 375MB cTime 0000s ComLev NoCompression uTime 0060s uSpeed 50,00 Mb/s upload 1)") + "\r\n");
        }

        var source = f.AddSource("UTC");
        f.Scan(source);
        new UploadLinks(f.Db).Set(source.Id, "Gateway/B", 200);
        var r = new TransferAnalysis(f.Db).Analyse(null, null);
        Assert.Equal(["Test source: Gateway/A", "Test source: Gateway/B"], r.Gateways.Select(g => g.Gateway));
        Assert.Equal((50.0, 25.0), (r.Gateways[0].LinkUsePercent, r.Gateways[1].LinkUsePercent));
        Assert.Equal(1, r.Gateways[1].LowUploads);
        Assert.Equal((100.0, 2, 2, 300), (r.Combined!.PeakMbitPerSecond, r.Combined.PeakUploadsAtOnce, r.Combined.MostUploadsAtOnce, r.Combined.TotalLinkMbps));
        Assert.Equal(new DateTimeOffset(2026, 12, 15, 10, 1, 0, TimeSpan.Zero).ToUnixTimeMilliseconds(), r.Combined.PeakTs);
        Assert.Equal(10, r.Hours.Single(h => h.Uploads > 0).Hour);
    }
}
