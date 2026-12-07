namespace Cutover;

internal sealed class Lab(SqlServerOrders source, PostgresOrders target) : IAsyncDisposable
{
    internal SqlServerOrders Source => source;
    internal PostgresOrders Target => target;

    public static async Task<Lab> CreateAsync()
    {
        var name = $"cutover_{Guid.NewGuid():N}";
        var lab = new Lab(new SqlServerOrders(name), new PostgresOrders(name));
        try
        {
            await lab.Source.InitializeAsync();
            await lab.Target.InitializeAsync();
            return lab;
        }
        catch (Exception initializationError)
        {
            try
            {
                await lab.DisposeAsync();
            }
            catch (Exception cleanupError)
            {
                throw new AggregateException(
                    $"Could not initialize or clean up the isolated lab {name}.", initializationError, cleanupError);
            }
            throw;
        }
    }

    public Task<long> BaselineAsync(Action? afterFirstWrite = null) =>
        target.SyncAsync(source, baseline: true, afterFirstWrite);

    public Task<long> CatchUpAsync(Action? afterFirstWrite = null) =>
        target.SyncAsync(source, baseline: false, afterFirstWrite);

    public Task ApplyDemoChangesAsync() => source.WriteAsync("""
        UPDATE dbo.Orders SET Status = 'paid' WHERE OrderId = 101;
        DELETE FROM dbo.Orders WHERE OrderId = 102;
        INSERT INTO dbo.Orders VALUES (104, 'open', 31.25);
        """);

    public Task ApplyFinalChangeAsync() =>
        source.WriteAsync("UPDATE dbo.Orders SET Status = 'shipped' WHERE OrderId = 103;");

    public Task<IAsyncDisposable> PauseWritesAsync() => source.PauseWritesAsync();
    public Task SeedDriftAsync() => target.SeedDriftAsync();
    public Task RepairAsync(Gate gate) => target.RepairAsync(gate);
    public Task<(long? Version, IReadOnlyList<Order> Orders)> ReadTargetAsync() => target.InspectAsync();
    public Task<IReadOnlyList<Order>> ReadTargetAsReaderAsync() => target.ReadAsReaderAsync();

    public async Task<IReadOnlyList<Order>> ReadSourceAsync() =>
        (await source.SnapshotAsync()).Changes.Select(change => change.Row!).ToArray();

    public async Task<Gate> ReconcileAsync()
    {
        var sourceState = await source.SnapshotAsync();
        var targetState = await target.InspectAsync();
        var sourceRows = sourceState.Changes.ToDictionary(change => change.Id, change => change.Row!);
        var targetRows = targetState.Orders.ToDictionary(order => order.Id);
        var differences = new List<Diff>();
        foreach (var id in sourceRows.Keys.Union(targetRows.Keys).Order())
        {
            sourceRows.TryGetValue(id, out var expected);
            targetRows.TryGetValue(id, out var actual);
            if (expected != actual)
                differences.Add(new Diff(id, expected, actual));
        }

        return new Gate(sourceState.Version, targetState.Version, sourceRows.Values.ToArray(),
            targetState.Orders, differences);
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            await target.DropAsync();
        }
        finally
        {
            await source.DropAsync();
        }
    }
}
