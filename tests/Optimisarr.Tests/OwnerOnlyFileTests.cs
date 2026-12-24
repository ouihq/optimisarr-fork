using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Optimisarr.Api.Security;

namespace Optimisarr.Tests;

public sealed class OwnerOnlyFileTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("optimisarr-security-").FullName;

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    [Fact]
    public void The_database_and_its_side_files_are_owner_only()
    {
        if (OperatingSystem.IsWindows()) return;
        var database = Path.Combine(_directory, "optimisarr.db");
        foreach (var file in new[] { database, database + "-wal", database + "-shm" })
        {
            File.WriteAllText(file, "");
            File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
        }

        OwnerOnlyFile.RestrictDatabase(database, NullLogger.Instance);
        OwnerOnlyFile.Restrict(Path.Combine(_directory, "missing"), NullLogger.Instance);

        foreach (var file in Directory.GetFiles(_directory))
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(file));
        }
    }

    private sealed class Warnings : ILogger
    {
        public readonly List<LogLevel> Levels = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Levels.Add(logLevel);
    }

    [Fact]
    public void A_file_that_cannot_be_restricted_is_reported()
    {
        // Linux refuses a mode change under /proc even to root, which stands in for someone else's file.
        if (!OperatingSystem.IsLinux()) return;
        var warnings = new Warnings();

        OwnerOnlyFile.Restrict("/proc/version", warnings);

        Assert.Equal([LogLevel.Warning], warnings.Levels);
    }
}
