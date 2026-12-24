using Optimisarr.Api.Library;
using Optimisarr.Api.Replacement;
using Optimisarr.Core.Library;
using Optimisarr.Core.Queue;
using Optimisarr.Data;

namespace Optimisarr.Api.Queue;

/// <summary>Where a verified output was saved, or why it was not. Exactly one is set.</summary>
internal sealed record SavedElsewhere(string? Destination, string? Error);

/// <summary>The subtitle files a job saves beside its output, and the original they are read from.</summary>
internal sealed record OwedSubtitles(SubtitleFileWriter Writer, string SourcePath, int JobId, SubtitleFilePlan Plan);

/// <summary>
/// "Save optimised files in another folder", for one job. The folder was checked when the library
/// was saved, but a library can be added, a folder linked, or an older row can predate the rule.
/// A file saved inside a library would be scanned and optimised again; one in the working space or
/// Quarantine would be cleaned up. So the rule is applied again before encoding and again before
/// the file moves, and a refusal writes nothing. The original is never touched here.
/// </summary>
internal sealed class SaveElsewhere(
    IServiceScopeFactory scopeFactory, IHostEnvironment environment, ILogger? logger = null, Func<string, string, bool>? canMoveAtomically = null)
{
    // A blank or relative folder would resolve under the server's own working directory.
    private static string? UnusableFolder(string targetFolder) =>
        string.IsNullOrWhiteSpace(targetFolder)
            ? "No folder is set for optimised files. Choose one in the library's settings, under Schedule & replace. Your original has not been touched."
            : TargetFolderRule.IsUsablePath(targetFolder)
                ? null
                : $"{targetFolder} is not a full path. Choose a folder such as /data/optimised in the library's settings, under Schedule & replace. Your original has not been touched.";

    /// <summary>Why this library's save folder cannot be used, or null when it can.</summary>
    public async Task<string?> RefusalBeforeEncodingAsync(string targetFolder, CancellationToken cancellationToken)
    {
        if (UnusableFolder(targetFolder) is { } unusable)
        {
            return $"Not encoded. {unusable}";
        }

        var verdict = await JudgeAsync(targetFolder, cancellationToken);
        return verdict.IsAllowed
            ? null
            : $"Not encoded. {verdict.Describe(targetFolder)} Change the folder in the library's settings, under Schedule & replace. Your original has not been touched.";
    }

    /// <summary>
    /// Moves the work output to its place under the save folder. On a refusal, or when a file is
    /// already there and overwrite is off, nothing is written and the output stays in the work
    /// folder. The job's subtitle files go in first, so a video never arrives without the tracks taken
    /// out of it. The original keeps them all, so an interrupted save is simply repeated: a file
    /// already there with the same content is reused.
    /// </summary>
    public async Task<SavedElsewhere> SaveAsync(
        string mediaWorkRoot, string outputPath, string targetFolder, bool overwrite,
        OwedSubtitles? subtitles = null, CancellationToken cancellationToken = default)
    {
        if (UnusableFolder(targetFolder) is { } unusable)
        {
            return new SavedElsewhere(null, $"The optimised file was not saved. {unusable}");
        }

        var destination = MoveTarget.Resolve(mediaWorkRoot, outputPath, targetFolder);
        var verdict = await JudgeAsync(destination, CancellationToken.None);
        if (!verdict.IsAllowed)
        {
            return new SavedElsewhere(null,
                $"The optimised file was not saved. {verdict.Describe(destination)} Your original has not been touched.");
        }

        // Moving onto a link replaces the link entry, not what it points at, so the folder the rule
        // judged through the link is not where the file would land.
        if (new FileInfo(destination).LinkTarget is not null)
        {
            return new SavedElsewhere(null,
                $"The optimised file was not saved. {destination} is a link, and Optimisarr does not replace links. Your original has not been touched.");
        }

        // Don't silently clobber an existing converted file unless the library opts into it.
        if (!overwrite && File.Exists(destination))
        {
            return new SavedElsewhere(null,
                $"A converted file already exists at the destination and overwrite is off: {destination}");
        }

        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        if (subtitles is null)
        {
            FinishMove(CopyIfOnAnotherDisk(mediaWorkRoot, outputPath, destination), outputPath, destination);
            return new SavedElsewhere(destination, null);
        }

        for (var tries = 1; ; tries++)
        {
            try
            {
                await SaveWithSubtitlesAsync(mediaWorkRoot, outputPath, destination, subtitles, cancellationToken);
                return new SavedElsewhere(destination, null);
            }
            catch (Exception ex) when (tries < SubtitleFileWriter.MaximumTries && ex is (IOException or UnauthorizedAccessException))
            {
                logger?.LogWarning(ex, "Job {JobId}: could not save the output with its subtitles; trying again", subtitles.JobId);
                await Task.Delay(subtitles.Writer.SaveRetryWait, cancellationToken);
            }
            catch (Exception ex) when (ex is SubtitleFileException or IOException or UnauthorizedAccessException)
            {
                return new SavedElsewhere(null,
                    $"The optimised file was not saved, because its subtitles could not be saved beside it. {ex.Message} Your original has not been touched.");
            }
        }
    }

    // Two saves into one folder can share a subtitle file. One at a time here, so neither relies on a
    // file the other then takes away because its own video could not be put in place.
    private static readonly SemaphoreSlim Placing = new(1, 1);

    private async Task SaveWithSubtitlesAsync(
        string mediaWorkRoot, string outputPath, string destination, OwedSubtitles subtitles, CancellationToken cancellationToken)
    {
        var writer = subtitles.Writer;
        var ready = outputPath;
        try
        {
            var files = await writer.PrepareAsync(subtitles.SourcePath, destination, subtitles.JobId, subtitles.Plan, cancellationToken);
            ready = CopyIfOnAnotherDisk(mediaWorkRoot, outputPath, destination);
            await Placing.WaitAsync(cancellationToken);
            try
            {
                await SubtitleFileWriter.PlaceAsync(files, cancellationToken);
                FinishMove(ready, outputPath, destination);
            }
            catch
            {
                await writer.RemoveCreatedAsync(files, libraryRoot: null);
                throw;
            }
            finally
            {
                Placing.Release();
            }
        }
        catch
        {
            if (ready != outputPath) DeleteLeftover(ready);
            throw;
        }
        finally
        {
            writer.DiscardTemporary(destination, subtitles.JobId);
        }
    }

    private async Task<TargetFolderVerdict> JudgeAsync(string path, CancellationToken cancellationToken)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        return await TargetFolderGuard.CheckDestinationAsync(
            path, scope.ServiceProvider.GetRequiredService<OptimisarrDbContext>(), environment, cancellationToken);
    }

    // Moves our own work output; never the original. A rename needs one filesystem, so across two the
    // output is first copied, hidden, beside its destination: a failed copy never leaves a partial video.
    private string CopyIfOnAnotherDisk(string mediaWorkRoot, string outputPath, string destination)
    {
        var folder = Path.GetDirectoryName(destination)!;
        if ((canMoveAtomically ?? FileMover.CanMoveAtomically)(Path.GetDirectoryName(outputPath)!, folder))
        {
            return outputPath;
        }

        // Named for the media file, so a copy a crash left behind is replaced by the next try.
        var copy = Path.Combine(folder, $".optimisarr-incoming-{Path.GetFileName(Path.TrimEndingDirectorySeparator(mediaWorkRoot))}.partial");
        File.Delete(copy);
        FileMover.CopyVerified(outputPath, copy);
        return copy;
    }

    private void FinishMove(string ready, string outputPath, string destination)
    {
        try
        {
            File.Move(ready, destination, overwrite: true);
        }
        catch
        {
            if (ready != outputPath) DeleteLeftover(ready);
            throw;
        }
        if (ready != outputPath) DeleteLeftover(outputPath);
    }

    private void DeleteLeftover(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger?.LogWarning(ex, "Could not delete the leftover file {Path}", path);
        }
    }
}
