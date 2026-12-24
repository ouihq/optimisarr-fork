using Microsoft.Data.Sqlite;

namespace Optimisarr.Tests;

[Collection(TokenedApiCollection.Name)]
public sealed class OwnerOnlyDatabaseEndpointTests(AdminTokenAuthEndpointTests.TokenedApi api)
{
    [Fact]
    public void A_new_database_is_private_and_uses_write_ahead_logging()
    {
        using var client = api.CreateClient();
        if (OperatingSystem.IsWindows()) return;

        var database = Path.Combine(Path.GetDirectoryName(api.LibraryDirectory)!, "optimisarr.db");
        using var connection = new SqliteConnection($"Data Source={database};Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA journal_mode;";
        Assert.Equal("wal", command.ExecuteScalar());

        // Reading in WAL mode creates -wal and -shm, which must be as private as the database.
        command.CommandText = "SELECT count(*) FROM sqlite_master;";
        command.ExecuteScalar();
        foreach (var suffix in new[] { "", "-wal", "-shm" })
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(database + suffix));
        }
    }
}
