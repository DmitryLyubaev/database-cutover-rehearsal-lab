using Cutover;
using Npgsql;
using Xunit;

namespace Cutover.Tests;

public sealed class RehearsalTests
{
    [Fact]
    public async Task InterruptedBaselineRollsBackRowsAndVersionAndCanBeRetried()
    {
        await using var lab = await Lab.CreateAsync();

        await Assert.ThrowsAsync<IOException>(() => lab.BaselineAsync(Interrupt));
        var rolledBack = await lab.ReadTargetAsync();
        Assert.Null(rolledBack.Version);
        Assert.Empty(rolledBack.Orders);

        var version = await lab.BaselineAsync();
        Assert.Equal(version, await lab.BaselineAsync());
        var committed = await lab.ReadTargetAsync();
        Assert.Equal(version, committed.Version);
        Assert.Equal([new(101, "open", 24.50m), new(102, "paid", 15.00m), new(103, "open", 18.25m)],
            committed.Orders);
    }

    [Fact]
    public async Task CatchUpPropagatesInsertUpdateAndDeleteAndCanBeRetried()
    {
        await using var lab = await Lab.CreateAsync();
        var baseline = await lab.BaselineAsync();
        await lab.ApplyDemoChangesAsync();

        var version = await lab.CatchUpAsync();
        Assert.True(version > baseline);
        Assert.Equal(version, await lab.CatchUpAsync());
        var committed = await lab.ReadTargetAsync();
        Assert.Equal(version, committed.Version);
        Assert.Equal([new(101, "paid", 24.50m), new(103, "open", 18.25m), new(104, "open", 31.25m)],
            committed.Orders);
    }

    [Fact]
    public async Task InterruptedCatchUpPreservesThePreviousRowsAndCheckpoint()
    {
        await using var lab = await Lab.CreateAsync();
        await lab.BaselineAsync();
        var previous = await lab.ReadTargetAsync();
        await lab.ApplyDemoChangesAsync();

        await Assert.ThrowsAsync<IOException>(() => lab.CatchUpAsync(Interrupt));
        var rolledBack = await lab.ReadTargetAsync();
        Assert.Equal(previous.Version, rolledBack.Version);
        Assert.Equal(previous.Orders, rolledBack.Orders);

        Assert.True(await lab.CatchUpAsync() > previous.Version);
        Assert.True((await lab.ReconcileAsync()).CanSwitch);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InvalidCheckpointStopsBeforeChangingDestination(bool future)
    {
        await using var lab = await Lab.CreateAsync();
        var version = await lab.BaselineAsync();
        if (future)
        {
            await using var db = await lab.Target.OpenAsync();
            await using var set = new NpgsqlCommand($"UPDATE {lab.Target.Checkpoint} SET version = $1;", db);
            set.Parameters.Add(new NpgsqlParameter<long> { TypedValue = version + 100 });
            await set.ExecuteNonQueryAsync();
        }
        else
        {
            // Advance the source beyond the saved version before flushing its tracking history.
            await lab.ApplyDemoChangesAsync();
            await lab.Source.WriteAsync("TRUNCATE TABLE dbo.Orders;");
        }
        var previous = await lab.ReadTargetAsync();

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => lab.CatchUpAsync());
        Assert.Contains("checkpoint", error.Message, StringComparison.OrdinalIgnoreCase);
        var stopped = await lab.ReadTargetAsync();
        Assert.Equal(previous.Version, stopped.Version);
        Assert.Equal(previous.Orders, stopped.Orders);
        Assert.False((await lab.ReconcileAsync()).CanSwitch);
    }

    [Fact]
    public async Task EqualTotalsWithTwoBadRowsBlockCutoverUntilBothRowsAreRepaired()
    {
        await using var lab = await Lab.CreateAsync();
        await lab.BaselineAsync();
        await lab.SeedDriftAsync();

        var blocked = await lab.ReconcileAsync();
        Assert.Equal(blocked.Source.Sum(row => row.Total), blocked.Target.Sum(row => row.Total));
        Assert.Equal([101, 103], blocked.Differences.Select(diff => diff.Id));
        Assert.False(blocked.CanSwitch);

        await lab.RepairAsync(blocked);
        Assert.True((await lab.ReconcileAsync()).CanSwitch);
    }

    [Fact]
    public async Task PauseRejectsDemoWritesAndDisposalLetsThemResume()
    {
        await using var lab = await Lab.CreateAsync();
        await using (await lab.PauseWritesAsync())
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => lab.ApplyDemoChangesAsync());
        }

        await lab.ApplyDemoChangesAsync();
        await lab.BaselineAsync();
        Assert.Equal([101, 103, 104], (await lab.ReadTargetAsync()).Orders.Select(row => row.Id));
    }

    [Fact]
    public async Task PostgresReaderCanSelectButCannotUpdateOrders()
    {
        await using var lab = await Lab.CreateAsync();
        await lab.BaselineAsync();

        Assert.Equal(3, (await lab.ReadTargetAsReaderAsync()).Count);
        await using var db = await lab.Target.OpenAsync(reader: true);
        await using var update = new NpgsqlCommand($"UPDATE {lab.Target.Orders} SET total = 0 WHERE id = 101;", db);
        var error = await Assert.ThrowsAsync<PostgresException>(() => update.ExecuteNonQueryAsync());
        Assert.Equal("42501", error.SqlState);
    }

    [Fact]
    public async Task RehearsalKeepsSourceOnFailureAndShowsCutoverAndFallback()
    {
        await using var lab = await Lab.CreateAsync();
        using var output = new StringWriter();

        await Rehearsal.RunAsync(lab, output);

        var transcript = output.ToString();
        Assert.Contains("NO-GO | totals match | 2 mismatched rows | reader=SQL Server", transcript);
        Assert.Contains("After gate failure | reader=SQL Server | orders=101:paid/24.50, 103:shipped/18.25, 104:open/31.25", transcript);
        Assert.Contains("GO | totals match | 0 mismatched rows | reader=PostgreSQL", transcript);
        Assert.Contains("After cutover | reader=PostgreSQL | orders=101:paid/24.50, 103:shipped/18.25, 104:open/31.25", transcript);
        Assert.Contains("Fallback | reader=SQL Server", transcript);
        var target = await lab.ReadTargetAsync();
        Assert.Equal([new(101, "paid", 24.50m), new(103, "shipped", 18.25m), new(104, "open", 31.25m)],
            target.Orders);
    }

    [Fact]
    public async Task BaselineVersionAndRowsUseTheSameSnapshotDuringSourceWrites()
    {
        await using var lab = await Lab.CreateAsync();
        var snapshot = await lab.Source.SnapshotAsync(afterVersionRead: lab.ApplyDemoChangesAsync);

        Assert.Equal([101, 102, 103], snapshot.Changes.Select(change => change.Id));
        Assert.Equal("open", snapshot.Changes[0].Row?.Status);
        var delta = await lab.Source.SnapshotAsync(snapshot.Version);
        Assert.True(delta.Version > snapshot.Version);
        Assert.Equal([101, 102, 104], delta.Changes.Select(change => change.Id));
        Assert.Null(delta.Changes[1].Row);
    }

    private static void Interrupt() => throw new IOException("Simulated interruption after the first destination write.");
}
