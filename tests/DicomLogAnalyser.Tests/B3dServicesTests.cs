using DicomLogAnalyser.Core.Indexing;
using DicomLogAnalyser.Core.Model;
using DicomLogAnalyser.Core.Parsing;
using DicomLogAnalyser.Core.Sources;
using DicomLogAnalyser.Web;

namespace DicomLogAnalyser.Tests;

/// <summary>B3D services in one audit folder (Gateway, IIS, VOL, MSI) and the newest-file choice at every start.</summary>
public class B3dServicesTests
{
    private static readonly B3dWebGatewayFormat Format = new();

    [Theory]
    [InlineData("INF 2026.11.03 09:40:29 SPS - Study received", EventLevel.Info, "SPS", "Study received")]
    [InlineData("EXCEPTION 2026.12.13 15:12:43 MSIServiceApp (a) Error! - ErrorMessage:The underlying connection was closed - Source:System", EventLevel.Error, "MSIServiceApp (a) Error!", "ErrorMessage:The underlying connection was closed - Source:System")]
    [InlineData("EXCEPTION 2026.12.13 15:12:44 MSI - MSICommunicationManager::WaitForStateSessionCreated failed - reached timeout", EventLevel.Error, "MSI", "MSICommunicationManager::WaitForStateSessionCreated failed - reached timeout")]
    [InlineData("WARNING 2026.12.13 08:02:00 HttpDispatchServer read exception: The underlying connection was closed - x", EventLevel.Warning, B3dWebGatewayFormat.NoCategory, "HttpDispatchServer read exception: The underlying connection was closed - x")]
    [InlineData("WARNING 2026.12.13 00:00:08 current value: 4", EventLevel.Warning, B3dWebGatewayFormat.NoCategory, "current value: 4")]
    [InlineData("INF 2026.12.13 00:00:04 MPP - Association 12 OK for Volumizer: (3. Time(Sec):0.84) ", EventLevel.Info, "MPP", "Association 12 OK for Volumizer: (3. Time(Sec):0.84) ")]
    [InlineData("INF 2026.11.03 09:40:29 SPS -", EventLevel.Info, "SPS", "")]
    public void Reads_every_b3d_line_layout(string line, EventLevel level, string category, string message)
    {
        var h = Format.TryParseHeader(line);
        Assert.NotNull(h);
        Assert.Equal((level, category, message), (h.Level, h.Category, h.Message));
    }

    [Theory]
    [InlineData("   at B3Dnet.MSIServiceApp.Program.Main(String[] args)")]
    [InlineData("UNKNOWNLEVEL 2026.12.13 00:00:00 X - y")]
    [InlineData("INF 2026.13.40 00:00:00 SPS - invalid date")]
    [InlineData("2026-10-27 00:00:06.059 +00:00 [INF] DicomRouter.Dicom.RouterScp: Association accepted")]
    public void Other_lines_are_not_headers(string line) => Assert.Null(Format.TryParseHeader(line));

    [Theory]
    [InlineData("b3d-audit/IIS/B3DWEB20261213_2.log")]
    [InlineData("b3d-audit/VOL/B3DWEB20261213.log")]
    [InlineData("b3d-audit/msi/B3DWEB20261213_1.log")]
    public void Each_service_log_is_recognised(string fixture)
    {
        var lines = File.ReadLines(IndexFixture.Fixture(fixture)).Take(200);
        Assert.Equal(B3dWebGatewayFormat.FormatId, FormatRegistry.Detect(lines)?.Id);
    }

    [Fact]
    public void An_audit_folder_is_indexed_with_stack_traces_kept_with_their_lines()
    {
        using var f = new IndexFixture();
        foreach (var dir in new[] { "IIS", "VOL", "msi" })
        {
            Directory.CreateDirectory(Path.Combine(f.LogDir, dir));
            foreach (var file in Directory.GetFiles(IndexFixture.Fixture("b3d-audit/" + dir)))
            {
                var target = Path.Combine(f.LogDir, dir, Path.GetFileName(file));
                File.Copy(file, target);
                File.SetLastWriteTimeUtc(target, DateTime.UtcNow);
            }
        }

        var s = f.AddSource("Europe/Lisbon");
        var summary = f.Scan(s);
        Assert.Equal(0, summary.FilesUnrecognised);
        Assert.Equal(3, f.Sources.Get(s.Id)!.SelectedFiles!.Count);
        Assert.Equal(0, f.Count("kind=1"));                                   // nothing unparsed
        Assert.Equal(6, f.Count("category='MSIServiceApp (a) Error!' AND level=5 AND detail LIKE '%Program.Main%'"));
        Assert.Equal(1, f.Count("category='(none)' AND message LIKE 'HttpDispatchServer%' AND detail LIKE '%WaitOne%'"));
        Assert.Equal(1, f.Count("category='CVP' AND message LIKE 'Added 1 volume(s)%'"));
        Assert.Equal(7, f.Count("level=5"));
    }
}

/// <summary>At every start, each folder goes back to the newest file of every active log.</summary>
public sealed class StartupChoiceTests : IDisposable
{
    private readonly TempDir _temp = new();

    public void Dispose() => _temp.Dispose();

    private WebApplication Build() => AppHost.Build(new AppOptions { Mode = AppMode.Local, Port = 0, DataDirectory = _temp.Sub("data"), OpenBrowser = false, LiveIntervalSeconds = 0 },
        logging: l => l.ClearProviders());

    [Fact]
    public async Task A_restart_chooses_the_newest_file_again()
    {
        var logs = _temp.Sub("logs");
        for (var d = 1; d <= 3; d++)
        {
            var p = Path.Combine(logs, $"B3DWEB202611{d:00}.log");
            File.WriteAllText(p, $"INF 2026.11.{d:00} 10:00:00 SPS - day {d}\n");
            File.SetLastWriteTimeUtc(p, new DateTime(2026, 11, d, 12, 0, 0, DateTimeKind.Utc));
        }

        long id;
        var first = Build();
        await AppHost.StartAsync(first);
        try
        {
            var repo = first.Services.GetRequiredService<SourceRepository>();
            id = repo.Add(new SourceDefinition { Label = "Audit", Kind = SourceKinds.Folder, Path = logs, TimeZone = "Europe/Lisbon" });
            repo.SetSelection(id, ["B3DWEB20261101.log", "B3DWEB20261103.log"]);  // the user added an older day
        }
        finally
        {
            await first.StopAsync();
            await first.DisposeAsync();
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        }

        var second = Build();
        await AppHost.StartAsync(second);
        try
        {
            var coordinator = second.Services.GetRequiredService<ScanCoordinator>();
            for (var i = 0; i < 200 && (coordinator.Completed < 1 || coordinator.Status.Queued > 0); i++) await Task.Delay(25);
            var source = second.Services.GetRequiredService<SourceRepository>().Get(id)!;
            Assert.Equal(["B3DWEB20261103.log"], source.SelectedFiles!);
            Assert.Equal("ok", source.LastScanStatus);
        }
        finally
        {
            await second.StopAsync();
            await second.DisposeAsync();
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        }
    }
}
