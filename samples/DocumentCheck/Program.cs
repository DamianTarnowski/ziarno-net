using Druk;
using Druk.Fonts;
using Kadr;
using Ziarno.Verification;

if (args.Length > 1 || (args.Length == 1 && !args[0].EndsWith(".pdf", StringComparison.OrdinalIgnoreCase)))
{
    return Fail("Pass no arguments or a single path ending in .pdf.");
}

const string Terms = "Payment is due within 14 days of delivery.";
const string Total = "Total: EUR 1,230.00";
var ink = Colour.Hex("#14364B");
var logo = MakeLogo(ink);
if (logo is not PhotoResult.Done { Width: 96, Height: 96, Output: PhotoOutput.Png } png)
{
    return Fail($"Expected a 96 x 96 PNG from Kadr. Received {logo}.");
}

var order = new Document
{
    Font = Liberation.Sans,
    Title = "Order confirmation",
    Language = "en-GB",
    Page = new() { Width = 420, Height = 360, Margins = new(32) },
    Style = new() { Colour = ink, Size = 12 },
    Body =
    [
        new Image(Picture.Load(png.Bytes)) { Width = 48, Description = "Sunrise over the sea" },
        new Paragraph("SEABOARD PRESS") { SpaceBefore = 8, Style = new() { Bold = true, Size = 10 } },
        new Heading(1, "Order confirmation") { SpaceBefore = 15, Style = new() { Size = 24 } },
        new Paragraph("Printing and delivery of bound reports.") { SpaceBefore = 10 },
        new Paragraph(Terms) { SpaceBefore = 8 },
        new Frame(new Paragraph(Total) { Style = new() { Size = 18, Bold = true } })
        {
            SpaceBefore = 20,
            Padding = new(14),
            Background = Colour.Hex("#E1F3EE"),
        },
    ],
};

var printed = order.ToPdf();
if (printed is not PdfResult.Done { Pages: 1, Replaced.Count: 0, Shortened.Count: 0 } pdf)
{
    return Fail($"Expected one complete PDF page from Druk. Received {printed}.");
}

var read = Skan.Document.Read(pdf.Bytes, new() { PictureData = true });
if (read is not Skan.ReadResult.Done { Document: var document })
{
    return Fail($"Skan could not read the PDF. Received {read}.");
}
if (document.Pages is not [{ Number: 1, NeedsOcr: false }] || !document.Locate("14 days").Any(hit => hit.Page == 1))
{
    return Fail("Could not locate the payment term on the PDF's only page.");
}
if (!document.Blocks.OfType<Skan.Picture>().Any(picture =>
    Photo.Inspect(picture.Data.Span) is { Width: 96, Height: 96, Format: PhotoFormat.Png }))
{
    return Fail("The PDF did not yield the expected logo.");
}

Console.WriteLine("Read one PDF page and recovered the 96 x 96 PNG.");

// Both libraries confirmed a single page, so all extracted text belongs to page 1.
// Keep the original order as a control and change one field at a time.
SourcePage[] pages = [new(1, document.ToText())];
string original = $"{Terms} {Total}";
var good = AnswerVerifier.VerifyPages(original, pages);
Console.WriteLine($"Original: {good.Describe()}");
if (good.NothingChecked || !good.AllSupported || good.Claims.Count != 2 || good.Claims.Any(c => c.Page != 1))
{
    return Fail("Expected two supported claims on page 1.");
}

if (!DetectChange("Changed deadline", "14 days", "7 days") || !DetectChange("Changed currency", "EUR", "USD"))
{
    return Fail("Expected only the changed value to be flagged.");
}

if (!TwoColumns.Check())
{
    return Fail("Expected delivery and printing to have separate supporting amounts.");
}

if (args.Length == 1)
{
    try
    {
        using var output = new FileStream(args[0], FileMode.CreateNew, FileAccess.Write);
        output.Write(pdf.Bytes);
    }
    catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
    {
        return Fail($"Could not create the PDF. {error.Message}");
    }
    Console.WriteLine($"Saved {args[0]}");
}
return 0;

bool DetectChange(string label, string from, string to)
{
    var edited = original.Replace(from, to, StringComparison.Ordinal);
    var check = AnswerVerifier.VerifyPages(edited, pages);
    Console.WriteLine($"{label}: {check.Describe()}");
    return check.Claims.Count == 2 && check.Unsupported.ToArray() is [var issue]
        && issue.Text.Contains(to, StringComparison.Ordinal);
}

static int Fail(string message)
{
    Console.Error.WriteLine(message);
    return 1;
}

// Draw the mark at twice the target size so the resize smooths the edges.
static PhotoResult MakeLogo(Colour ink)
{
    const int Side = 192;
    var rgb = new byte[Side * Side * 3];
    var sun = Colour.Hex("#FFB653");
    var water = Colour.Hex("#42CCB3");
    var i = 0;
    for (var y = -Side / 2; y < Side / 2; y++)
    {
        for (var x = -Side / 2; x < Side / 2; x++)
        {
            var colour = (x * x + y * y) switch
            {
                > 94 * 94 => Colour.White,
                _ when y >= 4 => (y - 4) % 22 < 9 ? water : ink,
                _ when x * x + (y + 6) * (y + 6) <= 48 * 48 => sun,
                _ => ink,
            };
            rgb[i++] = colour.Red;
            rgb[i++] = colour.Green;
            rgb[i++] = colour.Blue;
        }
    }

    return Photo.Process(new PhotoPixels(rgb, Side, Side, PhotoPixelFormat.Rgb),
        new PhotoRequest { Width = Side / 2, Output = PhotoOutput.Png });
}
