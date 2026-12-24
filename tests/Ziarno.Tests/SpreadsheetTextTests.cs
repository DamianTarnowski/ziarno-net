using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace Ziarno.Tests;

public sealed class SpreadsheetTextTests
{
    [Theory]
    [InlineData("=1+1", "'=1+1")]
    [InlineData("+7", "'+7")]
    [InlineData("-4", "'-4")]
    [InlineData("@znak", "'@znak")]
    [InlineData("\tetykieta", "' etykieta")]
    [InlineData("\r\netykieta", "' etykieta")]
    [InlineData("Nazwa, „Warszawa”", "\"Nazwa, „Warszawa”\"")]
    [InlineData("Cel \"a\"; odbiór", "\"Cel \"\"a\"\"; odbiór\"")]
    public void Csv_writes_a_safe_text_field(string value, string expected)
    {
        var builder = new StringBuilder();
        SpreadsheetText.AppendCsvCell(builder, value);
        Assert.Equal(expected, builder.ToString());
    }

    [Fact]
    public void Xlsx_keeps_text_in_a_cell_of_the_inline_string_type()
    {
        var builder = new StringBuilder();
        using (var writer = XmlWriter.Create(builder, new() { OmitXmlDeclaration = true }))
            SpreadsheetText.WriteXlsxCell(writer, "A1", "=1+1 _x0009_ & tekst");

        var cell = XElement.Parse(builder.ToString());
        var ns = cell.Name.Namespace;
        Assert.Equal("A1", (string?)cell.Attribute("r"));
        Assert.Equal("inlineStr", (string?)cell.Attribute("t"));
        Assert.Null(cell.Element(ns + "f"));
        Assert.Equal("=1+1 _x005F_x0009_ & tekst", cell.Element(ns + "is")!.Element(ns + "t")!.Value);
    }
}
