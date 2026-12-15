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
}
