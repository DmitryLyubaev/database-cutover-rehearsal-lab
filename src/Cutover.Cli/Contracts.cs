namespace Cutover;

internal sealed record Order(int Id, string Status, decimal Total);
internal sealed record Change(int Id, Order? Row);
internal sealed record SourceSnapshot(long Version, IReadOnlyList<Change> Changes);
internal sealed record Diff(int Id, Order? Source, Order? Target);
internal sealed record Gate(long SourceVersion, long? Checkpoint,
    IReadOnlyList<Order> Source, IReadOnlyList<Order> Target, IReadOnlyList<Diff> Differences)
{
    public bool CanSwitch => SourceVersion == Checkpoint && Differences.Count == 0;
}
