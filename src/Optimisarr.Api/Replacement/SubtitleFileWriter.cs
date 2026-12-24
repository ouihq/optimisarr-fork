using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using Optimisarr.Core.Library;
using Optimisarr.Core.Queue;
using Optimisarr.Core.Tools;
using Optimisarr.Core.Workers;

namespace Optimisarr.Api.Replacement;

/// <summary>A subtitle could not be saved, for a reason trying again will not change. Anything that may pass is an <see cref="IOException"/>.</summary>
internal sealed class SubtitleFileException(string message) : Exception(message);

/// <summary>
/// One subtitle file of a finished job. <see cref="Created"/> is false when a file with exactly this
/// content was already there; that one is not ours to remove.
/// </summary>
internal sealed record WrittenSubtitle(string Path, string TemporaryPath, string Sha256, bool Created);

/// <summary>
/// Saves a job's subtitle tracks beside its video. <see cref="PrepareAsync"/> extracts and checks them
/// under hidden temporary names, so the caller can record the result before <see cref="PlaceAsync"/>
/// gives them their own. Nothing here overwrites a file, or removes one whose content has changed.
/// </summary>
public sealed class SubtitleFileWriter
{
    private readonly Func<IReadOnlyList<string>, CancellationToken, Task<ToolProcessResult>> _ffmpeg;
    private readonly ILogger _logger;
    private readonly ConcurrentDictionary<(int JobId, int Attempt), (int Failures, long HeldUntil)> _failures = new();

    internal const int MaximumTries = 3;

    // Extraction reads the whole source, which can take a while from a slow network share.
    public SubtitleFileWriter(string ffmpeg, ILogger logger)
        : this((arguments, token) => BoundedToolProcess.RunAsync(ffmpeg, arguments, token, TimeSpan.FromHours(6)), logger)
    {
    }

    internal SubtitleFileWriter(
        Func<IReadOnlyList<string>, CancellationToken, Task<ToolProcessResult>> ffmpeg, ILogger logger)
    {
        _ffmpeg = ffmpeg;
        _logger = logger;
    }

    /// <summary>How long automatic replacement leaves a job alone after its nth failure, because every try reads the whole source.</summary>
    internal Func<int, TimeSpan> RetryAfter { get; init; } = HandbackPolicy.CooldownAfter;

    /// <summary>The wait between tries when saving to another folder, which holds the job's slot meanwhile.</summary>
    internal TimeSpan SaveRetryWait { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>Counts a failed try and holds the job back from the next sweeps. Kept in memory: a restart may try again at once.</summary>
    internal int RecordFailure(int jobId, int attempt) =>
        _failures.AddOrUpdate((jobId, attempt), _ => Held(1), (_, previous) => Held(previous.Failures + 1)).Failures;

    internal bool IsHeld(int jobId, int attempt) =>
        _failures.TryGetValue((jobId, attempt), out var state) && Environment.TickCount64 < state.HeldUntil;

    internal void ForgetFailures(int jobId, int attempt) => _failures.TryRemove((jobId, attempt), out _);

    private (int, long) Held(int failures) => (failures, Environment.TickCount64 + (long)RetryAfter(failures).TotalMilliseconds);

    internal static IReadOnlyList<WrittenSubtitle> Read(string? json) =>
        json is null ? [] : JsonSerializer.Deserialize<IReadOnlyList<WrittenSubtitle>>(json) ?? [];

    internal async Task<IReadOnlyList<WrittenSubtitle>> PrepareAsync(
        string sourcePath, string videoPath, int jobId, SubtitleFilePlan plan, CancellationToken cancellationToken)
    {
        foreach (var (file, index) in plan.Files.Select((file, index) => (file, index)))
        {
            // Refused before the source is read; a track that shares its name with earlier ones gets a longer one.
            NameFor(videoPath, file, 1 + plan.Files.Take(index).Count(other => other.Suffix == file.Suffix && other.Extension == file.Extension));
        }

        DiscardTemporary(videoPath, jobId);
        var temporary = plan.Files.Select((_, index) => TemporaryPath(videoPath, jobId, index)).ToArray();
        // FFmpeg leaves an existing output alone and still reports success, so a leftover would pass for this extraction.
        if (temporary.FirstOrDefault(Path.Exists) is { } leftover)
        {
            throw new IOException($"A temporary subtitle file from an earlier attempt could not be removed: {leftover}");
        }

        var result = await _ffmpeg(SubtitleFiles.BuildArguments(sourcePath, plan, temporary), cancellationToken);
        // A source that stops being readable partway also ends in success; only the message says cues are missing.
        if (result.ExitCode != 0 || result.Error is not null)
        {
            throw new IOException($"FFmpeg could not extract the subtitles: {result.Error ?? "no detail available"}");
        }

        var written = new List<WrittenSubtitle>();
        for (var index = 0; index < plan.Files.Count; index++)
        {
            var file = plan.Files[index];
            var content = File.Exists(temporary[index]) ? await File.ReadAllBytesAsync(temporary[index], cancellationToken) : [];
            if (SubtitleFiles.Problem(content, file.Extension) is { } problem)
            {
                throw new SubtitleFileException($"Subtitle track {file.TrackIndex + 1} could not be saved as a file: {problem}");
            }

            await using (var stream = new FileStream(temporary[index], FileMode.Open, FileAccess.ReadWrite))
            {
                stream.Flush(flushToDisk: true);
            }

            var hash = await FileContentIdentity.HashAsync(temporary[index], cancellationToken);
            var (path, exists) = await ChooseNameAsync(videoPath, file, hash, written, cancellationToken);
            written.Add(new WrittenSubtitle(path, temporary[index], hash, Created: !exists));
        }

        return written;
    }

    internal static async Task PlaceAsync(IReadOnlyList<WrittenSubtitle> files, CancellationToken cancellationToken)
    {
        foreach (var file in files)
        {
            if (file.Created)
            {
                var outcome = RenameOnly.Rename(file.TemporaryPath, file.Path);
                if (outcome == RenameOutcome.Unsupported)
                {
                    // Some network and pooled filesystems offer no atomic form; this still refuses an existing file.
                    File.Move(file.TemporaryPath, file.Path, overwrite: false);
                }
                else if (outcome != RenameOutcome.Renamed)
                {
                    throw new IOException($"The subtitle file {file.Path} could not be put in place ({outcome}).");
                }
            }

            if (!await FileContentIdentity.MatchesAsync(file.Path, file.Sha256, cancellationToken))
            {
                throw new IOException($"The subtitle file {file.Path} does not hold the extracted subtitles.");
            }
        }
    }

    /// <summary>Removes the files this job created, leaving any that were changed since or were there before.</summary>
    internal async Task RemoveCreatedAsync(IReadOnlyList<WrittenSubtitle> files, string? libraryRoot)
    {
        foreach (var file in files.Where(file => file.Created))
        {
            try
            {
                // A temporary file still present was never renamed, so the name belongs to someone else.
                if (File.Exists(file.TemporaryPath) || !File.Exists(file.Path))
                {
                    continue;
                }

                if ((libraryRoot is null || LibraryPathSafety.IsSafeFile(file.Path, libraryRoot))
                    && await FileContentIdentity.MatchesAsync(file.Path, file.Sha256, CancellationToken.None))
                {
                    File.Delete(file.Path);
                }
                else
                {
                    _logger.LogInformation("Kept subtitle file {Path}: it changed after Optimisarr saved it", file.Path);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning(ex, "Could not remove subtitle file {Path}", file.Path);
            }
        }
    }

    internal void DiscardTemporary(string videoPath, int jobId)
    {
        try
        {
            foreach (var path in Directory.EnumerateFiles(Path.GetDirectoryName(videoPath)!, $".optimisarr-subtitle-{jobId}-*.partial"))
            {
                File.Delete(path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Could not remove temporary subtitle files beside {Path}", videoPath);
        }
    }

    // Hidden and with an extension no scan picks up, like a staged replacement.
    private static string TemporaryPath(string videoPath, int jobId, int index) =>
        Path.Combine(Path.GetDirectoryName(videoPath) ?? string.Empty, $".optimisarr-subtitle-{jobId}-{index}.partial");

    // Common filesystems allow 255 bytes for one name.
    private static string NameFor(string videoPath, SubtitleFile file, int number)
    {
        var path = SubtitleFiles.PathFor(videoPath, file, number);
        return Encoding.UTF8.GetByteCount(Path.GetFileName(path)) <= 255
            ? path
            : throw new SubtitleFileException($"The subtitle file name is too long for the disk: {Path.GetFileName(path)}");
    }

    private static async Task<(string Path, bool Exists)> ChooseNameAsync(
        string videoPath, SubtitleFile file, string hash, IReadOnlyList<WrittenSubtitle> taken, CancellationToken cancellationToken)
    {
        for (var number = 1; ; number++)
        {
            var path = NameFor(videoPath, file, number);
            if (taken.Any(other => string.Equals(other.Path, path, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            // A link counts as taken even when it points nowhere.
            var isLink = new FileInfo(path).LinkTarget is not null;
            if (!isLink && !Path.Exists(path))
            {
                return (path, false);
            }

            if (!isLink && File.Exists(path) && await FileContentIdentity.MatchesAsync(path, hash, cancellationToken))
            {
                return (path, true);
            }
        }
    }
}
