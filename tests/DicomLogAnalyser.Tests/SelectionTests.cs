using DicomLogAnalyser.Core.Indexing;
using DicomLogAnalyser.Core.Sources;

namespace DicomLogAnalyser.Tests;

/// <summary>
/// By default the newest file of each active log is analysed (chosen again at every start, followed when a log rolls
/// over); users may add older files within 5 calendar days per folder; bundles are not limited.
/// </summary>
public class SelectionTests
{
    private static readonly TimeZoneInfo Lisbon = TimeZoneInfo.FindSystemTimeZoneById("Europe/Lisbon");

    private static CandidateFile F(string name, int day) => new(name, 1, new DateTimeOffset(2026, 11, day, 12, 0, 0, TimeSpan.Zero), new DateOnly(2026, 11, day));

    /// <summary>Writes one log file per day, 1 to <paramref name="days"/> November 2026, with that day as modification date.</summary>
    private static void WriteDailyFiles(string dir, int days)
    {
        for (var d = 1; d <= days; d++)
        {
            var path = Path.Combine(dir, $"gateway-{d:00}.log");
            File.WriteAllText(path, $"INF 2026.11.{d:00} 10:00:00 SPS - day {d}\n");
            File.SetLastWriteTimeUtc(path, new DateTime(2026, 11, d, 12, 0, 0, DateTimeKind.Utc));
        }
    }

    [Fact]
    public void Default_choice_is_the_newest_file_of_each_log()
    {
        var files = Enumerable.Range(1, 8).Select(d => F($"gateway-{d:00}.log", d)).ToList();
        Assert.Equal(["gateway-08.log"], FileSelection.Default(files));
        Assert.Equal(5, FileSelection.SpanDays(files.Where(f => f.RelPath is "gateway-04.log" or "gateway-08.log")));
        Assert.Empty(FileSelection.Default([]));
    }

    [Theory]
    [InlineData("Gateway/0/B3DWEB20261213.log", "Gateway/0|bdweb.log")]
    [InlineData("Gateway/0/B3DWEB20261212.log", "Gateway/0|bdweb.log")]
    [InlineData("IIS/B3DWEB20261213_2.log", "IIS|bdweb.log")]
    [InlineData("app.log.1", "|app.log")]
    [InlineData("app.log.2.gz", "|app.log")]
    [InlineData("VIDAcare.Connector.log", "|vidacareconnector.log")]
    public void Files_of_one_log_share_a_stream(string path, string key) => Assert.Equal(key, FileSelection.StreamKey(path));

    [Fact]
    public void Default_choice_covers_every_active_subfolder_of_an_audit_folder()
    {
        static CandidateFile A(string path, int month, int day, int hour = 12) =>
            new(path, 1, new DateTimeOffset(2026, month, day, hour, 0, 0, TimeSpan.Zero), new DateOnly(2026, month, day));
        var files = new List<CandidateFile>
        {
            A("Gateway/0/B3DWEB20261213.log", 12, 13), A("Gateway/0/B3DWEB20261212.log", 12, 12),
            A("Gateway/Litoral/B3DWEB20261213.log", 12, 13, 5),
            A("Gateway/AWS/B3DWEB20260426.log", 4, 26),          // a gateway that no longer runs
            A("IIS/B3DWEB20261213_1.log", 12, 13, 9), A("IIS/B3DWEB20261213_2.log", 12, 13, 15),
            A("msi/B3DWEB20261212.log", 12, 12),                 // still within 5 days of the newest file
            A("VOL/B3DWEB20261213.log", 12, 13),
            A("Updater/B3DWEB20261119.log", 11, 19),             // silent for more than 5 days
        };
        Assert.Equal(["Gateway/0/B3DWEB20261213.log", "Gateway/Litoral/B3DWEB20261213.log", "IIS/B3DWEB20261213_2.log", "VOL/B3DWEB20261213.log", "msi/B3DWEB20261212.log"],
            FileSelection.Default(files));

        // While running: the log rolls over to a new file, which is followed; older choices outside 5 days are dropped.
        files.Add(A("Gateway/0/B3DWEB20261214.log", 12, 14));
        var followed = FileSelection.Follow(["Gateway/0/B3DWEB20261212.log", "Gateway/0/B3DWEB20261213.log"], files);
        Assert.Contains("Gateway/0/B3DWEB20261214.log", followed);
        Assert.Contains("Gateway/0/B3DWEB20261212.log", followed);
        files.Add(A("Gateway/0/B3DWEB20261218.log", 12, 18));
        Assert.DoesNotContain("Gateway/0/B3DWEB20261212.log", FileSelection.Follow(followed, files));
    }

    [Fact]
    public void Validation_enforces_the_limit_and_known_files()
    {
        var files = Enumerable.Range(1, 8).Select(d => F($"f{d}", d)).ToList();
        Assert.Null(FileSelection.Validate(["f2", "f6"], files));
        Assert.Contains("6 calendar days", FileSelection.Validate(["f2", "f7"], files), StringComparison.Ordinal);
        Assert.NotNull(FileSelection.Validate([], files));
        Assert.NotNull(FileSelection.Validate(null, files));
        Assert.NotNull(FileSelection.Validate(["missing.log"], files));
    }

    [Fact]
    public void Calendar_days_are_counted_in_the_source_time_zone()
    {
        using var t = new TempDir();
        var path = Path.Combine(t.Path, "a.log");
        File.WriteAllText(path, "x");
        // 23:30 UTC on 31 October is 23:30 in Lisbon (winter) but already 1 November in Tokyo.
        File.SetLastWriteTimeUtc(path, new DateTime(2026, 10, 31, 23, 30, 0, DateTimeKind.Utc));
        Assert.Equal(new DateOnly(2026, 10, 31), FileSelection.Candidate(t.Path, new FileInfo(path), Lisbon).ModifiedDate);
        Assert.Equal(new DateOnly(2026, 11, 1), FileSelection.Candidate(t.Path, new FileInfo(path), TimeZoneInfo.FindSystemTimeZoneById("Asia/Tokyo")).ModifiedDate);
    }

    [Fact]
    public void Folder_scan_analyses_the_newest_file_and_saves_the_choice()
    {
        using var f = new IndexFixture();
        WriteDailyFiles(f.LogDir, 8);
        var s = f.AddSource("Europe/Lisbon");
        var summary = f.Scan(s);
        Assert.Equal(1, f.Count());
        Assert.Equal(1, f.Count("message='day 8'"));
        Assert.Equal(7, summary.FilesNotSelected);
        var saved = f.Sources.Get(s.Id)!;
        Assert.Equal(["gateway-08.log"], saved.SelectedFiles!);
        Assert.Equal(7, saved.UnselectedFiles);
        Assert.Equal(0, saved.NewFiles);
    }

    [Fact]
    public void Rollover_is_followed_and_a_restart_returns_to_the_newest_file()
    {
        using var f = new IndexFixture();
        WriteDailyFiles(f.LogDir, 3);
        var s = f.AddSource("Europe/Lisbon");
        f.Scan(s);
        f.Sources.SetSelection(s.Id, ["gateway-01.log", "gateway-03.log"]);  // the user adds an older day
        f.Scan(s);
        Assert.Equal(2, f.Count());

        // The service starts a new file: it is analysed without any action, and the added older day stays.
        var next = Path.Combine(f.LogDir, "gateway-04.log");
        File.WriteAllText(next, "INF 2026.11.04 10:00:00 SPS - day 4\n");
        File.SetLastWriteTimeUtc(next, new DateTime(2026, 11, 4, 12, 0, 0, DateTimeKind.Utc));
        f.Scan(s);
        Assert.Equal(["gateway-01.log", "gateway-03.log", "gateway-04.log"], f.Sources.Get(s.Id)!.SelectedFiles!);
        Assert.Equal(1, f.Count("message='day 4'"));

        // Start of the analyser: back to the newest file only.
        f.Sources.ClearSelection(s.Id);
        f.Scan(s);
        Assert.Equal(["gateway-04.log"], f.Sources.Get(s.Id)!.SelectedFiles!);
        Assert.Equal(1, f.Count());
    }

    [Fact]
    public void Unticking_a_file_removes_its_events_and_new_files_wait_for_a_choice()
    {
        using var f = new IndexFixture();
        WriteDailyFiles(f.LogDir, 5);
        var s = f.AddSource("Europe/Lisbon");
        f.Scan(s);
        Assert.Equal(1, f.Count()); // the newest file

        f.Sources.SetSelection(s.Id, ["gateway-04.log", "gateway-05.log"]);
        f.Scan(s);
        Assert.Equal(2, f.Count());
        Assert.Equal(2L, Scalar(f, "SELECT count(*) FROM files"));

        // An unticked file that was in the folder when the choice was made is not "new".
        Assert.Equal(0, f.Scan(s).FilesNew);

        // An older file appearing after the choice (for example copied in) is reported as new and not analysed.
        var older = Path.Combine(f.LogDir, "gateway-00.log");
        File.WriteAllText(older, "INF 2026.10.31 10:00:00 SPS - copied in\n");
        File.SetLastWriteTimeUtc(older, new DateTime(2026, 10, 31, 12, 0, 0, DateTimeKind.Utc));
        var summary = f.Scan(s);
        Assert.Equal(2, f.Count());
        Assert.Equal(1, summary.FilesNew);
        Assert.Contains(f.Search.Search(new SearchRequest { Text = "x" }).CoverageNotes, n => n.Contains("new file(s) that are not chosen", StringComparison.Ordinal));
    }

    [Fact]
    public void Rotation_keeps_the_chosen_name_and_the_renamed_content()
    {
        using var f = new IndexFixture();
        var log = Path.Combine(f.LogDir, "app.log");
        File.WriteAllText(log, "INF 2026.11.03 10:00:00 SPS - before rotation\nINF 2026.11.03 10:00:01 SPS - second\n");
        var s = f.AddSource("Europe/Lisbon");
        f.Scan(s);
        File.Move(log, Path.Combine(f.LogDir, "app.log.1"));
        File.WriteAllText(log, "INF 2026.11.03 11:00:00 SPS - after rotation\n");
        f.Scan(s);
        Assert.Equal(3, f.Count());
        Assert.Equal(["app.log", "app.log.1"], f.Sources.Get(s.Id)!.SelectedFiles!.ToArray());
    }

    [Fact]
    public void Bundles_are_indexed_completely()
    {
        using var f = new IndexFixture();
        WriteDailyFiles(f.LogDir, 8);
        var id = f.Sources.Add(new SourceDefinition { Label = "Bundle", Kind = SourceKinds.Bundle, Path = f.LogDir, TimeZone = "Europe/Lisbon" });
        var summary = f.Ingestor.Scan(f.Sources.Get(id)!, null, CancellationToken.None);
        Assert.Equal(8, f.Count());
        Assert.Equal(0, summary.FilesNotSelected);
        Assert.Null(f.Sources.Get(id)!.SelectedFiles);
    }

    [Fact]
    public void Index_from_the_previous_version_is_upgraded()
    {
        using var t = new TempDir();
        var file = Path.Combine(t.Path, "index.db");
        var db = new IndexDatabase(file);
        db.Initialise();
        using (var c = db.Open())
        {
            IndexDatabase.Exec(c, "ALTER TABLE sources DROP COLUMN selected_files; ALTER TABLE sources DROP COLUMN selection_utc; ALTER TABLE sources DROP COLUMN selection_seen; " +
                "ALTER TABLE sources DROP COLUMN unselected_files; ALTER TABLE sources DROP COLUMN new_files; PRAGMA user_version=1;");
        }

        db.Initialise();
        var repo = new SourceRepository(db, TimeProvider.System);
        var id = repo.Add(new SourceDefinition { Label = "x", Kind = SourceKinds.Folder, Path = t.Path });
        repo.SetSelection(id, ["a.log"]);
        Assert.Equal(["a.log"], repo.Get(id)!.SelectedFiles!.ToArray());
        using var check = db.Open();
        Assert.Equal(IndexDatabase.SchemaVersion, IndexDatabase.Scalar<long>(check, "PRAGMA user_version"));
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
    }

    private static long Scalar(IndexFixture f, string sql)
    {
        using var c = f.Db.Open();
        return IndexDatabase.Scalar<long>(c, sql);
    }
}
