using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using TeamsGateway.Gateway.Data;

namespace TeamsGateway.Gateway.UnitTests;

/// <summary>A separate in-memory SQLite DB per test (it lives as long as the connection is open), used as an IDbContextFactory. The schema comes from the real migrations.</summary>
public sealed class TestDb : IDbContextFactory<GatewayDbContext>, IDisposable
{
    private readonly SqliteConnection? _connection;
    private readonly string? _path;
    private readonly DbContextOptions<SqliteGatewayDbContext> _options;

    public TestDb(bool migrate = true)
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();
        _options = new DbContextOptionsBuilder<SqliteGatewayDbContext>().UseSqlite(_connection).Options;
        if (migrate)
            DataExtensions.MigrateAsync(this, CancellationToken.None).GetAwaiter().GetResult();
    }

    private TestDb(string path)
    {
        _path = path;
        // No pooling: the file has to be deletable when the test ends
        _options = new DbContextOptionsBuilder<SqliteGatewayDbContext>().UseSqlite($"Data Source={path};Pooling=False").Options;
        DataExtensions.MigrateAsync(this, CancellationToken.None).GetAwaiter().GetResult();
    }

    /// <summary>
    /// A DB in a temporary file, where each context opens its own connection, as in production. Concurrency tests need this one: all contexts of the in-memory
    /// version share a connection, and a connection can't be used by several threads at once.
    /// </summary>
    public static TestDb OnDisk() => new(Path.Combine(Path.GetTempPath(), $"teams-gateway-test-{Guid.NewGuid():N}.db"));

    public GatewayDbContext CreateDbContext() => new SqliteGatewayDbContext(_options);

    public void Dispose()
    {
        _connection?.Dispose();
        if (_path is not null)
            foreach (var file in new[] { _path, _path + "-wal", _path + "-shm", _path + "-journal" })
                File.Delete(file);
    }
}
