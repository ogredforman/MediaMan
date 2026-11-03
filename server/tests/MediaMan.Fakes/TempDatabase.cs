using MediaMan.Data;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;

namespace MediaMan.Fakes;

/// <summary>A migrated SQLite file in a per-test temp directory, deleted on dispose.</summary>
public sealed class TempDatabase : IAsyncDisposable
{
    public static readonly byte[] TestKey = [.. Enumerable.Range(0, AesGcmSecretProtector.KeySizeBytes).Select(i => (byte)i)];

    // One shared protector: the EF model is cached per protector instance.
    private static readonly AesGcmSecretProtector _sharedProtector = new(TestKey);

    private readonly string _directory;

    private TempDatabase(string directory)
    {
        _directory = directory;
        Path = System.IO.Path.Combine(directory, "mediaman.db");
        Protector = _sharedProtector;
    }

    public string Path { get; }

    public ISecretProtector Protector { get; }

    public static async Task<TempDatabase> CreateMigratedAsync(CancellationToken cancellationToken)
    {
        var db = CreateEmpty();
        await using var context = db.CreateContext();
        await context.Database.MigrateAsync(cancellationToken);
        return db;
    }

    public static TempDatabase CreateEmpty()
    {
        var directory = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "mediaman-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        return new TempDatabase(directory);
    }

    public MediaManDbContext CreateContext(ISecretProtector? protector = null) =>
        new(MediaManDb.CreateOptions(Path), protector ?? Protector);

    /// <summary>A plain connection with none of MediaMan's pragmas, to see what is actually on disk.</summary>
    public SqliteConnection OpenRawConnection()
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Path, Pooling = false }.ToString());
        connection.Open();
        return connection;
    }

    /// <summary>
    /// Closes the pooled connections to the database at <paramref name="databasePath"/> and only those; clearing every pool
    /// would close connections that tests running alongside are using.
    /// </summary>
    public static void ClearPool(string databasePath)
    {
        using var connection = new SqliteConnection(RelationalOptionsExtension.Extract(MediaManDb.CreateOptions(databasePath)).ConnectionString);
        SqliteConnection.ClearPool(connection);
    }

    public ValueTask DisposeAsync()
    {
        ClearPool(Path);
        Directory.Delete(_directory, recursive: true);
        return ValueTask.CompletedTask;
    }
}
