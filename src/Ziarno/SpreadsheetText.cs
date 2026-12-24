using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using Ziarno.Tools;

namespace Ziarno;

/// <summary>Writes text values to files that are opened in a spreadsheet application.</summary>
[Experimental(ZiarnoDiagnostics.Evidence)]
public static partial class SpreadsheetText
{
    private const string WorksheetNamespace = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    private static readonly SearchValues<char> CsvQuoteChars = SearchValues.Create(",;\"");

    /// <summary>Appends a single CSV text field with quoting and neutralization of formula prefixes.</summary>
    public static void AppendCsvCell(StringBuilder output, string? value)
    {
        ArgumentNullException.ThrowIfNull(output);
        if (string.IsNullOrEmpty(value))
            return;

        var text = UntrustedData.SanitizeSingleLine(value.Replace("\r\n", "\n", StringComparison.Ordinal));
        var significant = text.AsSpan().TrimStart();
        if (value[0] is '\t' or '\r' or '\v' or '\f' || (!significant.IsEmpty
            && significant[0] is '=' or '+' or '-' or '@' or '|' or '\uFF1D' or '\uFF0B' or '\uFF0D' or '\uFF20' or '\uFF5C'))
            text = "'" + text;

        if (text.AsSpan().IndexOfAny(CsvQuoteChars) < 0)
        {
            output.Append(text);
            return;
        }

        output.Append('"').Append(text.Replace("\"", "\"\"", StringComparison.Ordinal)).Append('"');
    }

    /// <summary>Writes an XLSX cell at the given address as inlineStr, keeping formula characters in the text.</summary>
    public static void WriteXlsxCell(XmlWriter writer, string address, string? value)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentException.ThrowIfNullOrWhiteSpace(address);
        value ??= "";
        if (value.Length > 32767)
            throw new ArgumentOutOfRangeException(nameof(value), "An XLSX cell holds at most 32,767 characters.");
        var match = CellAddress().Match(address);
        if (!match.Success
            || (match.Groups[1].Length == 3 && match.Groups[1].ValueSpan.CompareTo("XFD", StringComparison.Ordinal) > 0)
            || int.Parse(match.Groups[2].ValueSpan, CultureInfo.InvariantCulture) > 1048576)
            throw new ArgumentException("The XLSX cell address must be within A1:XFD1048576.", nameof(address));

        // The sequence _xHHHH_ has its own meaning in XLSX. The literal input is written instead of a character code.
        var text = XlsxEscape().Replace(value, static match => "_x005F_" + match.Value[1..]);
        XmlConvert.VerifyXmlChars(text);
        writer.WriteStartElement("c", WorksheetNamespace);
        writer.WriteAttributeString("r", address);
        writer.WriteAttributeString("t", "inlineStr");
        writer.WriteStartElement("is", WorksheetNamespace);
        writer.WriteStartElement("t", WorksheetNamespace);
        writer.WriteAttributeString("xml", "space", null, "preserve");
        writer.WriteString(text);
        writer.WriteEndElement();
        writer.WriteEndElement();
        writer.WriteEndElement();
    }

    [GeneratedRegex(@"\A([A-Z]{1,3})([1-9][0-9]{0,6})\z", RegexOptions.CultureInvariant)]
    private static partial Regex CellAddress();

    [GeneratedRegex(@"_x[0-9a-f]{4}_", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex XlsxEscape();
}
