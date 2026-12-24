using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Hosting.Internal;
using Microsoft.Extensions.Logging.Abstractions;
using Optimisarr.Api.Library;
using Optimisarr.Api.Queue;
using Optimisarr.Api.Replacement;
using Optimisarr.Core.Domain;
using Optimisarr.Core.Library;
using Optimisarr.Core.Queue;
using Optimisarr.Core.Tools;
using Optimisarr.Data;

namespace Optimisarr.Tests;

/// <summary>
/// The original may lose its place only once every subtitle taken out of the new video is safely in
/// a file. FFmpeg is stood in for by a function that writes the outputs its arguments name.
/// </summary>
public sealed class SubtitleFileReplacementTests : IDisposable
{
    private const string English = "1\n00:00:01,000 --> 00:00:02,000\nHello\n";
    private const string French = "1\n00:00:01,000 --> 00:00:02,000\nBonjour\n";

    private readonly SqliteConnection _connection = new("DataSource=:memory:;Foreign Keys=True");
    private readonly DbContextOptions<OptimisarrDbContext> _options;
    private readonly string _root = Directory.CreateTempSubdirectory("optimisarr-subtitles-").FullName;
    private readonly string _films;
    private readonly string _original;
    private readonly string _output;
    private readonly List<IReadOnlyList<string>> _runs = [];
    private TimeSpan _retryAfter = TimeSpan.FromHours(1);

    public SubtitleFileReplacementTests()
    {
        _connection.Open();
        _options = new DbContextOptionsBuilder<OptimisarrDbContext>().UseSqlite(_connection).Options;
        using var db = new OptimisarrDbContext(_options);
        db.Database.EnsureCreated();
        _films = Directory.CreateDirectory(Path.Combine(_root, "films")).FullName;
        Directory.CreateDirectory(Path.Combine(_root, "work"));
        _original = Path.Combine(_films, "Movie.avi");
        _output = Path.Combine(_root, "work", "Movie.mkv");
        File.WriteAllText(_original, "ORIGINAL");
        File.WriteAllText(_output, "NEW");
    }

    [Fact]
    public async Task Files_are_named_after_the_new_video_and_read_from_the_original_in_one_run()
    {
        var id = await SeedAsync();

        var result = await ReplaceAsync(id, English, French);

        Assert.Equal(ReplacementResultKind.Success, result.Kind);
        Assert.Equal(["Movie.en.srt", "Movie.fr.forced.srt", "Movie.mkv"], Library());
        Assert.Equal(English, Read("Movie.en.srt"));
        Assert.Equal(French, Read("Movie.fr.forced.srt"));
        var run = Assert.Single(_runs);
        Assert.Equal(_original, run[run.ToList().IndexOf("-i") + 1]);
    }

    [Fact]
    public async Task An_existing_file_is_never_overwritten_and_an_identical_one_is_reused()
    {
        File.WriteAllText(Path.Combine(_films, "Movie.en.srt"), "from Bazarr");
        File.WriteAllText(Path.Combine(_films, "Movie.fr.forced.srt"), French);
        var id = await SeedAsync();

        var result = await ReplaceAsync(id, English, French);
        Assert.Equal(["Movie.en.2.srt", "Movie.en.srt", "Movie.fr.forced.srt", "Movie.mkv"], Library());
        Assert.Equal("from Bazarr", Read("Movie.en.srt"));

        // The reused file was there first, so rolling back leaves it.
        Assert.Equal(ReplacementResultKind.Success, (await RollbackAsync(result.Replacement!.Id)).Kind);
        Assert.Equal(["Movie.avi", "Movie.en.srt", "Movie.fr.forced.srt"], Library());
    }

    [Fact]
    public async Task Two_tracks_with_one_name_get_two_files_even_when_their_text_is_the_same()
    {
        var id = await SeedAsync(new SubtitleFile(0, ".en", "srt", false), new SubtitleFile(1, ".en", "srt", false));

        Assert.Equal(ReplacementResultKind.Success, (await ReplaceAsync(id, English, English)).Kind);

        Assert.Equal(["Movie.en.2.srt", "Movie.en.srt", "Movie.mkv"], Library());
    }

    [Theory]
    [InlineData("", "it is empty")]
    [InlineData("garbage", "no readable subtitle lines")]
    [InlineData(null, "it is empty")]
    public async Task A_track_that_did_not_come_out_whole_stops_the_replacement(string? second, string reason)
    {
        var id = await SeedAsync();

        var result = await ReplaceAsync(id, English, second);

        await AssertNothingHappenedAsync(id, result, reason);
    }

    [Theory]
    [InlineData(1, "Conversion failed")]
    [InlineData(0, "File ended prematurely")]
    public async Task An_ffmpeg_failure_is_tried_again_later_and_ends_the_job_only_after_three_tries(int exitCode, string error)
    {
        var id = await SeedAsync();
        _retryAfter = TimeSpan.Zero;
        var writer = Writer((_, _) => (exitCode, error), English, French);

        for (var attempt = 1; attempt < 3; attempt++)
        {
            var failed = await ReplaceAutomaticallyAsync(id, writer);
            Assert.Equal(ReplacementResultKind.Failed, failed.Kind);
            Assert.False(failed.Permanent);
            Assert.Contains(error, failed.Message);
            Assert.Equal(["Movie.avi"], Library());
            Assert.Equal("NEW", File.ReadAllText(_output));
            await using var db = new OptimisarrDbContext(_options);
            Assert.Equal(JobStatus.ReadyToReplace, (await db.Jobs.AsNoTracking().SingleAsync()).Status);
        }

        await AssertNothingHappenedAsync(id, await ReplaceAutomaticallyAsync(id, writer), error);
        Assert.Equal(3, _runs.Count);
    }

    [Fact]
    public async Task A_failed_try_is_not_repeated_by_the_next_sweep_but_a_person_may_repeat_it()
    {
        var id = await SeedAsync();
        var fails = true;
        var writer = Writer((_, _) => fails ? (1, "Input/output error") : (0, null), English, French);

        await ReplaceAutomaticallyAsync(id, writer);
        Assert.Equal(ReplacementResultKind.Deferred, (await ReplaceAutomaticallyAsync(id, writer)).Kind);
        Assert.Single(_runs);

        fails = false;
        Assert.Equal(ReplacementResultKind.Success, (await ReplaceAsync(id, writer)).Kind);
    }

    [Fact]
    public async Task A_person_trying_again_and_again_never_loses_the_finished_encode()
    {
        var id = await SeedAsync();
        var writer = Writer((_, _) => (1, "Input/output error"), English, French);

        for (var attempt = 0; attempt < 4; attempt++) Assert.False((await ReplaceAsync(id, writer)).Permanent);

        await using var db = new OptimisarrDbContext(_options);
        Assert.Equal(JobStatus.ReadyToReplace, (await db.Jobs.AsNoTracking().SingleAsync()).Status);
    }

    [Fact]
    public async Task A_name_too_long_for_the_disk_is_refused_before_anything_is_read()
    {
        var id = await SeedAsync(new SubtitleFile(0, "." + new string('é', 124), "srt", false));

        var result = await ReplaceAsync(id, English);

        await AssertNothingHappenedAsync(id, result, "too long");
        Assert.Empty(_runs);
    }

    [Theory]
    [InlineData(ReplacementStatus.Replaced, true)]
    [InlineData(ReplacementStatus.Purged, true)]
    [InlineData(ReplacementStatus.RolledBack, false)]
    public async Task Rollback_keeps_a_file_another_replacement_relies_on(ReplacementStatus other, bool kept)
    {
        var id = await SeedAsync();
        var replaced = (await ReplaceAsync(id, English, French)).Replacement!;
        await using (var db = new OptimisarrDbContext(_options))
        {
            var second = Path.Combine(_films, "Movie.mp4");
            var media = new MediaFile
            {
                LibraryId = (await db.Libraries.SingleAsync()).Id, Path = second, RelativePath = "Movie.mp4", SizeBytes = 3, Status = MediaFileStatus.Probed,
            };
            var job = new Job { MediaFile = media, Status = JobStatus.Completed };
            db.Jobs.Add(job);
            await db.SaveChangesAsync();
            db.Replacements.Add(new Replacement
            {
                JobId = job.Id, MediaFileId = media.Id, OriginalPath = second, FinalPath = second,
                QuarantinePath = Path.Combine(_root, "trash", "Movie.mp4"), Status = other,
                SubtitleFilesJson = JsonSerializer.Serialize(new[] { new WrittenSubtitle(Path.Combine(_films, "Movie.en.srt"), Path.Combine(_films, ".x.partial"), "", Created: false) }),
            });
            await db.SaveChangesAsync();
        }

        Assert.Equal(ReplacementResultKind.Success, (await RollbackAsync(replaced.Id)).Kind);

        Assert.Equal(kept ? ["Movie.avi", "Movie.en.srt"] : ["Movie.avi"], Library());
    }

    [Fact]
    public async Task A_name_taken_at_the_last_moment_stops_the_replacement_and_keeps_that_file()
    {
        var id = await SeedAsync();
        var newcomer = Path.Combine(_films, "Movie.fr.forced.srt");
        await using var db = new OptimisarrDbContext(_options);
        db.SavedChanges += (_, _) =>
        {
            // The record of what is about to be placed has just been saved.
            if (_runs.Count == 1 && !File.Exists(newcomer)) File.WriteAllText(newcomer, French);
        };

        var result = await Service(db, Writer(null, English, French)).ReplaceAsync(id, default);

        Assert.Equal(ReplacementResultKind.Failed, result.Kind);
        Assert.False(result.Permanent);
        Assert.Equal(["Movie.avi", "Movie.fr.forced.srt"], Library());
        Assert.Equal("ORIGINAL", File.ReadAllText(_original));
        Assert.Empty(db.Replacements.AsNoTracking());
    }

    [Fact]
    public async Task A_failed_move_after_the_files_are_placed_takes_them_away_again()
    {
        var id = await SeedAsync();
        await using var db = new OptimisarrDbContext(_options);

        var result = await Service(db, Writer(null, English, French), (_, _) =>
        {
            Assert.Contains("Movie.en.srt", Library());
            throw new IOException("disk gone");
        }).ReplaceAsync(id, default);

        Assert.Equal(ReplacementResultKind.Failed, result.Kind);
        Assert.Equal(["Movie.avi"], Library());
    }

    [Fact]
    public async Task A_source_that_changes_during_extraction_is_not_replaced()
    {
        var id = await SeedAsync();

        var result = await ReplaceAsync(id, Writer((_, _) =>
        {
            File.WriteAllText(_original, "CHANGED!");
            return (0, null);
        }, English, French));

        Assert.Equal(ReplacementResultKind.Failed, result.Kind);
        Assert.Equal(["Movie.avi"], Library());
        Assert.Equal("CHANGED!", File.ReadAllText(_original));
    }

    [Fact]
    public async Task Rollback_removes_the_files_it_created_but_not_one_edited_since()
    {
        var id = await SeedAsync();
        var replaced = (await ReplaceAsync(id, English, French)).Replacement!;
        File.AppendAllText(Path.Combine(_films, "Movie.en.srt"), "\nedited");

        Assert.Equal(ReplacementResultKind.Success, (await RollbackAsync(replaced.Id)).Kind);

        Assert.Equal(["Movie.avi", "Movie.en.srt"], Library());
        Assert.Equal("ORIGINAL", File.ReadAllText(_original));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Recovery_keeps_a_finished_replacement_only_with_its_subtitle_files(bool subtitleLost)
    {
        var id = await SeedAsync();
        var replaced = (await ReplaceAsync(id, English, French)).Replacement!;
        await SetStatusAsync(replaced.Id, ReplacementStatus.Pending, JobStatus.ReadyToReplace);
        if (subtitleLost) File.Delete(Path.Combine(_films, "Movie.en.srt"));

        await using var db = new OptimisarrDbContext(_options);
        Assert.Equal(1, await Service(db).RecoverPendingAsync(default));

        Assert.Equal(
            subtitleLost ? ["Movie.avi"] : ["Movie.en.srt", "Movie.fr.forced.srt", "Movie.mkv"],
            Library());
    }

    [Fact]
    public async Task Recovery_before_the_original_moved_removes_placed_and_temporary_files()
    {
        var id = await SeedAsync();
        var written = await Writer(null, English, French).PrepareAsync(
            _original, Path.Combine(_films, "Movie.mkv"), id, await PlanOfAsync(id), default);
        File.Move(written[0].TemporaryPath, written[0].Path);
        await using (var seed = new OptimisarrDbContext(_options))
        {
            var job = await seed.Jobs.SingleAsync();
            seed.Replacements.Add(new Replacement
            {
                JobId = id, MediaFileId = job.MediaFileId, OriginalPath = _original, FinalPath = Path.Combine(_films, "Movie.mkv"),
                QuarantinePath = Path.Combine(_root, "trash", "Movie.avi"), OriginalSizeBytes = 8, NewSizeBytes = 3,
                OriginalSha256 = job.VerifiedSourceSha256, OutputSha256 = job.VerifiedOutputSha256,
                SubtitleFilesJson = JsonSerializer.Serialize(written), Status = ReplacementStatus.Pending,
            });
            await seed.SaveChangesAsync();
        }

        await using var db = new OptimisarrDbContext(_options);
        Assert.Equal(1, await Service(db).RecoverPendingAsync(default));

        Assert.Equal(["Movie.avi"], Library());
        Assert.Empty(db.Replacements.AsNoTracking());
    }

    [Fact]
    public async Task Recovery_of_an_interrupted_rollback_removes_the_files()
    {
        var id = await SeedAsync();
        var replaced = (await ReplaceAsync(id, English, French)).Replacement!;
        await SetStatusAsync(replaced.Id, ReplacementStatus.RollbackPending, JobStatus.Completed);
        File.Delete(replaced.FinalPath);
        File.Move(replaced.QuarantinePath, _original);

        await using var db = new OptimisarrDbContext(_options);
        Assert.Equal(1, await Service(db).RecoverPendingAsync(default));

        Assert.Equal(["Movie.avi"], Library());
    }

    [Fact]
    public async Task Dry_run_extracts_nothing()
    {
        var id = await SeedAsync();
        await using var db = new OptimisarrDbContext(_options);
        var settings = new SettingsStore(db);
        await settings.SetQueueSettingsAsync((await settings.GetQueueSettingsAsync(default)) with { DryRunMode = true }, default);

        Assert.Equal(ReplacementResultKind.Invalid, (await ReplaceAsync(id, English, French)).Kind);

        Assert.Empty(_runs);
        Assert.Equal(["Movie.avi"], Library());
    }

    [Fact]
    public async Task Saving_to_another_folder_puts_the_files_beside_the_output_and_nothing_in_the_library()
    {
        var target = Directory.CreateDirectory(Path.Combine(_root, "saved")).FullName;

        var saved = await SaveElsewhereAsync(target, Writer(null, English, French));

        Assert.Null(saved.Error);
        Assert.Equal(["Movie.en.srt", "Movie.fr.forced.srt", "Movie.mkv"], Names(target));
        Assert.Equal(["Movie.avi"], Library());
    }

    [Fact]
    public async Task Saving_to_another_folder_leaves_nothing_there_when_a_subtitle_fails()
    {
        var target = Directory.CreateDirectory(Path.Combine(_root, "saved")).FullName;

        var saved = await SaveElsewhereAsync(target, Writer(null, English, ""));

        Assert.Null(saved.Destination);
        Assert.Contains("it is empty", saved.Error);
        Assert.Empty(Names(target));
        Assert.Equal("NEW", File.ReadAllText(_output));
    }

    [Theory]
    [InlineData(2, true)]
    [InlineData(3, false)]
    public async Task Saving_to_another_folder_tries_a_failed_extraction_three_times(int failures, bool saves)
    {
        var target = Directory.CreateDirectory(Path.Combine(_root, "saved")).FullName;

        var saved = await SaveElsewhereAsync(target,
            Writer((_, _) => _runs.Count <= failures ? (1, "Input/output error") : (0, null), English, French));

        Assert.Equal(saves, saved.Error is null);
        Assert.Equal(3, _runs.Count);
        Assert.Equal(saves ? 3 : 0, Names(target).Length);
    }

    [Fact]
    public async Task A_copy_to_another_disk_that_fails_leaves_nothing_there()
    {
        var target = Directory.CreateDirectory(Path.Combine(_root, "saved")).FullName;

        var saved = await SaveElsewhereAsync(target, Writer((_, _) => { File.Delete(_output); return (0, null); }, English, French), sameDisk: false);

        Assert.NotNull(saved.Error);
        Assert.Empty(Names(target));
    }

    [PosixFact]
    public async Task A_work_file_that_cannot_be_deleted_after_the_copy_is_only_a_leftover()
    {
        if (OperatingSystem.IsWindows()) return;
        var target = Directory.CreateDirectory(Path.Combine(_root, "saved")).FullName;
        var work = Path.GetDirectoryName(_output)!;
        // Files in a folder without write permission can be read but not deleted (root may, which passes too).
        File.SetUnixFileMode(work, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        try
        {
            var saved = await SaveElsewhereAsync(target, Writer(null, English, French), sameDisk: false);

            Assert.Null(saved.Error);
            Assert.Equal(["Movie.en.srt", "Movie.fr.forced.srt", "Movie.mkv"], Names(target));
        }
        finally
        {
            File.SetUnixFileMode(work, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    private static readonly SubtitleFile[] TwoFiles = [new(0, ".en", "srt", false), new(1, ".fr.forced", "srt", false)];

    private async Task<SavedElsewhere> SaveElsewhereAsync(string target, SubtitleFileWriter writer, bool sameDisk = true)
    {
        var services = new ServiceCollection();
        services.AddScoped(_ => new OptimisarrDbContext(_options));
        await using var provider = services.BuildServiceProvider();
        return await new SaveElsewhere(provider.GetRequiredService<IServiceScopeFactory>(),
                new HostingEnvironment { ContentRootPath = Path.Combine(_root, "app") }, canMoveAtomically: (_, _) => sameDisk)
            .SaveAsync(Path.Combine(_root, "work"), _output, target, overwrite: false,
                new OwedSubtitles(writer, _original, 7, new SubtitleFilePlan(TwoFiles, 0)));
    }

    private async Task AssertNothingHappenedAsync(int id, ReplacementActionResult result, string reason)
    {
        Assert.Equal(ReplacementResultKind.Failed, result.Kind);
        Assert.Contains(reason, result.Message);
        Assert.Equal(["Movie.avi"], Library());
        Assert.Equal("ORIGINAL", File.ReadAllText(_original));
        await using var db = new OptimisarrDbContext(_options);
        var job = await db.Jobs.AsNoTracking().SingleAsync(row => row.Id == id);
        Assert.Equal(JobStatus.Failed, job.Status);
        Assert.Contains(reason, job.ErrorMessage);
        Assert.Empty(db.Replacements.AsNoTracking());
    }

    private string Read(string name) => File.ReadAllText(Path.Combine(_films, name));

    private string[] Library() => Names(_films);

    // Hidden temporary files are listed too, so a leftover fails the test.
    private static string[] Names(string folder) =>
        Directory.GetFiles(folder).Select(path => Path.GetFileName(path)).Order(StringComparer.Ordinal).ToArray();

    private SubtitleFileWriter Writer(Func<string, IReadOnlyList<string>, (int, string?)>? outcome, params string?[] contents) =>
        new((arguments, _) =>
        {
            _runs.Add(arguments);
            var outputs = arguments.Where(argument => argument.EndsWith(".partial", StringComparison.Ordinal)).ToArray();
            for (var index = 0; index < outputs.Length; index++)
            {
                if (contents[index] is { } content) File.WriteAllText(outputs[index], content);
            }
            var (exitCode, error) = outcome?.Invoke(_original, arguments) ?? (0, null);
            return Task.FromResult(new ToolProcessResult(exitCode, "", error));
        }, NullLogger.Instance) { RetryAfter = _ => _retryAfter, SaveRetryWait = TimeSpan.Zero };

    private async Task<ReplacementActionResult> ReplaceAutomaticallyAsync(int id, SubtitleFileWriter writer)
    {
        await using var db = new OptimisarrDbContext(_options);
        return await Service(db, writer).ReplaceAutomaticallyAsync(id, default);
    }

    private ReplacementService Service(
        OptimisarrDbContext db, SubtitleFileWriter? writer = null, Func<string, string, FileMoveResult>? moveFile = null) =>
        new(db, new LibraryInventoryService(db, new LibraryScanner(), new MediaProbeService(), new ImageMarkerService()),
            new SettingsStore(db), Path.Combine(_root, "trash"), NullLogger<ReplacementService>.Instance,
            moveFile: moveFile, subtitles: writer);

    private Task<ReplacementActionResult> ReplaceAsync(int id, params string?[] contents) => ReplaceAsync(id, Writer(null, contents));

    private async Task<ReplacementActionResult> ReplaceAsync(int id, SubtitleFileWriter writer)
    {
        await using var db = new OptimisarrDbContext(_options);
        return await Service(db, writer).ReplaceAsync(id, default);
    }

    private async Task<ReplacementActionResult> RollbackAsync(int id)
    {
        await using var db = new OptimisarrDbContext(_options);
        return await Service(db).RollbackAsync(id, default);
    }

    private async Task SetStatusAsync(int id, ReplacementStatus status, JobStatus jobStatus)
    {
        await using var db = new OptimisarrDbContext(_options);
        var replacement = await db.Replacements.Include(row => row.Job).SingleAsync(row => row.Id == id);
        replacement.Status = status;
        replacement.Job!.Status = jobStatus;
        await db.SaveChangesAsync();
    }

    private async Task<SubtitleFilePlan> PlanOfAsync(int id)
    {
        await using var db = new OptimisarrDbContext(_options);
        return JsonSerializer.Deserialize<SubtitleFilePlan>((await db.Jobs.SingleAsync(job => job.Id == id)).SubtitleFilePlanJson!)!;
    }

    private async Task<int> SeedAsync(params SubtitleFile[] files)
    {
        await using var db = new OptimisarrDbContext(_options);
        var library = new Library { Name = "Films", Path = _films, MediaType = MediaType.Film, AutoReplace = true };
        var media = new MediaFile { Library = library, Path = _original, RelativePath = "Movie.avi", SizeBytes = 8, Status = MediaFileStatus.Probed };
        var job = new Job
        {
            MediaFile = media, Status = JobStatus.ReadyToReplace, WorkOutputPath = _output, VerificationPassed = true,
            VerifiedSourceSha256 = await FileContentIdentity.HashAsync(_original, default),
            VerifiedOutputSha256 = await FileContentIdentity.HashAsync(_output, default),
            SubtitleFilePlanJson = JsonSerializer.Serialize(new SubtitleFilePlan(files.Length > 0 ? files : TwoFiles, 0)),
        };
        db.Jobs.Add(job);
        await db.SaveChangesAsync();
        return job.Id;
    }

    public void Dispose()
    {
        _connection.Dispose();
        Directory.Delete(_root, recursive: true);
    }
}
