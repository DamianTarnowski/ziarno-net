using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Ziarno.Verification;

/// <summary>
/// Normalized rectangle of a fragment's position on a PDF page in a top-left coordinate system (<c>[0, 1]</c>),
/// independent of DPI, the CropBox origin and page rotation. It can be used directly to highlight quotes
/// in a PDF viewer (PDF.js / Canvas / SVG).
/// </summary>
public sealed record PdfBoundingBox
{
    private const double Tolerance = 1e-6;

    public PdfBoundingBox(double left, double top, double width, double height)
    {
        if (!double.IsFinite(left) || left < -Tolerance || left > 1.0 + Tolerance)
        {
            throw new ArgumentOutOfRangeException(nameof(left), left, "Left must be in the range [0, 1].");
        }

        if (!double.IsFinite(top) || top < -Tolerance || top > 1.0 + Tolerance)
        {
            throw new ArgumentOutOfRangeException(nameof(top), top, "Top must be in the range [0, 1].");
        }

        if (!double.IsFinite(width) || width < -Tolerance || width > 1.0 + Tolerance)
        {
            throw new ArgumentOutOfRangeException(nameof(width), width, "Width must be in the range [0, 1].");
        }

        if (!double.IsFinite(height) || height < -Tolerance || height > 1.0 + Tolerance)
        {
            throw new ArgumentOutOfRangeException(nameof(height), height, "Height must be in the range [0, 1].");
        }

        var clampedLeft = Math.Clamp(left, 0.0, 1.0);
        var clampedTop = Math.Clamp(top, 0.0, 1.0);
        var rawWidth = Math.Max(0.0, width);
        var rawHeight = Math.Max(0.0, height);
        if (clampedLeft + rawWidth > 1.0 + Tolerance)
        {
            throw new ArgumentOutOfRangeException(nameof(width), width, "Left + Width must not exceed 1.");
        }

        if (clampedTop + rawHeight > 1.0 + Tolerance)
        {
            throw new ArgumentOutOfRangeException(nameof(height), height, "Top + Height must not exceed 1.");
        }

        Left = clampedLeft;
        Top = clampedTop;
        Width = Math.Min(rawWidth, 1.0 - clampedLeft);
        Height = Math.Min(rawHeight, 1.0 - clampedTop);
    }

    public double Left { get; }

    public double Top { get; }

    public double Width { get; }

    public double Height { get; }

    [JsonIgnore]
    public double Right => Math.Min(1.0, Left + Width);

    [JsonIgnore]
    public double Bottom => Math.Min(1.0, Top + Height);

    [JsonIgnore]
    public double Area => Width * Height;

    /// <summary>The smallest rectangle that contains both given rectangles.</summary>
    public static PdfBoundingBox Union(PdfBoundingBox first, PdfBoundingBox second)
    {
        ArgumentNullException.ThrowIfNull(first);
        ArgumentNullException.ThrowIfNull(second);
        var left = Math.Min(first.Left, second.Left);
        var top = Math.Min(first.Top, second.Top);
        var right = Math.Max(first.Right, second.Right);
        var bottom = Math.Max(first.Bottom, second.Bottom);
        return new PdfBoundingBox(left, top, Math.Max(0.0, right - left), Math.Max(0.0, bottom - top));
    }

    /// <summary>The smallest rectangle that contains all elements of the collection (null for an empty collection).</summary>
    public static PdfBoundingBox? UnionAll(IEnumerable<PdfBoundingBox> boxes)
    {
        ArgumentNullException.ThrowIfNull(boxes);
        PdfBoundingBox? acc = null;
        foreach (var box in boxes)
        {
            ArgumentNullException.ThrowIfNull(box);
            acc = acc is null ? box : Union(acc, box);
        }

        return acc;
    }

    /// <summary>
    /// Converts a rectangle from the standard PDF coordinate system (origin in the bottom-left corner of the page, in points)
    /// to the normalized top-left system <c>[0, 1]</c>, clipping it to the <c>CropBox</c> and applying the page rotation
    /// (<c>0</c>, <c>90</c>, <c>180</c>, <c>270</c> degrees clockwise).
    /// </summary>
    public static PdfBoundingBox FromPdfCoordinates(
        double left,
        double bottom,
        double right,
        double top,
        double pageLeft,
        double pageBottom,
        double pageWidth,
        double pageHeight,
        int rotationDegrees = 0)
    {
        if (!double.IsFinite(pageWidth) || pageWidth <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(pageWidth), pageWidth, "The page width must be a finite positive number.");
        }

        if (!double.IsFinite(pageHeight) || pageHeight <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(pageHeight), pageHeight, "The page height must be a finite positive number.");
        }

        if (!double.IsFinite(left) || !double.IsFinite(bottom) || !double.IsFinite(right) || !double.IsFinite(top)
            || !double.IsFinite(pageLeft) || !double.IsFinite(pageBottom))
        {
            throw new ArgumentOutOfRangeException(nameof(left), "PDF coordinates must be finite.");
        }

        var rotation = ((rotationDegrees % 360) + 360) % 360;
        if (rotation is not (0 or 90 or 180 or 270))
        {
            throw new ArgumentOutOfRangeException(nameof(rotationDegrees), rotationDegrees, "The PDF page rotation must be a multiple of 90 degrees.");
        }

        var minX = Math.Min(left, right);
        var maxX = Math.Max(left, right);
        var minY = Math.Min(bottom, top);
        var maxY = Math.Max(bottom, top);

        var pageTop = pageBottom + pageHeight;

        var u0 = Math.Clamp((minX - pageLeft) / pageWidth, 0.0, 1.0);
        var u1 = Math.Clamp((maxX - pageLeft) / pageWidth, 0.0, 1.0);
        var v0 = Math.Clamp((pageTop - maxY) / pageHeight, 0.0, 1.0);
        var v1 = Math.Clamp((pageTop - minY) / pageHeight, 0.0, 1.0);

        var (rl, rt, rr, rb) = rotation switch
        {
            90 => (1.0 - v1, u0, 1.0 - v0, u1),
            180 => (1.0 - u1, 1.0 - v1, 1.0 - u0, 1.0 - v0),
            270 => (v0, 1.0 - u1, v1, 1.0 - u0),
            _ => (u0, v0, u1, v1),
        };

        return new PdfBoundingBox(rl, rt, Math.Max(0.0, rr - rl), Math.Max(0.0, rb - rt));
    }

    /// <summary>Compact, reflection-free (Native AOT) serialization of a list of rectangles as the JSON array <c>[[l,t,w,h],...]</c>.</summary>
    public static string? SerializeList(IReadOnlyList<PdfBoundingBox>? boxes)
    {
        if (boxes is null || boxes.Count == 0)
        {
            return null;
        }

        using var ms = new MemoryStream(boxes.Count * 40);
        using (var writer = new Utf8JsonWriter(ms))
        {
            WriteList(writer, boxes);
        }

        return Encoding.UTF8.GetString(ms.GetBuffer(), 0, checked((int)ms.Length));
    }

    /// <summary>Writes a list of rectangles as the JSON array <c>[[l,t,w,h],...]</c> to an existing <see cref="Utf8JsonWriter"/>.</summary>
    public static void WriteList(Utf8JsonWriter writer, IReadOnlyList<PdfBoundingBox> boxes)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(boxes);
        writer.WriteStartArray();
        for (var i = 0; i < boxes.Count; i++)
        {
            var box = boxes[i] ?? throw new ArgumentException("An element of the PdfBoundingBox list must not be null.", nameof(boxes));
            // Edges are rounded so that l + w <= 1 and t + h <= 1 always hold after rounding (no float error > 1 + 1e-6).
            var left = Math.Round(box.Left, 6);
            var top = Math.Round(box.Top, 6);
            var maxWidth = Math.Max(0.0, Math.Round(1.0 - left, 6));
            var maxHeight = Math.Max(0.0, Math.Round(1.0 - top, 6));
            var width = Math.Min(Math.Round(box.Width, 6), maxWidth);
            var height = Math.Min(Math.Round(box.Height, 6), maxHeight);
            writer.WriteStartArray();
            writer.WriteNumberValue(left);
            writer.WriteNumberValue(top);
            writer.WriteNumberValue(width);
            writer.WriteNumberValue(height);
            writer.WriteEndArray();
        }

        writer.WriteEndArray();
    }

    /// <summary>Deserializes the compact JSON array <c>[[l,t,w,h],...]</c> without reflection (Native AOT).</summary>
    public static IReadOnlyList<PdfBoundingBox>? DeserializeList(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(json);
            return ReadList(doc.RootElement);
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException("Invalid JSON format of the PdfBoundingBox list.", ex);
        }
    }

    /// <summary>Reads the compact JSON array <c>[[l,t,w,h],...]</c> from a <see cref="JsonElement"/>.</summary>
    public static IReadOnlyList<PdfBoundingBox>? ReadList(JsonElement element)
    {
        if (element.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            return null;
        }

        if (element.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidDataException("The PdfBoundingBox list must be a JSON array.");
        }

        var count = element.GetArrayLength();
        if (count == 0)
        {
            return null;
        }

        var list = new PdfBoundingBox[count];
        var index = 0;
        foreach (var item in element.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Array || item.GetArrayLength() != 4)
            {
                throw new InvalidDataException("Every PdfBoundingBox rectangle in JSON must have exactly 4 coordinates [l, t, w, h].");
            }

            if (item[0].ValueKind != JsonValueKind.Number
                || item[1].ValueKind != JsonValueKind.Number
                || item[2].ValueKind != JsonValueKind.Number
                || item[3].ValueKind != JsonValueKind.Number)
            {
                throw new InvalidDataException("The coordinates of a PdfBoundingBox rectangle in JSON must be numbers.");
            }

            try
            {
                list[index++] = new PdfBoundingBox(
                    item[0].GetDouble(),
                    item[1].GetDouble(),
                    item[2].GetDouble(),
                    item[3].GetDouble());
            }
            catch (Exception ex) when (ex is ArgumentOutOfRangeException or FormatException or InvalidOperationException)
            {
                throw new InvalidDataException("Invalid coordinates of a PdfBoundingBox rectangle in JSON.", ex);
            }
        }

        return Array.AsReadOnly(list);
    }
}

/// <summary>
/// Links a UTF-16 span (<see cref="Start"/>, <see cref="Length"/>) in the page text with its normalized
/// rectangle on the PDF page (<see cref="Box"/>).
/// </summary>
public sealed record TextSpanBox
{
    public TextSpanBox(int start, int length, PdfBoundingBox box)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(start);
        ArgumentOutOfRangeException.ThrowIfLessThan(length, 1);
        ArgumentNullException.ThrowIfNull(box);
        Start = start;
        Length = length;
        Box = box;
    }

    public int Start { get; }

    public int Length { get; }

    public PdfBoundingBox Box { get; }

    [JsonIgnore]
    public int End => checked(Start + Length);
}

/// <summary>Page of a source document with a full map of character/word positions (<see cref="SpanBoxes"/>).</summary>
public sealed record SourcePageLayout
{
    public SourcePageLayout(int page, string text, IReadOnlyList<TextSpanBox> spanBoxes)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(page, 1);
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(spanBoxes);
        var copy = new TextSpanBox[spanBoxes.Count];
        for (var i = 0; i < spanBoxes.Count; i++)
        {
            var span = spanBoxes[i] ?? throw new ArgumentException("An element of SpanBoxes must not be null.", nameof(spanBoxes));
            if ((long)span.Start + span.Length > text.Length)
            {
                throw new ArgumentOutOfRangeException(nameof(spanBoxes),
                    string.Create(CultureInfo.InvariantCulture, $"The TextSpanBox span [{span.Start}, {(long)span.Start + span.Length}) goes beyond the length of the page text ({text.Length})."));
            }

            copy[i] = span;
        }

        Page = page;
        Text = text;
        SpanBoxes = Array.AsReadOnly(copy);
    }

    public int Page { get; }

    public string Text { get; }

    public IReadOnlyList<TextSpanBox> SpanBoxes { get; }

    public bool Equals(SourcePageLayout? other) =>
        other is not null
        && Page == other.Page
        && string.Equals(Text, other.Text, StringComparison.Ordinal)
        && SpanBoxes.SequenceEqual(other.SpanBoxes);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(Page);
        hash.Add(Text, StringComparer.Ordinal);
        foreach (var item in SpanBoxes)
        {
            hash.Add(item);
        }

        return hash.ToHashCode();
    }
}

/// <summary>Highlight of a matched fragment on one PDF page: the overall bounding box and separate line rectangles.</summary>
public sealed record PageHighlightBox
{
    public PageHighlightBox(int page, PdfBoundingBox boundingBox, IReadOnlyList<PdfBoundingBox> lineBoxes)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(page, 1);
        ArgumentNullException.ThrowIfNull(boundingBox);
        ArgumentNullException.ThrowIfNull(lineBoxes);
        if (lineBoxes.Count == 0)
        {
            throw new ArgumentException("PageHighlightBox requires at least one line rectangle.", nameof(lineBoxes));
        }

        var copy = new PdfBoundingBox[lineBoxes.Count];
        for (var i = 0; i < lineBoxes.Count; i++)
        {
            copy[i] = lineBoxes[i] ?? throw new ArgumentException("An element of LineBoxes must not be null.", nameof(lineBoxes));
        }

        Page = page;
        BoundingBox = boundingBox;
        LineBoxes = Array.AsReadOnly(copy);
    }

    public int Page { get; }

    public PdfBoundingBox BoundingBox { get; }

    public IReadOnlyList<PdfBoundingBox> LineBoxes { get; }

    public bool Equals(PageHighlightBox? other) =>
        other is not null
        && Page == other.Page
        && Equals(BoundingBox, other.BoundingBox)
        && LineBoxes.SequenceEqual(other.LineBoxes);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(Page);
        hash.Add(BoundingBox);
        foreach (var box in LineBoxes)
        {
            hash.Add(box);
        }

        return hash.ToHashCode();
    }
}

/// <summary>
/// Result of visually locating a quote on PDF pages (<see cref="AnswerVerifier.LocateQuoteBoxes"/>):
/// the exact text result <see cref="Quote"/> and the merged line rectangles per page (<see cref="Highlights"/>).
/// </summary>
public sealed record QuoteBoxLocation
{
    public QuoteBoxLocation(QuoteLocation quote, IReadOnlyList<PageHighlightBox> highlights)
    {
        ArgumentNullException.ThrowIfNull(quote);
        ArgumentNullException.ThrowIfNull(highlights);
        var copy = new PageHighlightBox[highlights.Count];
        for (var i = 0; i < highlights.Count; i++)
        {
            copy[i] = highlights[i] ?? throw new ArgumentException("An element of Highlights must not be null.", nameof(highlights));
        }

        Quote = quote;
        Highlights = Array.AsReadOnly(copy);
    }

    public QuoteLocation Quote { get; }

    public IReadOnlyList<PageHighlightBox> Highlights { get; }

    /// <summary>Whether the quote was located and at least one highlight rectangle was determined.</summary>
    public bool HasBoxes => Quote.Found && Highlights.Count > 0;

    public bool Equals(QuoteBoxLocation? other) =>
        other is not null
        && Equals(Quote, other.Quote)
        && Highlights.SequenceEqual(other.Highlights);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(Quote);
        foreach (var h in Highlights)
        {
            hash.Add(h);
        }

        return hash.ToHashCode();
    }
}

public static partial class AnswerVerifier
{
    /// <summary>
    /// Locates a quote on PDF pages with a map of rectangles (<see cref="SourcePageLayout"/>) and returns the merged
    /// line rectangles on every page it covers. Supports single-line quotes, multi-line quotes, quotes with an ellipsis
    /// and quotes that cross a page boundary.
    /// </summary>
    public static QuoteBoxLocation LocateQuoteBoxes(
        string? quote,
        IReadOnlyList<SourcePageLayout> pages,
        QuoteLocateOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(pages);
        if (pages.Count == 0)
        {
            return new QuoteBoxLocation(QuoteLocation.NotFound, []);
        }

        var seenPages = new HashSet<int>(pages.Count);
        var sourcePages = new SourcePage[pages.Count];
        var globalStarts = new int[pages.Count];
        var cursor = 0;
        for (var i = 0; i < pages.Count; i++)
        {
            var layout = pages[i] ?? throw new ArgumentException("An element of pages must not be null.", nameof(pages));
            if (!seenPages.Add(layout.Page))
            {
                throw new ArgumentException($"Duplicate page number {layout.Page} in SourcePageLayout.", nameof(pages));
            }

            if (i > 0)
            {
                cursor += 2; // "\n\n" added by SourceText.CreateForQuotes(pages)
            }

            globalStarts[i] = cursor;
            sourcePages[i] = new SourcePage(layout.Page, layout.Text);
            cursor += layout.Text.Length;
        }

        var location = LocateQuote(quote, sourcePages, options);
        if (!location.Found)
        {
            return new QuoteBoxLocation(location, []);
        }

        var ranges = new List<(int Start, int End)>();
        if (location.Segments is { Count: > 0 } segments)
        {
            foreach (var seg in segments)
            {
                ranges.Add((seg.Start, seg.Start + seg.Length));
            }
        }
        else
        {
            ranges.Add((location.Start, location.Start + location.Length));
        }

        var highlights = new List<PageHighlightBox>();
        for (var i = 0; i < pages.Count; i++)
        {
            var layout = pages[i];
            if (layout.SpanBoxes.Count == 0)
            {
                continue;
            }

            var pageGlobalStart = globalStarts[i];
            var pageGlobalEnd = pageGlobalStart + layout.Text.Length;
            List<PdfBoundingBox>? pageLineBoxes = null;

            foreach (var (segStart, segEnd) in ranges)
            {
                var overlapStart = Math.Max(segStart, pageGlobalStart);
                var overlapEnd = Math.Min(segEnd, pageGlobalEnd);
                if (overlapEnd <= overlapStart)
                {
                    continue;
                }

                var localStart = overlapStart - pageGlobalStart;
                var localLength = overlapEnd - overlapStart;
                List<PdfBoundingBox>? segmentMatched = null;
                CollectSpanBoxes(localStart, localLength, layout.SpanBoxes, ref segmentMatched);
                if (segmentMatched is { Count: > 0 })
                {
                    // Rectangles are merged separately within each segment, so that an ellipsis („...”) never merges the omitted words into one bar.
                    (pageLineBoxes ??= []).AddRange(MergeLineBoxes(segmentMatched));
                }
            }

            if (pageLineBoxes is { Count: > 0 })
            {
                pageLineBoxes.Sort(static (a, b) =>
                {
                    var cmp = a.Top.CompareTo(b.Top);
                    return cmp != 0 ? cmp : a.Left.CompareTo(b.Left);
                });
                var lineBoxes = Array.AsReadOnly(pageLineBoxes.ToArray());
                var enclosing = PdfBoundingBox.UnionAll(lineBoxes)!;
                highlights.Add(new PageHighlightBox(layout.Page, enclosing, lineBoxes));
            }
        }

        return new QuoteBoxLocation(location, Array.AsReadOnly(highlights.ToArray()));
    }

    /// <summary>
    /// Determines the merged line rectangles for the UTF-16 span <c>[start, start + length)</c> from the page's
    /// <paramref name="spanBoxes"/> map. Returns an empty list when no rectangle intersects the span.
    /// </summary>
    public static IReadOnlyList<PdfBoundingBox> LocateSpanBoxes(
        int start,
        int length,
        IReadOnlyList<TextSpanBox> spanBoxes)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(start);
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        ArgumentNullException.ThrowIfNull(spanBoxes);
        if (length == 0 || spanBoxes.Count == 0)
        {
            return [];
        }

        List<PdfBoundingBox>? matched = null;
        CollectSpanBoxes(start, length, spanBoxes, ref matched);
        return matched is { Count: > 0 } ? MergeLineBoxes(matched) : [];
    }

    /// <summary>
    /// Merges adjacent rectangles that lie on the same visual line (normalized top-left coordinates)
    /// into contiguous line rectangles ordered from top to bottom and from left to right.
    /// </summary>
    public static IReadOnlyList<PdfBoundingBox> MergeLineBoxes(
        IEnumerable<PdfBoundingBox> boxes,
        double lineToleranceRatio = 0.55)
    {
        ArgumentNullException.ThrowIfNull(boxes);
        if (!double.IsFinite(lineToleranceRatio) || lineToleranceRatio <= 0 || lineToleranceRatio > 2.0)
        {
            throw new ArgumentOutOfRangeException(nameof(lineToleranceRatio), lineToleranceRatio, "lineToleranceRatio must be in (0, 2].");
        }

        var items = new List<PdfBoundingBox>();
        foreach (var box in boxes)
        {
            ArgumentNullException.ThrowIfNull(box);
            items.Add(box);
        }

        if (items.Count <= 1)
        {
            return items.Count == 0 ? [] : Array.AsReadOnly(items.ToArray());
        }

        // Sort roughly by vertical center first, then from left to right.
        items.Sort(static (a, b) =>
        {
            var ay = a.Top + a.Height * 0.5;
            var by = b.Top + b.Height * 0.5;
            var cmp = ay.CompareTo(by);
            return cmp != 0 ? cmp : a.Left.CompareTo(b.Left);
        });

        var lines = new List<LineCluster>();
        foreach (var box in items)
        {
            var boxHeight = Math.Max(box.Height, 1e-4);
            var boxMidY = box.Top + box.Height * 0.5;
            var targetIndex = -1;
            var bestDistance = double.MaxValue;

            for (var i = 0; i < lines.Count; i++)
            {
                var line = lines[i];
                var lineHeight = Math.Max(line.Bottom - line.Top, 1e-4);
                var minHeight = Math.Min(lineHeight, boxHeight);
                var maxHeight = Math.Max(lineHeight, boxHeight);
                // Protection against vertical banners/stamps in the margin (a tall rectangle must not pull in neighboring lines).
                // A short dash or superscript fits within a character. A whole row next to a tall heading does not.
                var shorterWidth = lineHeight < boxHeight ? line.Widest : box.Width;
                if (maxHeight > minHeight * 2.5 && (maxHeight > 0.04 || shorterWidth > maxHeight))
                {
                    continue;
                }

                var lineMidY = (line.Top + line.Bottom) * 0.5;
                var verticalOverlap = Math.Min(line.Bottom, box.Bottom) - Math.Max(line.Top, box.Top);
                var distance = Math.Abs(boxMidY - lineMidY);

                // Measure overlap against the shorter box so dashes, commas and superscripts stay on their line.
                if (distance <= minHeight * lineToleranceRatio || verticalOverlap >= minHeight * 0.5)
                {
                    if (distance < bestDistance)
                    {
                        bestDistance = distance;
                        targetIndex = i;
                    }
                }
            }

            if (targetIndex >= 0)
            {
                var line = lines[targetIndex];
                line.Boxes.Add(box);
                line.Widest = Math.Max(line.Widest, box.Width);
                line.Top = Math.Min(line.Top, box.Top);
                line.Bottom = Math.Max(line.Bottom, box.Bottom);
            }
            else
            {
                lines.Add(new LineCluster(box));
            }
        }

        var merged = new List<PdfBoundingBox>(lines.Count);
        foreach (var line in lines)
        {
            line.Boxes.Sort(static (a, b) => a.Left.CompareTo(b.Left));
            var lineHeight = Math.Max(line.Bottom - line.Top, 1e-4);
            // A large horizontal gap (such as an ellipsis in the quote or two adjacent columns) leaves separate rectangles instead of a bridge.
            var maxHorizontalGap = Math.Max(lineHeight * 3.0, 0.06);
            var segment = line.Boxes[0];
            for (var j = 1; j < line.Boxes.Count; j++)
            {
                var next = line.Boxes[j];
                if (next.Left - segment.Right > maxHorizontalGap)
                {
                    merged.Add(segment);
                    segment = next;
                }
                else
                {
                    segment = PdfBoundingBox.Union(segment, next);
                }
            }

            merged.Add(segment);
        }

        merged.Sort(static (a, b) =>
        {
            var cmp = a.Top.CompareTo(b.Top);
            return cmp != 0 ? cmp : a.Left.CompareTo(b.Left);
        });
        return Array.AsReadOnly(merged.ToArray());
    }

    private sealed class LineCluster(PdfBoundingBox first)
    {
        public double Top { get; set; } = first.Top;
        public double Bottom { get; set; } = first.Bottom;
        public double Widest { get; set; } = first.Width;
        public List<PdfBoundingBox> Boxes { get; } = [first];
    }

    private static void CollectSpanBoxes(
        int start,
        int length,
        IReadOnlyList<TextSpanBox> spanBoxes,
        ref List<PdfBoundingBox>? target)
    {
        var end = (long)start + length;
        for (var i = 0; i < spanBoxes.Count; i++)
        {
            var span = spanBoxes[i];
            if (span.Start < end && (long)span.Start + span.Length > start)
            {
                (target ??= []).Add(span.Box);
            }
        }
    }
}

/// <summary>Native AOT JSON serialization context for the visual RAG types (<c>Ziarno.Verification</c>).</summary>
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(PdfBoundingBox))]
[JsonSerializable(typeof(TextSpanBox))]
[JsonSerializable(typeof(PageHighlightBox))]
[JsonSerializable(typeof(List<PdfBoundingBox>))]
[JsonSerializable(typeof(List<TextSpanBox>))]
[JsonSerializable(typeof(List<PageHighlightBox>))]
internal sealed partial class VisualLayoutJson : JsonSerializerContext;
