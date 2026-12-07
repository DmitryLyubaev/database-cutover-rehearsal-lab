using Cutover;

if (args is not ["rehearse"])
{
    Console.Error.WriteLine("Usage: Cutover.Cli rehearse");
    return 2;
}

try
{
    await using var lab = await Lab.CreateAsync();
    await Rehearsal.RunAsync(lab, Console.Out);
    return 0;
}
catch (Exception error)
{
    Console.Error.WriteLine($"Rehearsal stopped: {error.Message}");
    return 1;
}
