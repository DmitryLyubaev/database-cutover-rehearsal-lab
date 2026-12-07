using System.Data;
using Microsoft.Data.SqlClient;

namespace Cutover;

internal sealed class SqlServerOrders(string name)
{
    private const string Server =
        "Server=127.0.0.1,11433;User ID=sa;Password=CutoverLab_Source1!;Encrypt=True;TrustServerCertificate=True;Pooling=False";

    public async Task InitializeAsync()
    {
        await using (var master = await OpenAsync("master"))
        {
            // The database name is generated locally from a GUID.
            await ExecuteAsync(master, $"CREATE DATABASE [{name}];");
            await ExecuteAsync(master, $"ALTER DATABASE [{name}] SET ALLOW_SNAPSHOT_ISOLATION ON;");
            await ExecuteAsync(master, $"ALTER DATABASE [{name}] SET CHANGE_TRACKING = ON " +
                "(CHANGE_RETENTION = 2 DAYS, AUTO_CLEANUP = ON);");
        }

        await using var db = await OpenAsync();
        await ExecuteAsync(db, """
            CREATE TABLE dbo.Orders (
                OrderId int NOT NULL PRIMARY KEY,
                Status varchar(16) NOT NULL,
                Total decimal(12,2) NOT NULL
            );
            ALTER TABLE dbo.Orders ENABLE CHANGE_TRACKING;
            INSERT INTO dbo.Orders VALUES (101, 'open', 24.50), (102, 'paid', 15.00), (103, 'open', 18.25);
            """);
    }

    public async Task DropAsync()
    {
        await using var master = await OpenAsync("master");
        await ExecuteAsync(master, $"DROP DATABASE IF EXISTS [{name}];");
    }

    internal async Task<SqlConnection> OpenAsync(string? database = null)
    {
        var connection = new SqlConnection($"{Server};Database={database ?? name}");
        try
        {
            await connection.OpenAsync();
            return connection;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    public async Task<SourceSnapshot> SnapshotAsync(long? after = null, Func<Task>? afterVersionRead = null)
    {
        await using var db = await OpenAsync();
        await using var transaction = (SqlTransaction)await db.BeginTransactionAsync(IsolationLevel.Snapshot);
        await using var versionCommand = new SqlCommand(
            """
            SELECT CHANGE_TRACKING_MIN_VALID_VERSION(OBJECT_ID('dbo.Orders')), CHANGE_TRACKING_CURRENT_VERSION();
            """, db, transaction);
        long version;
        await using (var versions = await versionCommand.ExecuteReaderAsync())
        {
            await versions.ReadAsync();
            if (versions.IsDBNull(0) || versions.IsDBNull(1))
                throw new InvalidOperationException("Change Tracking is unavailable for dbo.Orders.");

            var minimum = versions.GetInt64(0);
            version = versions.GetInt64(1);
            if (after is long checkpoint && (checkpoint < minimum || checkpoint > version))
                throw new InvalidOperationException(
                    $"Invalid checkpoint {checkpoint}. Valid range is {minimum} to {version}. Rebuild the baseline.");
        }

        if (afterVersionRead is not null)
            await afterVersionRead();

        const string baseline = "SELECT OrderId, Status, Total FROM dbo.Orders ORDER BY OrderId;";
        const string delta = """
            SELECT changes.OrderId, orders.Status, orders.Total
            FROM CHANGETABLE(CHANGES dbo.Orders, @after) AS changes
            LEFT JOIN dbo.Orders AS orders ON orders.OrderId = changes.OrderId AND changes.SYS_CHANGE_OPERATION <> 'D'
            WHERE changes.SYS_CHANGE_VERSION <= @through
            ORDER BY changes.OrderId;
            """;
        using var command = new SqlCommand(after is null ? baseline : delta, db, transaction);
        if (after is long fromVersion)
        {
            command.Parameters.Add("@after", SqlDbType.BigInt).Value = fromVersion;
            command.Parameters.Add("@through", SqlDbType.BigInt).Value = version;
        }

        var changes = new List<Change>();
        await using (var rows = await command.ExecuteReaderAsync())
        {
            while (await rows.ReadAsync())
            {
                var id = rows.GetInt32(0);
                var order = rows.IsDBNull(1) ? null : new Order(id, rows.GetString(1), rows.GetDecimal(2));
                changes.Add(new Change(id, order));
            }
        }

        await transaction.CommitAsync();
        return new SourceSnapshot(version, changes);
    }

    public async Task<IAsyncDisposable> PauseWritesAsync()
    {
        var db = await OpenAsync();
        try
        {
            var transaction = (SqlTransaction)await db.BeginTransactionAsync();
            await LockWriterAsync(db, transaction);
            return new WritePause(db, transaction);
        }
        catch
        {
            await db.DisposeAsync();
            throw;
        }
    }

    public async Task WriteAsync(string sql)
    {
        await using var db = await OpenAsync();
        await using var transaction = (SqlTransaction)await db.BeginTransactionAsync();
        await LockWriterAsync(db, transaction);
        await using var command = new SqlCommand(sql, db, transaction);
        await command.ExecuteNonQueryAsync();
        await transaction.CommitAsync();
    }

    private static async Task LockWriterAsync(SqlConnection db, SqlTransaction transaction)
    {
        await using var command = new SqlCommand("""
            DECLARE @result int;
            EXEC @result = sys.sp_getapplock @Resource = 'cutover-demo-writer',
                @LockMode = 'Exclusive', @LockOwner = 'Transaction', @LockTimeout = 0;
            SELECT @result;
            """, db, transaction);
        if ((int)(await command.ExecuteScalarAsync())! < 0)
            throw new InvalidOperationException("Demo writes are paused or another demo writer is active.");
    }

    private static async Task ExecuteAsync(SqlConnection db, string sql)
    {
        await using var command = new SqlCommand(sql, db);
        await command.ExecuteNonQueryAsync();
    }

    private sealed class WritePause(SqlConnection db, SqlTransaction transaction) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            try
            {
                await transaction.DisposeAsync();
            }
            finally
            {
                await db.DisposeAsync();
            }
        }
    }
}
