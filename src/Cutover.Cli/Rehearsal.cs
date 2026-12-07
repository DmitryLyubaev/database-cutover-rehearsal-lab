namespace Cutover;

internal static class Rehearsal
{
    public static async Task RunAsync(Lab lab, TextWriter output)
    {
        var reader = new DemoReader(lab);
        await ShowReadAsync(output, "Initial", reader);
        var baseline = await lab.BaselineAsync();
        var baselineState = await lab.ReadTargetAsync();
        await output.WriteLineAsync($"Baseline committed | checkpoint={baseline} | rows={baselineState.Orders.Count}");

        await lab.ApplyDemoChangesAsync();
        var catchUp = await lab.CatchUpAsync();
        await output.WriteLineAsync($"Catch-up committed | checkpoint={catchUp} | insert=104 update=101 delete=102");

        await lab.ApplyFinalChangeAsync();
        await using (await lab.PauseWritesAsync())
        {
            var final = await lab.CatchUpAsync();
            await output.WriteLineAsync($"Source writes paused | final checkpoint={final}");

            await lab.SeedDriftAsync();
            var blocked = await lab.ReconcileAsync();
            if (reader.TrySwitch(blocked) || blocked.Differences.Count != 2)
                throw new InvalidOperationException("Expected exactly two mismatches to stop the cutover.");
            await ShowDecisionAsync(output, blocked, reader);
            await ShowReadAsync(output, "After gate failure", reader);

            await lab.RepairAsync(blocked);
            var repaired = await lab.ReconcileAsync();
            if (!reader.TrySwitch(repaired))
                throw new InvalidOperationException("Reconciliation still fails after repair. Keep reading SQL Server.");
            await ShowDecisionAsync(output, repaired, reader);
            await ShowReadAsync(output, "After cutover", reader);

            reader.Fallback();
            await ShowReadAsync(output, "Fallback", reader);
        }
        await output.WriteLineAsync("Source writes resumed.");
    }

    private static async Task ShowDecisionAsync(TextWriter output, Gate gate, DemoReader reader)
    {
        var decision = gate.CanSwitch ? "GO" : "NO-GO";
        var sourceTotal = gate.Source.Sum(order => order.Total);
        var targetTotal = gate.Target.Sum(order => order.Total);
        var totals = sourceTotal == targetTotal ? "totals match" : "totals differ";
        await output.WriteLineAsync($"{decision} | {totals} | {gate.Differences.Count} mismatched rows | reader={reader.Engine}");
        await output.WriteLineAsync(FormattableString.Invariant(
            $"  source rows={gate.Source.Count} total={sourceTotal:F2} version={gate.SourceVersion} | target rows={gate.Target.Count} total={targetTotal:F2} checkpoint={gate.Checkpoint}"));
        foreach (var diff in gate.Differences)
            await output.WriteLineAsync($"  order={diff.Id} | source={Describe(diff.Source)} | target={Describe(diff.Target)}");
    }

    private static async Task ShowReadAsync(TextWriter output, string phase, DemoReader reader)
    {
        var orders = await reader.ReadAsync();
        var detail = string.Join(", ", orders.Select(order => $"{order.Id}:{Describe(order)}"));
        await output.WriteLineAsync($"{phase} | reader={reader.Engine} | orders={detail}");
    }

    private static string Describe(Order? order) => order is null
        ? "missing"
        : FormattableString.Invariant($"{order.Status}/{order.Total:F2}");
}

internal sealed class DemoReader(Lab lab)
{
    private bool onTarget;
    public string Engine => onTarget ? "PostgreSQL" : "SQL Server";

    public bool TrySwitch(Gate gate)
    {
        onTarget = gate.CanSwitch;
        return onTarget;
    }

    public void Fallback() => onTarget = false;

    public Task<IReadOnlyList<Order>> ReadAsync() =>
        onTarget ? lab.ReadTargetAsReaderAsync() : lab.ReadSourceAsync();
}
