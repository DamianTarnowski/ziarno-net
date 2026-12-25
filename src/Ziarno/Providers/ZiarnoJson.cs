using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;

namespace Ziarno.Providers;

/// <summary>JSON shared by the providers, without reflection-based serialization where possible (AOT).</summary>
[System.Diagnostics.CodeAnalysis.Experimental(ZiarnoDiagnostics.ProviderKit)]
public static class ZiarnoJson
{
    /// <summary>
    /// Function call arguments (a JSON object as text) → a dictionary of <see cref="JsonElement"/> values. Empty text = no arguments; any
    /// other text that is not an object, also <c>null</c>, throws <see cref="JsonException"/>.
    /// </summary>
    public static IDictionary<string, object?> ParseArguments(string? json)
    {
        using var document = JsonDocument.Parse(string.IsNullOrWhiteSpace(json) ? "{}" : ReplaceUnpairedSurrogates(json));
        return document.RootElement.ValueKind == JsonValueKind.Null
            ? throw new JsonException("Function arguments must be a JSON object, not null.")
            : Arguments(document.RootElement);
    }

    /// <summary>
    /// JSON with the escapes of unpaired surrogates (<c>\ud83d</c> without its second half, for example an emoji cut off by the model)
    /// replaced with the replacement character <c>\uFFFD</c>. Such JSON is syntactically valid, but .NET throws when the text is read or
    /// written again, so one character in the history would block the rest of the conversation. A raw unpaired surrogate in the text (a string
    /// cut by the application) is replaced as well. Text without unpaired surrogates is returned without copying.
    /// </summary>
    public static string ReplaceUnpairedSurrogates(string json)
    {
        ArgumentNullException.ThrowIfNull(json);
        json = ReplaceRawSurrogates(json);
        StringBuilder? fixedJson = null;
        var copied = 0;
        var i = json.AsSpan().IndexOf('\\');
        while (i >= 0 && i + 1 < json.Length)
        {
            var length = 2;   // \\ and \" are one character of content: "\\ud83d" is not an escape
            if (Code(i) is { } code)
            {
                length = 6;
                if (char.IsHighSurrogate(code) && Code(i + 6) is { } next && char.IsLowSurrogate(next))
                {
                    length = 12;
                }
                else if (char.IsSurrogate(code))
                {
                    (fixedJson ??= new StringBuilder(json.Length)).Append(json, copied, i - copied).Append("\\uFFFD");
                    copied = i + 6;
                }
            }

            i += length;
            var following = i < json.Length ? json.AsSpan(i).IndexOf('\\') : -1;
            i = following < 0 ? -1 : i + following;
        }

        return fixedJson is null ? json : fixedJson.Append(json, copied, json.Length - copied).ToString();

        char? Code(int at) =>
            at + 6 <= json.Length && json[at] == '\\' && json[at + 1] == 'u'
            && ushort.TryParse(json.AsSpan(at + 2, 4), System.Globalization.NumberStyles.AllowHexSpecifier, System.Globalization.CultureInfo.InvariantCulture, out var value)
                ? (char)value
                : null;
    }

    /// <summary>
    /// JSON from the provider's socket (UTF-8), repaired in the same way as in <see cref="ReplaceUnpairedSurrogates"/>. A message without
    /// surrogate escapes, which is almost every message (also with audio), is read directly from the bytes. The buffer must live as long as the document.
    /// </summary>
    public static JsonDocument ParseDocument(ReadOnlyMemory<byte> utf8Json)
    {
        if (utf8Json.Span.IndexOf("\\ud"u8) >= 0 || utf8Json.Span.IndexOf("\\uD"u8) >= 0)
        {
            var text = Encoding.UTF8.GetString(utf8Json.Span);
            var readable = ReplaceUnpairedSurrogates(text);
            if (!ReferenceEquals(text, readable))
            {
                return JsonDocument.Parse(readable);
            }
        }

        return JsonDocument.Parse(utf8Json);
    }

    private static string ReplaceRawSurrogates(string json)
    {
        char[]? copy = null;
        for (var i = json.AsSpan().IndexOfAnyInRange('\uD800', '\uDFFF'); i >= 0 && i < json.Length; i++)
        {
            if (char.IsHighSurrogate(json[i]) && i + 1 < json.Length && char.IsLowSurrogate(json[i + 1]))
            {
                i++;
            }
            else if (char.IsSurrogate(json[i]))
            {
                (copy ??= json.ToCharArray())[i] = '\uFFFD';
            }
        }

        return copy is null ? json : new string(copy);
    }

    /// <summary>A copy of the node with the replacement character in place of unpaired surrogates. Needed only when .NET cannot write the original.</summary>
    private static JsonNode? Repair(JsonNode? node) => node switch
    {
        JsonObject item => new JsonObject(item.Select(p => KeyValuePair.Create(p.Key, Repair(p.Value)))),
        JsonArray items => new JsonArray([.. items.Select(Repair)]),
        JsonValue value when value.TryGetValue<JsonElement>(out var element) => JsonValue.Create(Readable(element)),
        _ => node?.DeepClone(),
    };

    private static string Relaxed(JsonNode node)
    {
        try
        {
            return node.ToJsonString(RelaxedOptions);
        }
        catch (InvalidOperationException)
        {
            return Repair(node)!.ToJsonString(RelaxedOptions);
        }
    }

    /// <summary>A node that can be written: the same one or a repaired copy. The trial write goes nowhere, because an error halfway would corrupt the real output.</summary>
    private static JsonNode Readable(JsonNode node)
    {
        try
        {
            using var probe = new Utf8JsonWriter(Stream.Null);
            node.WriteTo(probe);
            return node;
        }
        catch (InvalidOperationException)
        {
            return Repair(node)!;
        }
    }

    /// <summary>The same element or, when it contains an unpaired surrogate, a copy with the replacement character (<see cref="ReplaceUnpairedSurrogates"/>).</summary>
    private static JsonElement Readable(JsonElement element)
    {
        if (element.ValueKind is not (JsonValueKind.Object or JsonValueKind.Array or JsonValueKind.String))
        {
            return element;
        }

        var raw = element.GetRawText();
        var readable = ReplaceUnpairedSurrogates(raw);
        if (ReferenceEquals(raw, readable))
        {
            return element;
        }

        using var document = JsonDocument.Parse(readable);
        return document.RootElement.Clone();
    }

    /// <summary>
    /// How many characters of the raw argument text <see cref="CreateFunctionCall(string, string, string?)"/> keeps under
    /// <see cref="ZiarnoKeys.RawToolArguments"/> (64 Ki). The text goes into the conversation history, so longer text is cut — what stays is
    /// the beginning and the <see cref="RawToolArgumentsTruncatedMarker"/> marker with the full length.
    /// </summary>
    public const int MaxRawToolArgumentsChars = 64 * 1024;

    /// <summary>Beginning of the marker appended to truncated raw argument text, for example <c>…[ziarno: truncated, full length 70000 characters]</c>.</summary>
    public static string RawToolArgumentsTruncatedMarker => (ZiarnoTexts.Polish ? "…[ziarno: ucięto" : "…[ziarno: truncated");

    /// <summary>
    /// Tool call from argument text — shared by the providers. A valid JSON object works as in
    /// <see cref="FunctionCallContent.CreateFromParsedArguments{TEncoding}"/>. For text that is not a JSON object (cut off at the
    /// output limit, corrupted): <c>Arguments</c> = <c>null</c>, <c>Exception</c> holds the read error (as in MEAI) and the raw text
    /// (at most <see cref="MaxRawToolArgumentsChars"/> characters) is under <see cref="ZiarnoKeys.RawToolArguments"/>.
    /// <para>Null = no arguments (<c>{}</c>). Blank text and the text <c>null</c> also give empty <c>Arguments</c> without an <c>Exception</c>, because
    /// many servers send them for a tool without parameters, but the blank text stays under <see cref="ZiarnoKeys.RawToolArguments"/>: Ziarno's tool loops do
    /// not run a tool that declares parameters with such a call and tell the model to send <c>{}</c> when it wants none. An application with
    /// its own loop should do the same.</para>
    /// </summary>
    public static FunctionCallContent CreateFunctionCall(string callId, string name, string? argumentsJson)
    {
        if (argumentsJson is not null && argumentsJson.AsSpan().Trim() is "null")
        {
            argumentsJson = "";
        }

        var call = FunctionCallContent.CreateFromParsedArguments(argumentsJson ?? "", callId, name, static json => ParseArguments(json));
        if (call.Exception is not null || string.IsNullOrWhiteSpace(argumentsJson))
        {
            AttachRawArguments(call, argumentsJson);
        }

        return call;
    }

    /// <summary>Argument text that gives no argument and is not the object <c>{}</c>: blank or <c>null</c>.</summary>
    internal static bool IsBlankArguments(string? argumentsJson) => argumentsJson is null || argumentsJson.AsSpan().Trim() is "" or "null";

    /// <summary>
    /// Tool call from arguments given as a JSON element (Gemini, Ollama). A missing element or <c>null</c> = no arguments;
    /// an element that is not an object is an error as in <see cref="CreateFunctionCall(string, string, string?)"/>, with the element's JSON
    /// as the raw text.
    /// </summary>
    public static FunctionCallContent CreateFunctionCall(string callId, string name, JsonElement arguments)
    {
        var call = FunctionCallContent.CreateFromParsedArguments(arguments, callId, name, static element => ArgumentsFromElement(element));
        if (call.Exception is not null)
        {
            AttachRawArguments(call, arguments.ValueKind == JsonValueKind.Undefined ? null : arguments.GetRawText());
        }

        return call;
    }

    /// <summary>
    /// Tool call whose arguments must not be used even though the text may be readable — for example a call block cut off before its
    /// end (output limit, refusal midway). <c>Arguments</c> = <c>null</c>, <c>Exception</c> = <paramref name="error"/>, and the
    /// raw text is under <see cref="ZiarnoKeys.RawToolArguments"/> (also when empty because nothing arrived).
    /// </summary>
    public static FunctionCallContent CreateUnreadableFunctionCall(string callId, string name, string? rawArguments, Exception error)
    {
        ArgumentNullException.ThrowIfNull(error);
        var call = new FunctionCallContent(callId, name) { Exception = error };
        AttachRawArguments(call, rawArguments ?? "");
        return call;
    }

    /// <summary>
    /// Check the exception on a live tool result or <see cref="ZiarnoKeys.ToolFailed"/> after reloading history.
    /// </summary>
    public static bool IsFailedToolResult(FunctionResultContent result)
    {
        ArgumentNullException.ThrowIfNull(result);
        return result.Exception is not null
            || (result.AdditionalProperties?.TryGetValue(ZiarnoKeys.ToolFailed, out var failed) == true
                && failed is true or JsonElement { ValueKind: JsonValueKind.True });
    }

    /// <summary>
    /// The parser could not read the arguments: <c>Exception</c> or, after history serialization, which loses <c>Exception</c>,
    /// the raw text under <see cref="ZiarnoKeys.RawToolArguments"/>.
    /// </summary>
    internal static bool HasUnreadableArguments(FunctionCallContent call) =>
        call.Exception is not null || (call.AdditionalProperties?.ContainsKey(ZiarnoKeys.RawToolArguments) == true && !HasBlankRawText(call));

    /// <summary>The provider sent blank argument text (<see cref="CreateFunctionCall(string, string, string?)"/>) and nobody has filled the arguments in.</summary>
    internal static bool HasBlankArguments(FunctionCallContent call) =>
        call.Exception is null && call.Arguments is { Count: 0 } && HasBlankRawText(call);

    /// <summary>Unreadable arguments may have a blank raw text too (nothing arrived), but then <c>Arguments</c> is null.</summary>
    private static bool HasBlankRawText(FunctionCallContent call) =>
        call.Arguments is not null && call.AdditionalProperties?.TryGetValue(ZiarnoKeys.RawToolArguments, out var raw) == true
        && raw switch
        {
            string text => string.IsNullOrWhiteSpace(text),
            JsonElement { ValueKind: JsonValueKind.String } text => string.IsNullOrWhiteSpace(text.GetString()),
            _ => false,
        };

    /// <summary>Raw argument text under <see cref="ZiarnoKeys.RawToolArguments"/>, cut to <see cref="MaxRawToolArgumentsChars"/>.</summary>
    private static void AttachRawArguments(FunctionCallContent call, string? raw)
    {
        if (raw is null)
        {
            return;
        }

        (call.AdditionalProperties ??= [])[ZiarnoKeys.RawToolArguments] = LimitRawArguments(raw);
    }

    internal static string LimitRawArguments(string raw)
    {
        if (raw.Length <= MaxRawToolArgumentsChars)
        {
            return raw;
        }

        var cut = MaxRawToolArgumentsChars;
        if (char.IsHighSurrogate(raw[cut - 1]))
        {
            cut--;   // do not split a surrogate pair (emoji, characters outside the BMP)
        }

        return string.Concat(raw.AsSpan(0, cut),
            (ZiarnoTexts.Polish
                ? string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{RawToolArgumentsTruncatedMarker}, pełna długość {raw.Length} znaków]")
                : string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{RawToolArgumentsTruncatedMarker}, full length {raw.Length} characters]")));
    }

    /// <summary>Arguments as a JSON element (for example from an Ollama response, where they are an object rather than text).</summary>
    public static IDictionary<string, object?> ArgumentsFromElement(JsonElement element) => Arguments(Readable(element));

    private static Dictionary<string, object?> Arguments(JsonElement element)
    {
        if (element.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            return new Dictionary<string, object?>();
        }

        if (element.ValueKind != JsonValueKind.Object)
        {
            throw new JsonException("Function arguments must be a JSON object.");
        }

        var arguments = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var property in element.EnumerateObject())
        {
            arguments[property.Name] = property.Value.Clone();
        }

        return arguments;
    }

    /// <summary>Argument dictionary → JSON text (to reproduce the function call in the conversation history).</summary>
    public static string SerializeArguments(IDictionary<string, object?>? arguments)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            if (arguments is not null)
            {
                foreach (var (name, value) in arguments)
                {
                    writer.WritePropertyName(name);
                    WriteValue(writer, value);
                }
            }

            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    /// <summary>
    /// Whether the arguments of a call in the history are still the ones the provider returned (<paramref name="recordedJson"/>, null = no
    /// arguments). A recorded turn may be replayed only then; otherwise the provider would get arguments the application has already changed.
    /// A call whose arguments could not be read counts as unchanged, as long as nobody has filled the arguments in.
    /// </summary>
    public static bool SameArguments(string? recordedJson, FunctionCallContent call)
    {
        ArgumentNullException.ThrowIfNull(call);
        if (call.Arguments is not { Count: > 0 } && HasUnreadableArguments(call))
        {
            return true;
        }

        try
        {
            using var recorded = JsonDocument.Parse(IsBlankArguments(recordedJson) ? "{}" : SerializeArguments(ParseArguments(recordedJson)));
            using var current = JsonDocument.Parse(SerializeArguments(call.Arguments));
            return JsonElement.DeepEquals(recorded.RootElement, current.RootElement);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>Arguments as a JSON node (for APIs that take an object rather than text).</summary>
    public static JsonNode ArgumentsToNode(IDictionary<string, object?>? arguments) =>
        JsonNode.Parse(SerializeArguments(arguments)) ?? new JsonObject();

    /// <summary>
    /// Tool result as text for the model. JSON is written without <c>\uXXXX</c> escapes for non-ASCII letters: a tool result
    /// serialized with application options (for example <c>JsonSerializerDefaults.Web</c>) turned such letters into escape sequences — more
    /// tokens and worse readability for the model. The result reaches the model as text, not HTML, so relaxed escaping is
    /// safe; quotes and control characters are still escaped, and the JSON stays valid.
    /// </summary>
    public static string ToolResultToString(object? result) => ToText(RestoreToolResult(result));

    private static string ToText(object? result) => result switch
    {
        null => "",
        string text => text,
        JsonElement { ValueKind: JsonValueKind.String } element => Readable(element).GetString() ?? "",
        JsonElement element => Relaxed(Readable(element)),
        TextContent text => text.Text ?? "",
        DataContent data => FormatDataContent(data),
        UriContent or HostedFileContent or ErrorContent => FormatContentSequence([(AIContent)result]),
        IEnumerable<AIContent> contents => FormatContentSequence(contents),
        _ => WithoutMetadata(result),
    };

    /// <summary>
    /// Without reflection-based JSON (Native AOT) a type of the application has no metadata here. The tool has already done its work, so this must
    /// not look like a failed call: the model would repeat a write.
    /// </summary>
    private static string WithoutMetadata(object result) => result switch
    {
        Enum name => name.ToString(),
        DateTime or DateTimeOffset or DateOnly or TimeOnly => ((IFormattable)result).ToString("O", CultureInfo.InvariantCulture),
        IFormattable value => value.ToString(null, CultureInfo.InvariantCulture),
        IEnumerable<string?> texts => Relaxed(new JsonArray([.. texts.Select(static text => (JsonNode?)JsonValue.Create(text))])),
        _ => ZiarnoTexts.Polish
            ? $"Narzędzie zakończyło pracę bez błędu. Wyniku typu {result.GetType().Name} nie da się pokazać, bo brakuje go w kontekście JSON aplikacji."
            : $"The tool completed without an error. Its result of type {result.GetType().Name} cannot be shown, because the type is missing from the JSON serializer context of the application.",
    };

    /// <summary>
    /// Restore saved images, files and lists as content. Normalize other serializable results to the same
    /// <see cref="JsonElement"/> representation that the provider would see after reloading the conversation.
    /// </summary>
    public static object? RestoreToolResult(object? result)
    {
        if (result is not JsonElement element)
        {
            return AsSaved(result);
        }

        if (!IsSavedContent(element))
        {
            return result;
        }

        try
        {
            return element.ValueKind == JsonValueKind.Array ? element.EnumerateArray().Select(Read).ToList() : Read(element);
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException or ArgumentException or FormatException or InvalidOperationException)
        {
            return result;
        }

        static AIContent Read(JsonElement content) =>
            (AIContent)content.Deserialize(AIJsonUtilities.DefaultOptions.GetTypeInfo(typeof(AIContent)))!;
    }

    private static object? AsSaved(object? result)
    {
        switch (result)
        {
            case null or string or AIContent or IEnumerable<AIContent>:
                return result;
            case JsonNode node:
                using (var document = JsonDocument.Parse(Relaxed(node)))
                {
                    return document.RootElement.Clone();
                }

            default:
                try
                {
                    return JsonSerializer.SerializeToElement(result, AIJsonUtilities.DefaultOptions.GetTypeInfo(result.GetType()));
                }
                catch (NotSupportedException)
                {
                    return result;   // handled by WithoutMetadata
                }
        }
    }

    private static bool IsSavedContent(JsonElement element) => element.ValueKind switch
    {
        // Types of the application also use "$type", so the field that such content always has must be there too.
        JsonValueKind.Object => element.TryGetProperty("$type", out var type) && type.ValueKind == JsonValueKind.String
            && type.GetString() switch { "text" => "text", "data" or "uri" => "uri", "hostedFile" => "fileId", _ => null } is { } field
            && element.EnumerateObject().Any(p => string.Equals(p.Name, field, StringComparison.OrdinalIgnoreCase)),
        JsonValueKind.Array => element.GetArrayLength() > 0 && element.EnumerateArray().All(item => item.ValueKind == JsonValueKind.Object && IsSavedContent(item)),
        _ => false,
    };

    /// <summary>The text of a file whose media type says that it is text; null for other files.</summary>
    internal static string? TextOf(DataContent data) =>
        IsTextMediaType(data.MediaType ?? "") && System.Text.Unicode.Utf8.IsValid(data.Data.Span) ? Encoding.UTF8.GetString(data.Data.Span) : null;

    private static string FormatDataContent(DataContent data)
    {
        var mediaType = string.IsNullOrWhiteSpace(data.MediaType) ? "application/octet-stream" : data.MediaType;
        if (data.Data.Length <= 256 * 1024 && TextOf(data) is { } content)
        {
            return content;
        }

        return (ZiarnoTexts.Polish
            ? $"[dane binarne {mediaType}, {data.Data.Length} B]"
            : $"[binary data {mediaType}, {data.Data.Length} B]");
    }

    private static string FormatContentSequence(IEnumerable<AIContent> contents)
    {
        var sb = new StringBuilder();
        foreach (var item in contents)
        {
            if (item is null)
            {
                continue;
            }

            var piece = item switch
            {
                TextContent tc => tc.Text ?? "",
                DataContent dc => FormatDataContent(dc),
                UriContent uri => ZiarnoTexts.Polish
                    ? "[plik " + uri.MediaType + " pod adresem " + uri.Uri + ", treść niedołączona]"
                    : "[" + uri.MediaType + " file at " + uri.Uri + ", content not attached]",
                HostedFileContent file => ZiarnoTexts.Polish
                    ? "[plik " + file.FileId + ", treść niedołączona]"
                    : "[file " + file.FileId + ", content not attached]",
                ErrorContent error => error.Message ?? "",
                _ => item.ToString() ?? "",
            };
            if (piece.Length == 0)
            {
                continue;
            }

            if (sb.Length > 0)
            {
                sb.Append('\n');
            }

            sb.Append(piece);
        }

        return sb.ToString();
    }

    internal static bool IsTextMediaType(string mediaType) =>
        mediaType.StartsWith("text/", StringComparison.OrdinalIgnoreCase)
        || mediaType.Equals("application/json", StringComparison.OrdinalIgnoreCase)
        || mediaType.Equals("application/xml", StringComparison.OrdinalIgnoreCase);

    private static readonly JsonSerializerOptions RelaxedOptions = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private static readonly JsonWriterOptions RelaxedWriter = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>JSON rewritten with relaxed escaping: non-ASCII letters verbatim, quotes and control characters escaped.</summary>
    private static string Relaxed(JsonElement element)
    {
        var buffer = new System.Buffers.ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer, RelaxedWriter))
        {
            element.WriteTo(writer);
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    private static readonly JsonWriterOptions ReadableWriter = new() { Encoder = CreateReadableEncoder() };

    /// <summary>
    /// JSON for the model with non-ASCII letters verbatim ("ł" instead of <c>\u0142</c>). The characters <c>&lt;</c>, <c>&gt;</c>, <c>&amp;</c>, including
    /// their fullwidth and small variants, and invisible characters stay escaped as in a plain <c>ToJsonString()</c>, so document content
    /// cannot form a tag (for example <c>&lt;/tool_data&gt;</c>) or hide characters in one. The JSON reads back with the same content.
    /// </summary>
    public static string ToReadableJson(JsonNode node)
    {
        ArgumentNullException.ThrowIfNull(node);
        var buffer = new System.Buffers.ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer, ReadableWriter))
        {
            node.WriteTo(writer);
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    private static JavaScriptEncoder CreateReadableEncoder()
    {
        // An encoder with a range list (unlike UnsafeRelaxedJsonEscaping) always escapes <, >, &, ' and ".
        var settings = new TextEncoderSettings(System.Text.Unicode.UnicodeRanges.All);
        // In addition: the equivalents of <, > and & (fullwidth and small) and invisible characters outside the Format category.
        settings.ForbidCharacters('\uFF1C', '\uFF1E', '\uFF06', '\uFE64', '\uFE65', '\uFE60', '\u034F', '\u115F', '\u1160', '\u3164', '\uFFA0');
        settings.ForbidRange(System.Text.Unicode.UnicodeRanges.VariationSelectors);
        for (var c = 0; c <= char.MaxValue; c++)
        {
            if (char.GetUnicodeCategory((char)c) == System.Globalization.UnicodeCategory.Format)
            {
                settings.ForbidCharacter((char)c);
            }
        }

        return JavaScriptEncoder.Create(settings);
    }

    /// <summary>Writes any value: JSON and simple types directly, the rest through the Microsoft.Extensions.AI options.</summary>
    public static void WriteValue(Utf8JsonWriter writer, object? value)
    {
        switch (value)
        {
            case null:
                writer.WriteNullValue();
                break;
            case JsonElement element:
                Readable(element).WriteTo(writer);
                break;
            case JsonNode node:
                Readable(node).WriteTo(writer);
                break;
            case string text:
                writer.WriteStringValue(text);
                break;
            case bool flag:
                writer.WriteBooleanValue(flag);
                break;
            case int number:
                writer.WriteNumberValue(number);
                break;
            case long number:
                writer.WriteNumberValue(number);
                break;
            case double number:
                writer.WriteNumberValue(number);
                break;
            case decimal number:
                writer.WriteNumberValue(number);
                break;
            default:
                // Through an element, because the default options of Microsoft.Extensions.AI indent with the line ending of the system.
                JsonSerializer.SerializeToElement(value, AIJsonUtilities.DefaultOptions.GetTypeInfo(value.GetType())).WriteTo(writer);
                break;
        }
    }
}
