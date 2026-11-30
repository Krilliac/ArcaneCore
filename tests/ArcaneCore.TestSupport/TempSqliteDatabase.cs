using System.Diagnostics;
using Microsoft.Data.Sqlite;

namespace ArcaneCore.TestSupport;

/// <summary>
/// A scratch SQLite database file for one test fixture. Pooled SQLite handles (the Microsoft.Data.Sqlite static pool) outlive
/// the fixture's service provider, and SQLite on Windows opens files without FILE_SHARE_DELETE, so a plain delete at dispose
/// usually fails. This helper does not call <see cref="SqliteConnection.ClearAllPools"/> mid-run because that checkpoints other test
/// classes' WAL files (some older fixtures still call it themselves). Instead the files live in one per-process directory (<c>arcanecore-sqlite-&lt;pid&gt;-&lt;guid8&gt;</c>): dispose
/// deletes what it can, and whatever stayed locked is removed when the process exits (after releasing every pool). A
/// directory left behind by a killed test host is swept by the next process that uses this helper, once its pid is gone and
/// the directory has not been written for six hours. A directory's write time only changes when files are created or deleted in
/// it, so the six hour guard is a margin, not proof that a run is still live.
/// </summary>
public sealed class TempSqliteDatabase : IDisposable
{
    private const string DirectoryPrefix = "arcanecore-sqlite-";

    private static readonly TimeSpan StaleAfter = TimeSpan.FromHours(6);

    private static readonly Lazy<string> ProcessDirectory = new(InitProcessDirectory, LazyThreadSafetyMode.ExecutionAndPublication);

    public TempSqliteDatabase(string prefix, bool pooling = true)
    {
        // Idempotent: recreates the directory if a temp cleaner removed it mid-run.
        Directory.CreateDirectory(ProcessDirectory.Value);
        Path = System.IO.Path.Combine(ProcessDirectory.Value, prefix + Guid.NewGuid().ToString("N") + ".db");
        ConnectionString = "Data Source=" + Path + (pooling ? string.Empty : ";Pooling=False");
    }

    public string Path { get; }

    public string ConnectionString { get; }

    public void Dispose()
    {
        foreach (string file in new[] { Path, Path + "-wal", Path + "-shm", Path + "-journal" })
        {
            try
            {
                File.Delete(file);
            }
            catch (IOException)
            {
                // Locked by a pooled handle; the process-exit cleanup removes the directory.
            }
            catch (UnauthorizedAccessException)
            {
                // Locked or read-only; the process-exit cleanup removes the directory.
            }
        }
    }

    private static string InitProcessDirectory()
    {
        string root = System.IO.Path.GetTempPath();
        SweepStale(root, DateTime.UtcNow);

        string directory = System.IO.Path.Combine(
            root,
            DirectoryPrefix + Environment.ProcessId + "-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(directory);
        AppDomain.CurrentDomain.ProcessExit += (_, _) => CleanupAtExit(directory);
        return directory;
    }

    private static void CleanupAtExit(string directory)
    {
        try
        {
            SqliteConnection.ClearAllPools();
        }
        catch (Exception)
        {
            // Process-exit handler: any pool fault must not stop the directory delete below or surface at shutdown.
        }

        // File by file: a recursive Directory.Delete stops at the first file a still-open handle holds and leaves every file after it
        // (a full World run kept 61 of its databases that way). A file that stays locked is left for a later run's sweep.
        try
        {
            foreach (string file in Directory.EnumerateFiles(directory))
            {
                try
                {
                    File.Delete(file);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Still held by a connection that was in use at exit; the next run's sweep removes the directory.
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The directory is already gone or unreadable: nothing more to clean here.
        }

        TryDeleteDirectory(directory);
    }

    /// <summary>Deletes stale per-process directories under <paramref name="root"/>; returns how many were deleted.</summary>
    internal static int SweepStale(string root, DateTime utcNow)
    {
        int deleted = 0;
        try
        {
            foreach (string directory in Directory.EnumerateDirectories(root, DirectoryPrefix + "*"))
            {
                string name = System.IO.Path.GetFileName(directory);
                string rest = name[DirectoryPrefix.Length..];
                int dash = rest.IndexOf('-');
                if (dash <= 0 || !int.TryParse(rest.AsSpan(0, dash), out int pid) || pid <= 0)
                {
                    continue;
                }

                // Both conditions: a pid from another PID namespace sharing /tmp (a container) looks gone while its owner still runs,
                // and on Linux deleting its open database would succeed. A live run keeps its directory's write time fresh.
                if (!IsProcessGone(pid) || utcNow - Directory.GetLastWriteTimeUtc(directory) < StaleAfter)
                {
                    continue;
                }

                if (TryDeleteDirectory(directory))
                {
                    deleted++;
                }
            }
        }
        catch (IOException)
        {
            // Enumeration or timestamp read failed; the sweep is best effort.
        }
        catch (UnauthorizedAccessException)
        {
            // Enumeration or timestamp read denied; the sweep is best effort.
        }

        return deleted;
    }

    private static bool IsProcessGone(int pid)
    {
        try
        {
            using Process process = Process.GetProcessById(pid);
            return process.HasExited;
        }
        catch (ArgumentException)
        {
            return true;
        }
        catch (Exception)
        {
            // Any other failure (for example access denied): treat the process as alive, the conservative answer.
            return false;
        }
    }

    private static bool TryDeleteDirectory(string directory)
    {
        try
        {
            Directory.Delete(directory, recursive: true);
            return true;
        }
        catch (IOException)
        {
            // Still locked or in use; a later process retries.
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            // Still locked or read-only; a later process retries.
            return false;
        }
    }
}
