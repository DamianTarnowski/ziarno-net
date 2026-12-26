using System.Globalization;
using Ziarno;
using Ziarno.Budgets;

// No provider, network or credentials. All amounts are illustrative inputs to the budget.
CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
if (args is ["--help"] or ["-h"])
{
    Console.WriteLine("Run both timelines with dotnet run, or choose a minute with dotnet run -- 5.");
    return 0;
}

if (args.Length == 0)
{
    await ShowAsync(4);
    Console.WriteLine();
    await ShowAsync(5);
    return 0;
}

if (args is [var input] && int.TryParse(input, NumberStyles.None, CultureInfo.InvariantCulture, out var minute)
    && minute is >= 0 and <= 60)
{
    await ShowAsync(minute);
    return 0;
}

Console.Error.WriteLine("Choose one whole minute from 0 to 60, or omit it to compare minutes 4 and 5.");
return 2;

static async Task ShowAsync(int minute)
{
    var clock = new DemoClock();
    var ledger = new InMemoryLlmBudget(new BudgetLimits(TenantDaily: 1.00m), clock);
    ILlmBudget budget = ledger;
    var payer = new BudgetSubject("shop", "alex");

    void Show(string label) => Console.WriteLine($"{label,-26} {ledger.Spent(payer.Tenant).Today,5:F2}");
    BudgetRequest Estimate(string job, decimal amount) => new(payer, job, "example", amount, "USD");

    Console.WriteLine($"Minute {minute} | daily limit USD 1.00");
    Console.WriteLine("Event                      USD in use");

    var first = await budget.ReserveAsync(Estimate("summary", 0.20m), default);
    await budget.SettleAsync(first, 0.20m, default);
    Show("First job settled");

    var request = Estimate("export", 0.60m) with { TimeToLive = TimeSpan.FromMinutes(5) };
    var pending = await budget.ReserveAsync(request, default);
    var state = budget.ExportDurableState(pending)
        ?? throw new InvalidOperationException("This sample needs durable reservations.");
    Show("Export reserved");
    clock.Advance(minutes: minute);
    Show("Before the next job");

    // Try to reserve another 0.35. Only the budget decides whether there is room.
    try
    {
        var next = await budget.ReserveAsync(Estimate("caption", 0.35m), default);
        Show("Caption reserved");
        await budget.SettleAsync(next, 0.25m, default);
        Show("Caption settled");
    }
    catch (LlmException error) when (error.Kind == LlmErrorKind.BudgetExceeded)
    {
        Show("Caption refused");
    }

    // A real charge can arrive after the estimate has been released.
    var export = budget.RestoreDurableReservation(request, state)
        ?? throw new InvalidOperationException("Cannot restore the export.");
    var outcome = await budget.SettleDurableAsync(export, 0.40m, default);
    Show("Export settled");
    Console.WriteLine($"  {outcome}");
    var duplicate = await budget.SettleDurableAsync(pending, 0.40m, default);
    Show("Same receipt again");
    Console.WriteLine($"  {duplicate}");
}

internal sealed class DemoClock : TimeProvider
{
    private DateTimeOffset _now = new(2026, 5, 4, 8, 0, 0, TimeSpan.Zero);

    public override DateTimeOffset GetUtcNow() => _now;
    public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
    public void Advance(int minutes) => _now = _now.AddMinutes(minutes);
}
