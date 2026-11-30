using System.Diagnostics;
using ArcaneCore.TestSupport;
using Microsoft.Data.Sqlite;
using Xunit;

namespace ArcaneCore.World.Tests;

/// <summary>The scratch-database helper's per-process directory, its dispose, and the stale-directory sweep.</summary>
public sealed class TempSqliteDatabaseTests
{
    private const string Prefix = "arcanecore-sqlite-";

    private static readonly TimeSpan Past = TimeSpan.FromHours(7);

    [Fact]
    public void SweepStale_DeletesADeadPidDirectoryNotWrittenForSixHours()
    {
        using var root = new TempDirectory("sweep-old-");
        string dir = MakeDir(root.Path, Prefix + DeadPid() + "-abcd1234", DateTime.UtcNow - Past);

        int deleted = TempSqliteDatabase.SweepStale(root.Path, DateTime.UtcNow);

        Assert.Equal(1, deleted);
        Assert.False(Directory.Exists(dir));
    }

    [Fact]
    public void SweepStale_DeletesWhenOnlyTheClockIsAhead()
    {
        using var root = new TempDirectory("sweep-clock-");
        string dir = MakeDir(root.Path, Prefix + DeadPid() + "-abcd1234", null);

        int deleted = TempSqliteDatabase.SweepStale(root.Path, DateTime.UtcNow + Past);

        Assert.Equal(1, deleted);
        Assert.False(Directory.Exists(dir));
    }

    [Fact]
    public void SweepStale_KeepsARecentDeadPidDirectory()
    {
        using var root = new TempDirectory("sweep-recent-");
        string dir = MakeDir(root.Path, Prefix + DeadPid() + "-abcd1234", null);

        int deleted = TempSqliteDatabase.SweepStale(root.Path, DateTime.UtcNow);

        Assert.Equal(0, deleted);
        Assert.True(Directory.Exists(dir));
    }

    [Fact]
    public void SweepStale_KeepsAnOldDirectoryWhoseProcessIsAlive()
    {
        using var root = new TempDirectory("sweep-alive-");
        string dir = MakeDir(root.Path, Prefix + Environment.ProcessId + "-abcd1234", DateTime.UtcNow - Past);

        int deleted = TempSqliteDatabase.SweepStale(root.Path, DateTime.UtcNow + Past);

        Assert.Equal(0, deleted);
        Assert.True(Directory.Exists(dir));
    }

    [Theory]
    [InlineData("arcanecore-sqlite-notapid-x")]
    [InlineData("arcanecore-sqlite--x")]
    [InlineData("arcanecore-sqlite-12345")]
    [InlineData("arcanecore-sqlite-0-x")]
    [InlineData("other-sqlite-2147483000-x")]
    public void SweepStale_IgnoresNamesThatDoNotParseOrLackThePrefix(string name)
    {
        using var root = new TempDirectory("sweep-names-");
        string dir = MakeDir(root.Path, name, null);

        int deleted = TempSqliteDatabase.SweepStale(root.Path, DateTime.UtcNow + Past);

        Assert.Equal(0, deleted);
        Assert.True(Directory.Exists(dir));
    }

    [Fact]
    public void SweepStale_CountsOnlyTheDirectoriesItDeletes()
    {
        using var root = new TempDirectory("sweep-mixed-");
        int dead = DeadPid();
        string stale = MakeDir(root.Path, Prefix + dead + "-aaaa", null);
        string alive = MakeDir(root.Path, Prefix + Environment.ProcessId + "-bbbb", null);
        string junk = MakeDir(root.Path, Prefix + "notapid-cccc", null);

        int deleted = TempSqliteDatabase.SweepStale(root.Path, DateTime.UtcNow + Past);

        Assert.Equal(1, deleted);
        Assert.False(Directory.Exists(stale));
        Assert.True(Directory.Exists(alive));
        Assert.True(Directory.Exists(junk));
    }

    [Fact]
    public void SweepStale_OnAMissingRoot_ReturnsZero()
    {
        using var root = new TempDirectory("sweep-missing-");
        string missing = System.IO.Path.Combine(root.Path, "does-not-exist");

        Assert.Equal(0, TempSqliteDatabase.SweepStale(missing, DateTime.UtcNow + Past));
    }

    [Fact]
    public void Dispose_WithoutPooling_RemovesTheDatabaseAndItsWalAndShmFiles()
    {
        const string filePrefix = "dispose-test-";
        var db = new TempSqliteDatabase(filePrefix, pooling: false);
        string dirName = System.IO.Path.GetFileName(System.IO.Path.GetDirectoryName(db.Path)!);
        Assert.StartsWith(Prefix + Environment.ProcessId + "-", dirName);
        Assert.StartsWith(filePrefix, System.IO.Path.GetFileName(db.Path));

        using (var connection = new SqliteConnection(db.ConnectionString))
        {
            connection.Open();
            Exec(connection, "PRAGMA journal_mode=WAL");
            Exec(connection, "CREATE TABLE t (id INTEGER PRIMARY KEY, v TEXT)");
            Exec(connection, "INSERT INTO t (v) VALUES ('x')");
            // Still open: the WAL sidecar exists while the connection holds the database.
            Assert.True(File.Exists(db.Path));
            Assert.True(File.Exists(db.Path + "-wal"));
            Assert.True(File.Exists(db.Path + "-shm"));
        }

        db.Dispose();

        Assert.False(File.Exists(db.Path));
        Assert.False(File.Exists(db.Path + "-wal"));
        Assert.False(File.Exists(db.Path + "-shm"));
        Assert.False(File.Exists(db.Path + "-journal"));
    }

    private static void Exec(SqliteConnection connection, string sql)
    {
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    /// <summary>Creates a directory holding a file; a non-null <paramref name="writeTimeUtc"/> is applied after the file exists.</summary>
    private static string MakeDir(string root, string name, DateTime? writeTimeUtc)
    {
        string dir = System.IO.Path.Combine(root, name);
        Directory.CreateDirectory(dir);
        File.WriteAllText(System.IO.Path.Combine(dir, "x.db"), "x");
        if (writeTimeUtc is { } time)
        {
            Directory.SetLastWriteTimeUtc(dir, time);
        }

        return dir;
    }

    private static int DeadPid()
    {
        for (int pid = int.MaxValue - 1; pid > int.MaxValue - 100000; pid--)
        {
            try
            {
                using Process process = Process.GetProcessById(pid);
            }
            catch (ArgumentException)
            {
                return pid;
            }
        }

        throw new InvalidOperationException("no unused pid found");
    }
}
