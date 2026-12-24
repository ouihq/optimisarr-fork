using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace Optimisarr.Api.Replacement;

public sealed record FileMoveResult(bool CrossFilesystem);

/// <summary>
/// Moves a file safely between locations that may be on different mounts. An atomic
/// rename is tried first; when the destination is on another filesystem the rename
/// fails, so we fall back to copy-plus-verify-plus-delete: the source is only removed
/// once the copy exists and its <em>content</em> — not merely its length — matches a
/// SHA-256 digest of the source, so a partial or corrupted cross-device copy can never
/// stand in for the original. The destination is never overwritten — callers guarantee a
/// free destination, so an existing file means something is wrong and we refuse rather
/// than clobber data.
/// </summary>
public static class FileMover
{
    public static bool CanMoveAtomically(string sourceDirectory, string destinationDirectory)
    {
        Directory.CreateDirectory(sourceDirectory);
        Directory.CreateDirectory(destinationDirectory);

        var probe = Guid.NewGuid().ToString("N");
        var source = Path.Combine(sourceDirectory, $".optimisarr-move-probe-{probe}.src.tmp");
        var destination = Path.Combine(destinationDirectory, $".optimisarr-move-probe-{probe}.dst.tmp");

        try
        {
            File.WriteAllBytes(source, Array.Empty<byte>());
            return RenameOnly.Rename(source, destination) == RenameOutcome.Renamed;
        }
        // A non-writable directory throws UnauthorizedAccessException (Linux: "Permission
        // denied"), which is not an IOException — catch it too so a permissions problem is
        // reported as "can't move" rather than crashing the request.
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
        finally
        {
            TryDelete(source);
            TryDelete(destination);
        }
    }

    internal static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best effort: a leftover empty probe file is harmless.
        }
    }

    public static FileMoveResult Move(string source, string destination)
    {
        if (!File.Exists(source))
        {
            throw new FileNotFoundException("Source file does not exist.", source);
        }

        if (File.Exists(destination))
        {
            throw new IOException($"Destination already exists: {destination}");
        }

        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);

        return RenameOnly.Rename(source, destination) switch
        {
            RenameOutcome.Renamed => new FileMoveResult(CrossFilesystem: false),
            RenameOutcome.DestinationExists => throw new IOException($"Destination already exists: {destination}"),
            _ => CopyVerifyDelete(source, destination),
        };
    }

    /// <summary>
    /// A copy written through to disk and proved identical to its source, which stays in place.
    /// Any partial or unproved copy is removed.
    /// </summary>
    internal static void CopyVerified(string source, string destination, Action<string, string>? verify = null)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        if (File.Exists(destination))
            throw new IOException($"Destination already exists: {destination}");
        try
        {
            File.Copy(source, destination, overwrite: false);
            FlushToDisk(destination);
            (verify ?? VerifyCopiedContent)(source, destination);
        }
        catch
        {
            TryDelete(destination);
            throw;
        }
    }

    /// <summary>
    /// Copies under a temporary name beside the destination, so a crash can never leave a partial file
    /// at the destination itself. The source is deleted only after the copy is on disk, proved
    /// identical, and carrying its final name.
    /// </summary>
    internal static FileMoveResult CopyVerifyDelete(string source, string destination, Action<string, string>? verify = null)
    {
        var partial = PartialCopyPath(destination);
        TryDelete(partial);
        CopyVerified(source, partial, verify);

        try
        {
            switch (RenameOnly.Rename(partial, destination))
            {
                case RenameOutcome.Renamed:
                    break;
                case RenameOutcome.DestinationExists:
                    throw new IOException($"Destination already exists: {destination}");
                case RenameOutcome.Unsupported:
                    File.Move(partial, destination, overwrite: false);
                    break;
                default:
                    throw new IOException($"Could not give the verified copy its final name: {destination}");
            }
        }
        catch
        {
            TryDelete(partial);
            throw;
        }

        FlushDirectory(Path.GetDirectoryName(destination)!);
        File.Delete(source);
        return new FileMoveResult(CrossFilesystem: true);
    }

    /// <summary>
    /// Where an unfinished copy to <paramref name="destination"/> lives. The name is stable, so a retry
    /// clears what a crash left, and short, so a long media file name cannot exceed the name limit.
    /// </summary>
    internal static string PartialCopyPath(string destination)
    {
        var id = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFileName(destination))))[..16];
        return Path.Combine(Path.GetDirectoryName(destination)!, $".optimisarr-copy-{id}.partial");
    }

    private static void FlushToDisk(string path)
    {
        // A copy keeps a read-only source's mode. Unix can flush through a read-only handle; Windows
        // cannot, so a read-only file is left to the system there.
        var windows = OperatingSystem.IsWindows();
        if (windows && new FileInfo(path).IsReadOnly) return;
        using var handle = File.OpenHandle(path, FileMode.Open, windows ? FileAccess.ReadWrite : FileAccess.Read);
        RandomAccess.FlushToDisk(handle);
    }

    /// <summary>Makes a new name durable. Best effort: some network filesystems refuse to flush a directory.</summary>
    private static void FlushDirectory(string path)
    {
        if (OperatingSystem.IsWindows()) return;
        var descriptor = OpenFile(path, 0);
        if (descriptor < 0) return;
        _ = FlushFile(descriptor);
        _ = CloseFile(descriptor);
    }

    [DllImport("libc", EntryPoint = "open", CharSet = CharSet.Ansi)]
    private static extern int OpenFile(string path, int flags);

    [DllImport("libc", EntryPoint = "fsync")]
    private static extern int FlushFile(int descriptor);

    [DllImport("libc", EntryPoint = "close")]
    private static extern int CloseFile(int descriptor);

    /// <summary>
    /// Confirms a copy is a faithful, complete duplicate of its source: same length, then an
    /// identical SHA-256 digest. Length is the cheap pre-check that rejects a truncated copy
    /// immediately; the hash catches same-length corruption a length check would miss. Throws
    /// <see cref="IOException"/> on any mismatch.
    /// </summary>
    internal static void VerifyCopiedContent(string source, string destination)
    {
        var expectedLength = new FileInfo(source).Length;
        if (new FileInfo(destination).Length != expectedLength)
        {
            throw new IOException(
                $"Copy verification failed: {destination} size does not match the source.");
        }

        if (!Sha256(source).AsSpan().SequenceEqual(Sha256(destination)))
        {
            throw new IOException(
                $"Copy verification failed: {destination} content does not match the source.");
        }
    }

    private static byte[] Sha256(string path)
    {
        using var stream = File.OpenRead(path);
        return SHA256.HashData(stream);
    }
}
