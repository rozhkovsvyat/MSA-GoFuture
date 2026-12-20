using GoFuture.Poc;

var scenarios = Scenarios.All(new DateTimeOffset(2026, 12, 17, 12, 0, 0, TimeSpan.Zero));

if (args is ["--list"])
{
    foreach (var scenario in scenarios) Console.WriteLine($"{scenario.Id}\t{scenario.Name}");
    return 0;
}

// --sabotage <id> подменяет защищённый прогон выбранного сценария прогоном без защиты.
// Так проверяется, что сама проверка умеет покраснеть: PoC обязан завершиться с кодом 1.
var sabotage = args is ["--sabotage", var chosen] ? chosen : null;
if (sabotage is not null && scenarios.All(scenario => scenario.Id != sabotage))
{
    Console.Error.WriteLine($"Неизвестный сценарий: {sabotage}. Список: --list");
    return 2;
}

foreach (var scenario in scenarios)
{
    // Каждый сценарий запускается дважды: с защитой инвариант держится, без неё нарушается.
    // Если оба прогона дают одинаковый итог, проверка ничего не доказывает.
    if (!scenario.Run(scenario.Id != sabotage))
    {
        Console.Error.WriteLine($"PoC FAILED: {scenario.Id}: инвариант нарушен — {scenario.Name}");
        return 1;
    }
    if (scenario.Run(false))
    {
        Console.Error.WriteLine($"PoC FAILED: {scenario.Id}: прогон без защиты не отличается — {scenario.Name}");
        return 1;
    }
}

Console.WriteLine($"PoC OK: сценариев — {scenarios.Count}; без своей защиты каждый краснеет");
foreach (var group in scenarios.GroupBy(scenario => scenario.Group))
{
    Console.WriteLine(group.Key);
    foreach (var scenario in group) Console.WriteLine($"- {scenario.Id}: {scenario.Name}");
}
return 0;
