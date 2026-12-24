using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Serialization;
using Ziarno.Tools;

namespace Ziarno.Tests.Generated;

public enum ShapeColor { Ready, Done }
public sealed record ShapeItem(int Count, ShapeColor Color);
public sealed record ShapePayload(ShapeItem Item, List<ShapeItem> Items, Dictionary<string, ShapeItem?> Map, string? Note = null,
    byte[]? Blob = null, Dictionary<int, string>? Index = null);

[JsonConverter(typeof(ConvertedShapeConverter))]
public sealed record ConvertedShape(int Value);

public sealed class ConvertedShapeConverter : JsonConverter<ConvertedShape>
{
    public static int Reads;
    public override ConvertedShape Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        Reads++;
        return new(int.Parse(reader.GetString()!, System.Globalization.CultureInfo.InvariantCulture));
    }
    public override void Write(Utf8JsonWriter writer, ConvertedShape value, JsonSerializerOptions options) => writer.WriteStringValue(value.Value.ToString(System.Globalization.CultureInfo.InvariantCulture));
}

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, UseStringEnumConverter = true)]
[JsonSerializable(typeof(ShapePayload))]
[JsonSerializable(typeof(ShapeItem))]
[JsonSerializable(typeof(ConvertedShape))]
public sealed partial class ShapeArgumentsJson : JsonSerializerContext;

/// <summary>The real generator and domain callbacks; they do not produce model responses.</summary>
[ZiarnoToolJson(typeof(ShapeArgumentsJson))]
public sealed partial class ShapeTools
{
    public int Entries { get; private set; }
    public object? Last { get; private set; }

    [ZiarnoTool("write_array", Writes = true, Trusted = true), Description("Writes a synthetic list of numbers.")]
    public string WriteArray(int[] values) { Entries++; Last = values; return "ok"; }

    [ZiarnoTool("write_bools", Writes = true, Trusted = true), Description("Writes a synthetic list of bools.")]
    public string WriteBools(bool[] values) { Entries++; Last = values; return "ok"; }

    [ZiarnoTool("write_strings", Writes = true, Trusted = true), Description("Writes a synthetic list of texts.")]
    public string WriteStrings(string[] values) { Entries++; Last = values; return "ok"; }

    [ZiarnoTool("write_colors", Writes = true, Trusted = true), Description("Writes a synthetic list of enum values.")]
    public string WriteColors(ShapeColor[] values) { Entries++; Last = values; return "ok"; }

    [ZiarnoTool("write_nested", Writes = true, Trusted = true), Description("Writes synthetic nested arrays.")]
    public string WriteNested(int[][] values) { Entries++; Last = values; return "ok"; }

    [ZiarnoTool("write_envelope", Writes = true, Trusted = true), Description("Writes an array with STJ elements.")]
    public string WriteEnvelope(ShapeItem[] values) { Entries++; Last = values; return "ok"; }

    [ZiarnoTool("write_scalars", Writes = true, Trusted = true), Description("Writes synthetic CLR scalars.")]
    public string WriteScalars(Guid id, DateOnly day, ShapeColor color) { Entries++; Last = (id, day, color); return "ok"; }

    [ZiarnoTool("write_text", Writes = true, Trusted = true), Description("Writes a synthetic text.")]
    public string WriteText(string value) { Entries++; Last = value; return "ok"; }

    [ZiarnoTool("write_converted", Writes = true, Trusted = true), Description("Writes a synthetic type with an STJ converter.")]
    public string WriteConverted(ConvertedShape value) { Entries++; Last = value; return "ok"; }

    [ZiarnoTool("write_payload", Writes = true, Trusted = true), Description("Writes a synthetic document with items.")]
    public string WritePayload(ShapePayload payload) { Entries++; return "ok"; }

    [ZiarnoTool("write_raw", Writes = true, Trusted = true), Description("Writes synthetic JSON without type constraints.")]
    public string WriteRaw(JsonElement value) { Entries++; return "ok"; }

    [ZiarnoTool("write_deep32", Writes = true, Trusted = true), Description("Writes 32 synthetic array levels.")]
    public string WriteDeep32(int[][][][][][][][][][][][][][][][][][][][][][][][][][][][][][][][] values) { Entries++; Last = values; return "ok"; }

    [ZiarnoTool("write_deep33", Writes = true, Trusted = true), Description("Writes 33 synthetic array levels.")]
    public string WriteDeep33(int[][][][][][][][][][][][][][][][][][][][][][][][][][][][][][][][][] values) { Entries++; Last = values; return "ok"; }
}
