using Druk;
using Druk.Fonts;
using Ziarno.Verification;

internal static class TwoColumns
{
    // One fixed template with equally wide columns and a gutter down the middle.
    // The question identifies a service before we inspect any proposed answer.
    public static bool Check()
    {
        var order = new Document
        {
            Font = Liberation.Sans,
            Title = "Order breakdown",
            Language = "en-GB",
            Page = new() { Width = 480, Height = 260, Margins = new(32) },
            Style = new() { Size = 12 },
            Body =
            [
                new Row(Item("Printing", "EUR 680"), Item("Delivery", "EUR 550")) { Gap = 40, SpaceBefore = 14 },
            ],
        };
        if (order.ToPdf() is not PdfResult.Done { Pages: 1, Replaced.Count: 0, Shortened.Count: 0 } pdf
            || Skan.Document.Read(pdf.Bytes, new() { Words = true }) is not Skan.ReadResult.Done { Document: var doc }
            || doc.Pages is not [{ Number: 1, NeedsOcr: false } page])
            return false;

        // Decline to choose a column for a missing or repeated label.
        if (ReadColumn(doc, "Storage") is not null || ReadColumn(doc, "Charge") is not null
            || ReadColumn(doc, "Delivery") is not { } delivery || ReadColumn(doc, "Printing") is not { } printing)
            return false;

        var entirePage = new SourcePage(1, string.Join(" ", page.Words.Select(w => w.Text)));
        const string swapped = "Delivery costs EUR 680. Printing costs EUR 550.";
        var both = AnswerVerifier.VerifyPages(swapped, [entirePage]);
        if (both.Claims.Count != 2 || !both.AllSupported
            || !Supported("Delivery costs EUR 550.", delivery) || !Supported("Printing costs EUR 680.", printing)
            || !Flagged("Delivery costs EUR 680.", delivery, "680") || !Flagged("Printing costs EUR 550.", printing, "550"))
            return false;

        Console.WriteLine("Two columns: the whole page accepted the swapped amounts. The delivery column flagged EUR 680.");
        return true;
    }

    private static Column Item(string service, string amount) => new(
        new Heading(2, service) { Style = new() { Bold = true, Size = 15 } },
        new Paragraph($"Charge {amount}") { SpaceBefore = 12 });

    private static bool Supported(string answer, SourcePage source)
    {
        var result = AnswerVerifier.VerifyPages(answer, [source]);
        return result.Claims.Count == 1 && result.AllSupported;
    }

    private static bool Flagged(string answer, SourcePage source, string amount)
    {
        var result = AnswerVerifier.VerifyPages(answer, [source]);
        return result.Claims.Count == 1 && result.Unsupported.ToArray() is [var issue]
            && issue.Text.Contains(amount, StringComparison.Ordinal);
    }

    private static SourcePage? ReadColumn(Skan.Document doc, string service)
    {
        var labels = doc.Locate(service);
        if (!labels.IsComplete || labels is not [{ Areas: [{ Page: 1, Bounds: var label }] }])
            return null;

        var page = doc.Pages[0];
        var middle = page.Width / 2;
        bool OnOneSide(Skan.Bounds b) => b.Left >= 0 && b.Left < b.Right && b.Right <= page.Width
            && (b.Right <= middle || b.Left >= middle);
        if (!OnOneSide(label) || page.Words.Any(w => !OnOneSide(w.Bounds)))
            return null;

        var left = label.Right <= middle;
        var words = page.Words.Where(w => (w.Bounds.Right <= middle) == left);
        var text = string.Join(" ", words.Select(w => w.Text));
        return string.IsNullOrWhiteSpace(text) ? null : new SourcePage(1, text);
    }
}
