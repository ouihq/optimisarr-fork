namespace Optimisarr.Api.Security;

/// <summary>Takes group and other access away from a file that holds secrets.</summary>
public static class OwnerOnlyFile
{
    private const UnixFileMode OwnerReadWrite = UnixFileMode.UserRead | UnixFileMode.UserWrite;

    /// <summary>
    /// Best effort: a filesystem without permissions, or a file owned by someone else, is left as it is.
    /// SQLite gives its -wal, -shm and -journal files the database's mode, so restricting the database
    /// before it is opened covers the files it creates later.
    /// </summary>
    public static void Restrict(string path, ILogger logger)
    {
        if (OperatingSystem.IsWindows()) return;
        try
        {
            if (File.Exists(path)) File.SetUnixFileMode(path, OwnerReadWrite);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            logger.LogWarning(exception, "Could not restrict {Path} to its owner; other accounts on this host may still be able to read it.", path);
        }
    }

    public static void RestrictDatabase(string databasePath, ILogger logger)
    {
        // An empty file is a valid new SQLite database; creating it here means it is never readable by others.
        if (!File.Exists(databasePath)) File.Create(databasePath).Dispose();
        foreach (var suffix in new[] { "", "-wal", "-shm", "-journal" }) Restrict(databasePath + suffix, logger);
    }
}
