using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;

namespace Ziarno.Tools.Execution;

/// <summary>
/// Versioned record of arguments, in memory only. Does not use reflection to serialize arbitrary objects. Nested properties keep their order, because
/// it can matter to the tool; <see cref="Hash"/> depends on it only in an object with names that differ only in case.
/// </summary>
internal sealed class ToolArgumentsSnapshot
{
    internal const int MaxBytes = 262_144;
    private readonly byte[] _json;
    internal string Hash { get; }
    internal string Json => ExecutionValues.Utf8.GetString(_json);

    private ToolArgumentsSnapshot(byte[] json)
    {
        _json = json;
        using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        digest.AppendData("ziarno-tool-arguments:1\0"u8);
        using var document = JsonDocument.Parse(json);
        Logical(document.RootElement);
        Hash = Convert.ToHexString(digest.GetHashAndReset()).ToLowerInvariant();

        // The explicit logical format does not depend on JSON escaping or on the serializer's property order.
        void Logical(JsonElement value)
        {
            Integer((int)value.ValueKind);
            switch (value.ValueKind)
            {
                case JsonValueKind.Object:
                    var properties = value.EnumerateObject().ToArray();
                    // A reader that ignores case gives such names to one property, and the last of them wins.
                    if (properties.DistinctBy(p => p.Name, StringComparer.OrdinalIgnoreCase).Count() == properties.Length)
                        properties = [.. properties.OrderBy(p => p.Name, StringComparer.Ordinal)];
                    Integer(properties.Length);
                    foreach (var property in properties) { TextField(property.Name); Logical(property.Value); }
                    break;
                case JsonValueKind.Array:
                    Integer(value.GetArrayLength());
                    foreach (var item in value.EnumerateArray()) Logical(item);
                    break;
                case JsonValueKind.String: TextField(value.GetString()!); break;
                case JsonValueKind.Number: TextField(value.GetRawText()); break; // 1 and 1.0 remain different inputs
            }
        }

        void TextField(string value)
        {
            var bytes = ExecutionValues.Utf8.GetBytes(value);
            Integer(bytes.Length);
            digest.AppendData(bytes);
        }

        void Integer(int value)
        {
            Span<byte> bytes = stackalloc byte[4];
            BinaryPrimitives.WriteInt32BigEndian(bytes, value);
            digest.AppendData(bytes);
        }
    }

    internal static ToolArgumentsSnapshot Create(AIFunctionArguments arguments)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        using var buffer = new LimitedStream(MaxBytes);
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            foreach (var pair in arguments.OrderBy(p => p.Key, StringComparer.Ordinal))
            {
                Text(pair.Key);
                writer.WritePropertyName(pair.Key);
                Write(writer, pair.Value, 0);
            }
            writer.WriteEndObject();
        }
        return new ToolArgumentsSnapshot(buffer.ToArray());
    }

    internal AIFunctionArguments Copy(AIFunctionArguments source)
    {
        using var document = JsonDocument.Parse(_json);
        var copy = new AIFunctionArguments(StringComparer.Ordinal)
        {
            Services = source.Services,
            Context = source.Context is null ? null : new Dictionary<object, object?>(source.Context),
        };
        foreach (var property in document.RootElement.EnumerateObject()) copy[property.Name] = property.Value.Clone();
        return copy;
    }

    internal static void ValidateJson(JsonElement element, int depth = 0)
    {
        if (depth > 32) throw new ArgumentException("The step JSON is nested too deeply.");
        if (element.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in element.EnumerateObject())
            {
                Text(property.Name);
                if (!names.Add(property.Name)) throw new ArgumentException("The step JSON contains a duplicate property name.");
                ValidateJson(property.Value, depth + 1);
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray()) ValidateJson(item, depth + 1);
        }
        else if (element.ValueKind == JsonValueKind.String) Text(element.GetString()!);
        else if (element.ValueKind == JsonValueKind.Undefined) throw new ArgumentException("The step JSON is undefined.");
    }

    private static void Write(Utf8JsonWriter writer, object? value, int depth)
    {
        switch (value)
        {
            case null: writer.WriteNullValue(); break;
            case JsonElement json: WriteJson(writer, json, depth); break;
            case JsonNode node: WriteNode(writer, node, depth); break;
            case string text: Text(text); writer.WriteStringValue(text); break;
            case char character: Text(character.ToString()); writer.WriteStringValue(character.ToString()); break;
            case bool flag: writer.WriteBooleanValue(flag); break;
            case byte number: writer.WriteNumberValue(number); break;
            case sbyte number: writer.WriteNumberValue(number); break;
            case short number: writer.WriteNumberValue(number); break;
            case ushort number: writer.WriteNumberValue(number); break;
            case int number: writer.WriteNumberValue(number); break;
            case uint number: writer.WriteNumberValue(number); break;
            case long number: writer.WriteNumberValue(number); break;
            case ulong number: writer.WriteNumberValue(number); break;
            case decimal number: writer.WriteNumberValue(number); break;
            case double number when double.IsFinite(number): writer.WriteNumberValue(number); break;
            case float number when float.IsFinite(number): writer.WriteNumberValue(number); break;
            default: throw new ArgumentException("Step arguments must be simple values or JSON; there is no reflection-based serialization.");
        }
    }

    private static void WriteNode(Utf8JsonWriter writer, JsonNode node, int depth)
    {
        if (depth > 32) throw new ArgumentException("The step JSON is nested too deeply.");
        if (node is JsonObject obj)
        {
            writer.WriteStartObject();
            foreach (var pair in obj)
            {
                Text(pair.Key);
                writer.WritePropertyName(pair.Key);
                Write(writer, pair.Value, depth + 1);
            }
            writer.WriteEndObject();
        }
        else if (node is JsonArray array)
        {
            writer.WriteStartArray();
            foreach (var item in array) Write(writer, item, depth + 1);
            writer.WriteEndArray();
        }
        else if (node is JsonValue value)
        {
            // JsonValue can also wrap an arbitrary CLR object. ToJsonString/WriteTo is not called then,
            // because it would be hidden reflection-based serialization; only a real DOM or a simple type is allowed.
            if (value.TryGetValue<JsonElement>(out var element)) WriteJson(writer, element, depth);
            else if (value.TryGetValue<string>(out var text)) Write(writer, text, depth);
            else if (value.TryGetValue<bool>(out var flag)) Write(writer, flag, depth);
            else if (value.TryGetValue<byte>(out var u8)) Write(writer, u8, depth);
            else if (value.TryGetValue<sbyte>(out var i8)) Write(writer, i8, depth);
            else if (value.TryGetValue<short>(out var i16)) Write(writer, i16, depth);
            else if (value.TryGetValue<ushort>(out var u16)) Write(writer, u16, depth);
            else if (value.TryGetValue<int>(out var i32)) Write(writer, i32, depth);
            else if (value.TryGetValue<uint>(out var u32)) Write(writer, u32, depth);
            else if (value.TryGetValue<long>(out var i64)) Write(writer, i64, depth);
            else if (value.TryGetValue<ulong>(out var u64)) Write(writer, u64, depth);
            else if (value.TryGetValue<decimal>(out var dec)) Write(writer, dec, depth);
            else if (value.TryGetValue<double>(out var dbl)) Write(writer, dbl, depth);
            else if (value.TryGetValue<float>(out var single)) Write(writer, single, depth);
            else if (value.TryGetValue<char>(out var character)) Write(writer, character, depth);
            else throw new ArgumentException("A step JSON node contains an unsupported CLR object.");
        }
        else throw new ArgumentException("Unsupported step JSON node.");
    }

    private static void WriteJson(Utf8JsonWriter writer, JsonElement value, int depth)
    {
        if (depth > 32) throw new ArgumentException("The step JSON is nested too deeply.");
        switch (value.ValueKind)
        {
            case JsonValueKind.Object:
                var names = new HashSet<string>(StringComparer.Ordinal);
                writer.WriteStartObject();
                foreach (var property in value.EnumerateObject())
                {
                    Text(property.Name);
                    if (!names.Add(property.Name)) throw new ArgumentException("The step JSON contains a duplicate property name.");
                    writer.WritePropertyName(property.Name);
                    WriteJson(writer, property.Value, depth + 1);
                }
                writer.WriteEndObject();
                break;
            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var item in value.EnumerateArray()) WriteJson(writer, item, depth + 1);
                writer.WriteEndArray();
                break;
            case JsonValueKind.String: Text(value.GetString()!); writer.WriteStringValue(value.GetString()); break;
            case JsonValueKind.Number: writer.WriteRawValue(value.GetRawText(), skipInputValidation: false); break;
            case JsonValueKind.True: writer.WriteBooleanValue(true); break;
            case JsonValueKind.False: writer.WriteBooleanValue(false); break;
            case JsonValueKind.Null: writer.WriteNullValue(); break;
            default: throw new ArgumentException("The step JSON is undefined.");
        }
    }

    private static void Text(string text)
    {
        if (text.Length > MaxBytes || ExecutionValues.Utf8.GetByteCount(text) > MaxBytes)
            throw new ArgumentException("The step arguments exceed the 256 KiB limit.");
    }

    private sealed class LimitedStream(int maxBytes) : MemoryStream
    {
        public override void Write(byte[] buffer, int offset, int count)
        {
            Ensure(count);
            base.Write(buffer, offset, count);
        }

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            Ensure(buffer.Length);
            base.Write(buffer);
        }

        private void Ensure(int length)
        {
            if (Position + length > maxBytes) throw new ArgumentException("The step arguments exceed the 256 KiB limit.");
        }
    }
}
