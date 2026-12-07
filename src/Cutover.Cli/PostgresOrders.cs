using System.Data;
using Npgsql;

namespace Cutover;

internal sealed class PostgresOrders(string schema)
{
    private const string Server = "Host=127.0.0.1;Port=15432;Database=cutover";
    private const string Migrator = Server + ";Username=cutover_migrator;Password=CutoverLab_Target1!";
    private const string Reader = Server + ";Username=cutover_reader;Password=CutoverLab_Reader1!";
    internal string Orders => $"{schema}.orders";
    internal string Checkpoint => $"{schema}.checkpoint";

    public async Task InitializeAsync()
    {
        await using var db = await OpenAsync();
        await using var command = new NpgsqlCommand($"""
            CREATE SCHEMA {schema};
            CREATE TABLE {Orders} (id integer PRIMARY KEY, status varchar(16) NOT NULL, total numeric(12,2) NOT NULL);
            CREATE TABLE {Checkpoint} (
                singleton boolean PRIMARY KEY CHECK (singleton),
                version bigint NOT NULL
            );
            GRANT USAGE ON SCHEMA {schema} TO cutover_reader;
            GRANT SELECT ON {Orders} TO cutover_reader;
            """, db);
        await command.ExecuteNonQueryAsync();
    }

    public async Task DropAsync()
    {
        await using var db = await OpenAsync();
        await using var command = new NpgsqlCommand($"DROP SCHEMA IF EXISTS {schema} CASCADE;", db);
        await command.ExecuteNonQueryAsync();
    }

    internal async Task<NpgsqlConnection> OpenAsync(bool reader = false)
    {
        var db = new NpgsqlConnection(reader ? Reader : Migrator);
        try
        {
            await db.OpenAsync();
            return db;
        }
        catch
        {
            await db.DisposeAsync();
            throw;
        }
    }

    public async Task<long> SyncAsync(SqlServerOrders source, bool baseline, Action? afterFirstWrite)
    {
        await using var db = await OpenAsync();
        await using var transaction = await db.BeginTransactionAsync();
        await LockCheckpointAsync(db, transaction);
        var previous = await ReadCheckpointAsync(db, transaction);
        if (baseline && previous is long completed)
        {
            await transaction.CommitAsync();
            return completed;
        }
        if (!baseline && previous is null)
            throw new InvalidOperationException("No checkpoint found. Run the baseline first.");

        var batch = await source.SnapshotAsync(previous);
        foreach (var change in batch.Changes)
        {
            await ApplyAsync(db, transaction, change);
            afterFirstWrite?.Invoke();
            afterFirstWrite = null;
        }

        await using var checkpoint = new NpgsqlCommand($"""
            INSERT INTO {Checkpoint} (singleton, version) VALUES (true, $1)
            ON CONFLICT (singleton) DO UPDATE SET version = EXCLUDED.version;
            """, db, transaction);
        checkpoint.Parameters.Add(new NpgsqlParameter<long> { TypedValue = batch.Version });
        await checkpoint.ExecuteNonQueryAsync();
        await transaction.CommitAsync();
        return batch.Version;
    }

    public async Task<(long? Version, IReadOnlyList<Order> Orders)> InspectAsync()
    {
        await using var db = await OpenAsync();
        await using var transaction = await db.BeginTransactionAsync(IsolationLevel.RepeatableRead);
        var state = (await ReadCheckpointAsync(db, transaction), await ReadOrdersAsync(db, transaction));
        await transaction.CommitAsync();
        return state;
    }

    public async Task<IReadOnlyList<Order>> ReadAsReaderAsync()
    {
        await using var db = await OpenAsync(reader: true);
        return await ReadOrdersAsync(db);
    }

    public async Task SeedDriftAsync()
    {
        await using var db = await OpenAsync();
        await using var command = new NpgsqlCommand($"""
            UPDATE {Orders} SET total = total + CASE WHEN id = 101 THEN 0.01 ELSE -0.01 END
            WHERE id IN (101, 103);
            """, db);
        await command.ExecuteNonQueryAsync();
    }

    public async Task RepairAsync(Gate gate)
    {
        await using var db = await OpenAsync();
        await using var transaction = await db.BeginTransactionAsync();
        await LockCheckpointAsync(db, transaction);
        if (await ReadCheckpointAsync(db, transaction) != gate.SourceVersion)
            throw new InvalidOperationException("Repair requires the target checkpoint to match the paused source version.");

        foreach (var diff in gate.Differences)
            await ApplyAsync(db, transaction, new Change(diff.Id, diff.Source));
        await transaction.CommitAsync();
    }

    private async Task LockCheckpointAsync(NpgsqlConnection db, NpgsqlTransaction transaction)
    {
        // This also serializes first imports when the checkpoint row does not exist yet.
        await using var command = new NpgsqlCommand($"LOCK TABLE {Checkpoint} IN EXCLUSIVE MODE;", db, transaction);
        await command.ExecuteNonQueryAsync();
    }

    private async Task<long?> ReadCheckpointAsync(NpgsqlConnection db, NpgsqlTransaction transaction)
    {
        await using var command = new NpgsqlCommand($"SELECT version FROM {Checkpoint} WHERE singleton;", db, transaction);
        return (long?)await command.ExecuteScalarAsync();
    }

    private async Task<IReadOnlyList<Order>> ReadOrdersAsync(NpgsqlConnection db, NpgsqlTransaction? transaction = null)
    {
        await using var command = new NpgsqlCommand($"SELECT id, status, total FROM {Orders} ORDER BY id;", db, transaction);
        await using var rows = await command.ExecuteReaderAsync();
        var orders = new List<Order>();
        while (await rows.ReadAsync())
            orders.Add(new Order(rows.GetInt32(0), rows.GetString(1), rows.GetDecimal(2)));
        return orders;
    }

    private async Task ApplyAsync(NpgsqlConnection db, NpgsqlTransaction transaction, Change change)
    {
        var sql = change.Row is null
            ? $"DELETE FROM {Orders} WHERE id = $1;"
            : $"""
                INSERT INTO {Orders} (id, status, total) VALUES ($1, $2, $3)
                ON CONFLICT (id) DO UPDATE SET status = EXCLUDED.status, total = EXCLUDED.total;
                """;
        await using var command = new NpgsqlCommand(sql, db, transaction);
        command.Parameters.Add(new NpgsqlParameter<int> { TypedValue = change.Id });
        if (change.Row is Order row)
        {
            command.Parameters.Add(new NpgsqlParameter<string> { TypedValue = row.Status });
            command.Parameters.Add(new NpgsqlParameter<decimal> { TypedValue = row.Total });
        }
        await command.ExecuteNonQueryAsync();
    }
}
