using Ziarno.Verification;

internal static class CheckSet
{
    // Hand-edited texts isolate the verification step from model behavior.
    private sealed class Edit(string label, string source, string from, string to, string? control = null)
    {
        public string Label { get; } = label;
        public string Source { get; } = source;
        public string Original { get; } = control ?? source;
        public string Modified { get; } = Change(control ?? source, from, to);

        private static string Change(string original, string from, string to)
        {
            var start = original.IndexOf(from, StringComparison.Ordinal);
            if (start < 0 || start != original.LastIndexOf(from, StringComparison.Ordinal) || from == to)
                throw new InvalidOperationException("Each edit needs a unique match and a replacement.");
            return original.Replace(from, to, StringComparison.Ordinal);
        }
    }

    private static readonly Edit[] Edits =
    [
        new("deadline", "Payment is due within 14 days of delivery.", "two weeks", "7 days", "Please pay within two weeks of delivery."),
        new("deadline", "The warranty lasts 24 months.", "24 months", "24 days"),
        new("deadline", "Service resumes within two weeks.", "two weeks", "three weeks"),
        new("deadline", "Termin zapłaty wynosi 21 dni.", "21 dni", "8 dni"),

        new("amount", "Total: EUR 1,230.00.", "1,230", "1,320", "The total is EUR 1,230."),
        new("amount", "Delivery costs USD 125.", "USD", "EUR"),
        new("amount", "Account balance: -325.00 EUR.", "-325.00", "325.00"),
        new("amount", "Do zapłaty: 1 800 zł.", "1 800", "1 080"),

        new("date/time", "Delivery date: 4 December 2026.", "2026-12-04", "2026-12-14", "Delivery: 2026-12-04."),
        new("date/time", "Invoice date: 2026-03-19.", "03-19", "03-29"),
        new("date/time", "The meeting begins at 14:30.", "14:30", "15:30"),
        new("date/time", "Odbiór nastąpi 18 maja 2026 r.", "18 maja", "18 marca"),

        new("quote", "The notice reads \"Return the signed copy by post\".", "by post", "by email"),
        new("quote", "The policy says \"The buyer pays the transport costs\".", "buyer", "seller"),
        new("quote", "The invoice says \"Payment is due before dispatch\".", "before", "after"),
        new("quote", "W umowie zapisano „wymagana jest zgoda pisemna”.", "pisemna", "ustna"),

        // The replacement is already in the document. Presence alone cannot prove its role.
        new("role", "Rent: EUR 950. Deposit: EUR 650.", "950. Deposit: EUR 650", "650. Deposit: EUR 950"),
        new("role", "Pay in 14 days. Return goods in 30 days.", "14 days. Return goods in 30", "30 days. Return goods in 14"),
        new("role", "Delivery: 10 May 2026. Inspection: 12 May 2026.", "10 May 2026. Inspection: 12", "12 May 2026. Inspection: 10"),
        new("role", "Oddział A: 120 osób. Oddział B: 150 osób.", "120 osób. Oddział B: 150", "150 osób. Oddział B: 120"),

        // These edits may leave the verifier with no checkable claim at all.
        new("coverage", "The package contains 3 copies.", "3", "5"),
        new("coverage", "The customer must sign the order.", "must", "must not"),
        new("coverage", "Ship to London.", "London", "Lisbon"),
        new("coverage", "Wymagana jest zgoda.", "Wymagana", "Niewymagana"),
    ];

    public static void Run()
    {
        var results = Edits.Select(edit =>
        {
            var original = AnswerVerifier.Verify(edit.Original, [edit.Source]);
            var changed = AnswerVerifier.Verify(edit.Modified, [edit.Source]);
            return (edit.Label, Original: Outcome(original), Edited: Outcome(changed));
        }).ToArray();

        Console.WriteLine("case\tgroup\toriginal\tedited");
        for (var i = 0; i < results.Length; i++)
        {
            var item = results[i];
            Console.WriteLine($"{i + 1}\t{item.Label}\t{item.Original}\t{item.Edited}");
        }
        Console.WriteLine($"Pairs: {results.Length}.");
        Console.WriteLine("group\toriginal\tedited\tcount");
        foreach (var group in results.GroupBy(r => r))
            Console.WriteLine($"{group.Key.Label}\t{group.Key.Original}\t{group.Key.Edited}\t{group.Count()}");
    }

    private static string Outcome(Ziarno.Verification.AnswerCheck check) =>
        check.NothingChecked ? "no claims" : check.AllSupported ? "supported" : "warning";
}
