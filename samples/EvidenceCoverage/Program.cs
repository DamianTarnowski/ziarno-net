using Ziarno.Verification;

// Decide which passages the question needs before looking at the search results.
Console.WriteLine("How much does delivery cost, and when is payment due?");
var price = new Passage("order-A", "offer", 1, "Delivery costs EUR 550.");
const string Lead = "For all printed copies delivered to the address listed in the offer,";
var terms = new Passage("order-A", "amendment", 2, $"{Lead} payment is due within 14 days.");
Passage[] required = [price, terms];

if (!ValidChecklist(required) || ValidChecklist([]) || ValidChecklist([price, price])
    || ValidChecklist([price, price with { Text = "DELIVERY  costs EUR 550." }])
    || ValidChecklist([price with { Text = "550" }]) || ValidChecklist([terms with { Page = 0 }])
    || ValidChecklist([price with { Text = " " }]) || ValidChecklist([terms with { Text = "Payment ... days." }]))
{
    Console.Error.WriteLine("The checklist must contain distinct, continuous quotations.");
    return 1;
}

// A duplicate consumes a place. A matching sentence on the wrong page cannot fill the gap.
var amendment = terms with { Text = $"{Lead}\npayment is due within 14 days." };
Passage[] results = [price, price, amendment with { Page = 1 }, amendment];
int failures = 0;
Console.WriteLine($"{"Selection",-22} {"Top",4} {"Price rank",12} {"Terms rank",12}  Covered");
Show("No space", results, 0, null, null);
Show("Duplicate", results, 2, 1, null);
Show("Wrong page", results, 3, 1, null);
Show("All four", results, 4, 1, 4);
Show("Reordered", [price, amendment, price, results[2]], 2, 1, 2);
Show("Another order", [price, amendment with { Order = "order-B" }], 2, 1, null);
Show("Another document", [price, amendment with { Document = "draft" }], 2, 1, null);
Show("Cut short", [price, terms with { Text = Lead }], 2, 1, null);
Show("Split across results", [price, terms with { Text = Lead }, terms with { Text = "Payment is due within 14 days." }],
    3, 1, null);

// The price is supported with either selection. Neither check asks why the deadline is absent.
foreach (int top in new[] { 2, 4 })
{
    var check = AnswerVerifier.Verify(price.Text, [.. results.Take(top).Select(p => p.Text)]);
    Console.WriteLine($"Price alone, top {top}: {check.Describe()}");
    if (check.Claims is not [{ Kind: ClaimKind.Number, Supported: true }])
        failures++;
}
return failures == 0 ? 0 : 1;

void Show(string name, Passage[] ranked, int top, int? expectedPrice, int? expectedTerms)
{
    var ranks = required.Select(need => FirstRank(need, ranked, top)).ToArray();
    int covered = ranks.Count(rank => rank.HasValue);
    Console.WriteLine($"{name,-22} {top,4} {ranks[0]?.ToString() ?? "-",12} {ranks[1]?.ToString() ?? "-",12}  {covered}/{required.Length}");
    if (ranks[0] != expectedPrice || ranks[1] != expectedTerms)
    {
        Console.Error.WriteLine($"Unexpected evidence for {name}.");
        failures++;
    }
}

static int? FirstRank(Passage need, Passage[] ranked, int top)
{
    ArgumentOutOfRangeException.ThrowIfNegative(top);
    for (int i = 0; i < Math.Min(top, ranked.Length); i++)
    {
        var hit = ranked[i];
        if (hit.Order == need.Order && hit.Document == need.Document && hit.Page == need.Page
            && AnswerVerifier.LocateQuote(need.Text, hit.Text).Found)
            return i + 1;
    }
    return null;
}

static bool ValidChecklist(Passage[] needs)
{
    var seen = new HashSet<Passage>();
    foreach (var need in needs)
    {
        var text = string.Join(" ", need.Text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (need.Page < 1 || string.IsNullOrWhiteSpace(need.Order) || string.IsNullOrWhiteSpace(need.Document)
            || text.Count(char.IsLetter) < 3 || text.Contains("...", StringComparison.Ordinal) || text.Contains('…')
            || !seen.Add(need with { Text = text.ToUpperInvariant() }))
            return false;
    }
    return needs.Length > 0;
}

internal sealed record Passage(string Order, string Document, int Page, string Text);
