using System.Buffers;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.AI;

namespace Ziarno;

/// <summary>
/// Stores the known replay metadata of a single assistant turn as JSON or as a compressed binary block of the application.
/// It does not store messages, does not run a model and does not grant permissions. The data may contain content and encrypted reasoning:
/// the application's store is responsible for access and retention. Restore only state from your own trusted store, not from browser JSON.
/// </summary>
[System.Diagnostics.CodeAnalysis.Experimental(ZiarnoDiagnostics.TurnState)]
public static class ZiarnoTurnState
{
    /// <summary>Largest UTF-8 state, including the version and field names.</summary>
    public const int MaxStateBytes = 1024 * 1024;

    private const int MaxCompressedFrameMarginBytes = 256;

    private const int MaxZstdWindowLog2 = 23; // 8 MiB per RFC 9659; limits the window memory of the native decoder.

    private static ReadOnlySpan<byte> BrotliMagic => "ZTS1"u8;

    private static ReadOnlySpan<byte> ZstdMagic => "ZTS2"u8;

    private static ReadOnlySpan<byte> DeflateMagic => "ZTS3"u8;

    private static readonly string[][] Groups =
    [
        ["ziarno.openai.output", "ziarno.openai.model", "ziarno.openai.provider"],
        ["ziarno.google.content", "ziarno.google.model", "ziarno.google.provider"],
        ["ziarno.anthropic.content", "ziarno.anthropic.provider"],
    ];

    /// <summary>Marker of a pinned Responses route (LiteLlmResponsesRevision); an optional addition to the OpenAI group.</summary>
    private const string OpenAIScope = "ziarno.openai.responses_scope";

    private static readonly string[] Keys = [.. Groups.SelectMany(group => group), OpenAIScope];

    /// <summary>
    /// Copies only the known OpenAI, Google and Anthropic replay metadata. Returns null when there is none.
    /// Visible content, tools and other AdditionalProperties stay in the application's MEAI message contract.
    /// A partial, wrongly typed or too large state is an error; the method does not serialize arbitrary objects or use reflection.
    /// </summary>
    public static JsonElement? Capture(ChatMessage message)
    {
        using var buffer = CaptureUtf8Stream(message);
        if (buffer is null) return null;
        using var document = JsonDocument.Parse(buffer.GetBuffer().AsMemory(0, checked((int)buffer.Length)));
        return document.RootElement.Clone();
    }

    /// <summary>
    /// Copies the known replay metadata into a self-describing, compressed binary block. Returns <c>null</c> when the message has no
    /// replay metadata. The default format (<see cref="ZiarnoTurnStateCompression.Auto"/>) can be read on both TFMs and on a server of
    /// any version: Brotli <c>ZTS1</c> outside the browser, and in a WebAssembly/WASI browser (where .NET 11 has neither Brotli nor Zstandard,
    /// <c>UnsupportedOSPlatform("browser")</c>) Deflate in a ZLib wrapper, <c>ZTS3</c>, readable everywhere.
    /// </summary>
    public static byte[]? CaptureCompressed(ChatMessage message, CompressionLevel compressionLevel = CompressionLevel.Fastest) =>
        CaptureCompressed(message, ZiarnoTurnStateCompression.Auto, compressionLevel, IsRestrictedPlatform);

    /// <summary>
    /// Like <see cref="CaptureCompressed(ChatMessage, CompressionLevel)"/>, but with an explicit format. <see cref="ZiarnoTurnStateCompression.Zstandard"/>
    /// (<c>ZTS2</c>) works only on <c>net11.0</c> outside the browser and produces a state unreadable on <c>net10.0</c> and in the browser; choose
    /// it deliberately, when all reading processes run on .NET 11 on the server side. Brotli (<c>ZTS1</c>) works only outside the browser.
    /// A format unavailable on the current platform ends with a <see cref="PlatformNotSupportedException"/> that says what to choose instead.
    /// </summary>
    public static byte[]? CaptureCompressed(
        ChatMessage message,
        ZiarnoTurnStateCompression format,
        CompressionLevel compressionLevel = CompressionLevel.Fastest) =>
        CaptureCompressed(message, format, compressionLevel, IsRestrictedPlatform);

    /// <summary>
    /// Variant with an explicit "platform without Brotli and Zstandard" flag (WebAssembly/WASI browser), which makes it possible to test the
    /// browser branch on a server.
    /// </summary>
    internal static byte[]? CaptureCompressed(ChatMessage message, ZiarnoTurnStateCompression format, CompressionLevel compressionLevel, bool restrictedPlatform)
    {
        ValidateCompressionLevel(compressionLevel);
        var frame = ResolveFormat(format, restrictedPlatform);
        using var raw = CaptureUtf8Stream(message);
        if (raw is null) return null;
        return CompressFrame(frame, raw.GetBuffer().AsSpan(0, checked((int)raw.Length)), compressionLevel);
    }

    /// <summary>
    /// Atomically replaces the known replay metadata in the message, keeping the content and the other properties.
    /// Null (also JSON null) removes earlier replay metadata. A validation error changes nothing.
    /// The provider/model binding and the match with the content are still checked by the providers; the helper does not bypass their degradation.
    /// </summary>
    public static void Restore(ChatMessage message, JsonElement? state)
    {
        ArgumentNullException.ThrowIfNull(message);
        var selected = new Dictionary<string, string>(StringComparer.Ordinal);
        if (state is { ValueKind: not JsonValueKind.Null } value)
        {
            RequireAssistant(message);
            if (value.ValueKind != JsonValueKind.Object) throw Invalid("The turn state must be a JSON object.");
            var raw = value.GetRawText();
            if (raw.Length > MaxStateBytes || Encoding.UTF8.GetByteCount(raw) > MaxStateBytes)
                throw Invalid("The turn state exceeds the UTF-8 byte limit.");
            ParseVerifiedObject(value, selected, nameof(state));
        }

        ApplySelected(message, selected);
    }

    /// <summary>
    /// Atomically restores the known replay metadata from a compressed binary block (<see cref="CaptureCompressed(ChatMessage, CompressionLevel)"/>).
    /// A <c>null</c> value removes earlier replay metadata from the message; a damaged frame or exceeding <see cref="MaxStateBytes"/>
    /// after decompression throws <see cref="ArgumentException"/> without modifying the message. Reads Deflate (<c>ZTS3</c>) everywhere, Brotli
    /// (<c>ZTS1</c>) outside the browser and Zstandard (<c>ZTS2</c>) on <c>net11.0</c> outside the browser.
    /// </summary>
    public static void RestoreCompressed(ChatMessage message, byte[]? compressedState)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (compressedState is null)
        {
            ApplySelected(message, new Dictionary<string, string>(StringComparer.Ordinal));
            return;
        }

        RestoreCompressed(message, compressedState.AsSpan());
    }

    /// <summary>
    /// Atomically restores the known replay metadata from a non-empty compressed binary block (<see cref="CaptureCompressed(ChatMessage, CompressionLevel)"/>).
    /// Decompression stops reading as soon as <see cref="MaxStateBytes"/> is exceeded (protection against a decompression bomb).
    /// Reads <c>ZTS3</c> (Deflate/ZLib) everywhere, <c>ZTS1</c> (Brotli) outside the browser and <c>ZTS2</c> (Zstandard) on <c>net11.0</c> outside
    /// the browser. A frame that the platform cannot decompress leaves the message unchanged: in the browser it ends with a
    /// <see cref="PlatformNotSupportedException"/> with instructions, and <c>ZTS2</c> on <c>net10.0</c> with an <see cref="ArgumentException"/>.
    /// </summary>
    public static void RestoreCompressed(ChatMessage message, ReadOnlySpan<byte> compressedState) =>
        RestoreCompressed(message, compressedState, IsRestrictedPlatform);

    internal static void RestoreCompressed(ChatMessage message, ReadOnlySpan<byte> compressedState, bool restrictedPlatform)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (compressedState.IsEmpty)
            throw Invalid("The compressed turn state is empty; use null to remove the state.", parameter: nameof(compressedState));
        RequireAssistant(message);
        if (compressedState.Length < 5)
            throw Invalid("The compressed turn state has an invalid header.", parameter: nameof(compressedState));
        if (compressedState.Length > MaxStateBytes + MaxCompressedFrameMarginBytes)
            throw Invalid("The compressed turn state exceeds the frame size limit.", parameter: nameof(compressedState));

        var header = compressedState[..4];
        ZiarnoTurnStateCompression frame;
        if (header.SequenceEqual(ZstdMagic)) frame = ZiarnoTurnStateCompression.Zstandard;
        else if (header.SequenceEqual(BrotliMagic)) frame = ZiarnoTurnStateCompression.Brotli;
        else if (header.SequenceEqual(DeflateMagic)) frame = ZiarnoTurnStateCompression.Deflate;
        else throw Invalid("Unknown format of the compressed turn state.", parameter: nameof(compressedState));

        if (frame == ZiarnoTurnStateCompression.Zstandard)
        {
#if NET11_0_OR_GREATER
            if (restrictedPlatform)
                throw new PlatformNotSupportedException(
                    "A ZTS2 (Zstandard) turn state cannot be read in a WebAssembly/WASI browser, because .NET has no Zstandard there. " +
                    "Read it on the server or write the default format (CaptureCompressed without a format: ZTS1 on the server, ZTS3 in the browser).");
#else
            throw Invalid("The turn state uses Zstandard compression (ZTS2), which requires .NET 11.", parameter: nameof(compressedState));
#endif
        }
        else if (frame == ZiarnoTurnStateCompression.Brotli && restrictedPlatform)
        {
            throw new PlatformNotSupportedException(
                "A ZTS1 (Brotli) turn state cannot be read in a WebAssembly/WASI browser, because .NET has no Brotli there. " +
                "Read it on the server or write the default format in the browser (ZTS3, Deflate).");
        }

        var payloadLength = compressedState.Length - 4;
        var rented = ArrayPool<byte>.Shared.Rent(payloadLength);
        byte[] decompressed;
        try
        {
            compressedState[4..].CopyTo(rented);
            using var input = new MemoryStream(rented, 0, payloadLength, writable: false);
            using Stream decompressor = CreateDecompressor(input, frame);
            decompressed = ReadBoundedBytes(decompressor, MaxStateBytes, nameof(compressedState));
        }
        catch (ArgumentException)
        {
            throw;
        }
        catch (Exception failure) when (failure is InvalidDataException or IOException)
        {
            throw Invalid("The compressed turn state is damaged.", failure, nameof(compressedState));
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(decompressed);
        }
        catch (JsonException failure)
        {
            throw Invalid("The decompressed turn state is not valid JSON.", failure, nameof(compressedState));
        }

        using (document)
        {
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                throw Invalid("The turn state must be a JSON object.", parameter: nameof(compressedState));
            var selected = new Dictionary<string, string>(StringComparer.Ordinal);
            ParseVerifiedObject(document.RootElement, selected, nameof(compressedState));
            ApplySelected(message, selected);
        }
    }

    private static MemoryStream? CaptureUtf8Stream(ChatMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);
        var selected = new Dictionary<string, string>(StringComparer.Ordinal);
        if (message.AdditionalProperties is not null)
        {
            foreach (var key in Keys)
            {
                if (!message.AdditionalProperties.TryGetValue(key, out var value)) continue;
                var text = value switch
                {
                    string s => s,
                    JsonElement { ValueKind: JsonValueKind.String } e => e.GetString()!,
                    _ => throw Invalid("Turn metadata must be text.", parameter: nameof(message)),
                };
                selected.Add(key, text);
            }
        }

        if (selected.Count == 0) return null;
        RequireAssistant(message);
        Validate(selected, nameof(message));
        var buffer = new MemoryStream();
        try
        {
            using (var writer = new Utf8JsonWriter(buffer))
            {
                writer.WriteStartObject();
                writer.WriteNumber("version", 1);
                writer.WriteStartObject("properties");
                foreach (var key in Keys)
                    if (selected.TryGetValue(key, out var value)) writer.WriteString(key, value);
                writer.WriteEndObject();
                writer.WriteEndObject();
            }

            if (buffer.Length > MaxStateBytes) throw Invalid("The turn state exceeds the UTF-8 byte limit.", parameter: nameof(message));
            return buffer;
        }
        catch
        {
            buffer.Dispose();
            throw;
        }
    }

    private static bool IsRestrictedPlatform => OperatingSystem.IsBrowser() || OperatingSystem.IsWasi();

    private static ZiarnoTurnStateCompression ResolveFormat(ZiarnoTurnStateCompression format, bool restrictedPlatform)
    {
        switch (format)
        {
            case ZiarnoTurnStateCompression.Auto:
                return restrictedPlatform ? ZiarnoTurnStateCompression.Deflate : ZiarnoTurnStateCompression.Brotli;
            case ZiarnoTurnStateCompression.Deflate:
                return format;
            case ZiarnoTurnStateCompression.Brotli:
                if (restrictedPlatform)
                    throw new PlatformNotSupportedException(
                        "Brotli (ZTS1) is not available in a WebAssembly/WASI browser. Use ZiarnoTurnStateCompression.Auto or Deflate (ZTS3).");
                return format;
            case ZiarnoTurnStateCompression.Zstandard:
#if NET11_0_OR_GREATER
                if (restrictedPlatform)
                    throw new PlatformNotSupportedException(
                        "Zstandard (ZTS2) is not available in a WebAssembly/WASI browser. Use ZiarnoTurnStateCompression.Auto or Deflate (ZTS3).");
                return format;
#else
                throw new PlatformNotSupportedException(
                    "Zstandard (ZTS2) requires .NET 11. On net10.0 use ZiarnoTurnStateCompression.Auto (Brotli, ZTS1).");
#endif
            default:
                throw new ArgumentOutOfRangeException(nameof(format), format, "Unsupported turn state format.");
        }
    }

    private static byte[] CompressFrame(ZiarnoTurnStateCompression frame, ReadOnlySpan<byte> utf8, CompressionLevel level)
    {
        using var output = new MemoryStream(Math.Min(utf8.Length + 32, 65_536));
        output.Write(frame switch
        {
            ZiarnoTurnStateCompression.Zstandard => ZstdMagic,
            ZiarnoTurnStateCompression.Deflate => DeflateMagic,
            _ => BrotliMagic,
        });
        using (Stream compressor = CreateCompressor(output, level, frame))
        {
            compressor.Write(utf8);
        }

        return output.ToArray();
    }

    // Called only after ResolveFormat or after the platform check in RestoreCompressed, so Brotli and Zstandard never reach the browser.
    private static Stream CreateCompressor(Stream output, CompressionLevel level, ZiarnoTurnStateCompression frame)
    {
        switch (frame)
        {
            case ZiarnoTurnStateCompression.Deflate:
                return new ZLibStream(output, level, leaveOpen: true);
#if NET11_0_OR_GREATER
            case ZiarnoTurnStateCompression.Zstandard when !OperatingSystem.IsBrowser() && !OperatingSystem.IsWasi():
                return level == CompressionLevel.SmallestSize
                    ? new ZstandardStream(output, new ZstandardCompressionOptions { Quality = ZstandardCompressionOptions.MaxQuality, WindowLog2 = MaxZstdWindowLog2 }, leaveOpen: true)
                    : new ZstandardStream(output, level, leaveOpen: true);
#endif
            case ZiarnoTurnStateCompression.Brotli:
                return new BrotliStream(output, level, leaveOpen: true);
            default:
                throw new PlatformNotSupportedException("The turn state format is not available on this platform.");
        }
    }

    private static Stream CreateDecompressor(Stream input, ZiarnoTurnStateCompression frame)
    {
        switch (frame)
        {
            case ZiarnoTurnStateCompression.Deflate:
                return new ZLibStream(input, CompressionMode.Decompress, leaveOpen: true);
#if NET11_0_OR_GREATER
            case ZiarnoTurnStateCompression.Zstandard when !OperatingSystem.IsBrowser() && !OperatingSystem.IsWasi():
                return new ZstandardStream(input, new ZstandardDecompressionOptions { MaxWindowLog2 = MaxZstdWindowLog2 }, leaveOpen: true);
#endif
            case ZiarnoTurnStateCompression.Brotli:
                return new BrotliStream(input, CompressionMode.Decompress, leaveOpen: true);
            default:
                throw new PlatformNotSupportedException("The turn state format is not available on this platform.");
        }
    }

    private static byte[] ReadBoundedBytes(Stream source, int maxBytes, string parameter)
    {
        using var output = new MemoryStream();
        var scratch = ArrayPool<byte>.Shared.Rent(8192);
        try
        {
            var total = 0;
            while (true)
            {
                var read = source.Read(scratch, 0, scratch.Length);
                if (read == 0)
                {
                    return output.ToArray();
                }

                total += read;
                if (total > maxBytes)
                {
                    throw Invalid("The turn state exceeds the UTF-8 byte limit.", parameter: parameter);
                }

                output.Write(scratch, 0, read);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(scratch);
        }
    }

    private static void ValidateCompressionLevel(CompressionLevel compressionLevel)
    {
        if (!Enum.IsDefined(compressionLevel))
            throw new ArgumentOutOfRangeException(nameof(compressionLevel), compressionLevel, "Unsupported compression level.");
    }

    private static void ParseVerifiedObject(JsonElement value, Dictionary<string, string> selected, string parameter)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        JsonElement properties = default;
        var version = false;
        foreach (var property in value.EnumerateObject())
        {
            if (!names.Add(property.Name)) throw Invalid("The turn state has a duplicate field.", parameter: parameter);
            switch (property.Name)
            {
                case "version":
                    if (property.Value.ValueKind != JsonValueKind.Number || !property.Value.TryGetInt32(out var number) || number != 1)
                        throw Invalid("Unsupported turn state version.", parameter: parameter);
                    version = true;
                    break;
                case "properties":
                    properties = property.Value;
                    break;
                default:
                    throw Invalid("The turn state contains an unknown field.", parameter: parameter);
            }
        }

        if (!version || properties.ValueKind != JsonValueKind.Object) throw Invalid("The turn state is incomplete.", parameter: parameter);
        foreach (var property in properties.EnumerateObject())
        {
            if (!Known(property.Name) || property.Value.ValueKind != JsonValueKind.String)
                throw Invalid("The turn state contains unknown or invalid metadata.", parameter: parameter);
            if (!selected.TryAdd(property.Name, property.Value.GetString()!)) throw Invalid("The turn state has duplicate metadata.", parameter: parameter);
        }

        if (selected.Count == 0) throw Invalid("The turn state contains no provider metadata; use null to remove the state.", parameter: parameter);
        Validate(selected, parameter);
    }

    private static void ApplySelected(ChatMessage message, Dictionary<string, string> selected)
    {
        var replacement = new AdditionalPropertiesDictionary();
        if (message.AdditionalProperties is not null)
            foreach (var property in message.AdditionalProperties)
                if (!Owned(property.Key)) replacement.Add(property.Key, property.Value);
        foreach (var property in selected) replacement.Add(property.Key, property.Value);
        message.AdditionalProperties = replacement.Count == 0 ? null : replacement;
    }

    private static void Validate(Dictionary<string, string> values, string parameter)
    {
        long bytes = 0;
        foreach (var pair in values)
        {
            var text = pair.Value;
            if (string.IsNullOrWhiteSpace(text) || text.Length > MaxStateBytes) throw Invalid("The turn metadata is empty or too large.", parameter: parameter);
            for (var i = 0; i < text.Length; i++)
            {
                if (!char.IsSurrogate(text[i])) continue;
                if (!char.IsHighSurrogate(text[i]) || i + 1 >= text.Length || !char.IsLowSurrogate(text[i + 1]))
                    throw Invalid("The turn metadata contains an invalid UTF-16 pair.", parameter: parameter);
                i++;
            }

            bytes += Encoding.UTF8.GetByteCount(text);
            if (bytes > MaxStateBytes) throw Invalid("The turn state exceeds the UTF-8 byte limit.", parameter: parameter);
        }

        if (values.ContainsKey(OpenAIScope) && !values.ContainsKey(Groups[0][0]))
            throw Invalid("Part of the provider metadata is missing in the turn state.", parameter: parameter);

        foreach (var group in Groups)
        {
            var count = group.Count(values.ContainsKey);
            if (count == 0) continue;
            if (count != group.Length) throw Invalid("Part of the provider metadata is missing in the turn state.", parameter: parameter);
            try
            {
                using var raw = JsonDocument.Parse(values[group[0]]);
                if (raw.RootElement.ValueKind != JsonValueKind.Array) throw Invalid("The provider's native turn must be a JSON array.", parameter: parameter);
            }
            catch (JsonException failure) { throw Invalid("The provider's native turn is invalid JSON.", failure, parameter); }
        }
    }

    private static bool Known(string key) => Keys.Contains(key, StringComparer.Ordinal);
    private static bool Owned(string key) => Keys.Contains(key, StringComparer.OrdinalIgnoreCase);
    private static void RequireAssistant(ChatMessage message)
    {
        if (message.Role != ChatRole.Assistant) throw Invalid("Replay state belongs to an assistant message.", parameter: nameof(message));
    }

    private static ArgumentException Invalid(string message, Exception? inner = null, string parameter = "state") => new(message, parameter, inner);
}

/// <summary>Format of a compressed turn state (<see cref="ZiarnoTurnState.CaptureCompressed(ChatMessage, ZiarnoTurnStateCompression, CompressionLevel)"/>).</summary>
[System.Diagnostics.CodeAnalysis.Experimental(ZiarnoDiagnostics.TurnState)]
public enum ZiarnoTurnStateCompression
{
    /// <summary>Default, readable where it was written and on a server of any version: Brotli <c>ZTS1</c> outside the browser, Deflate <c>ZTS3</c> in a WebAssembly/WASI browser.</summary>
    Auto = 0,

    /// <summary>Brotli (<c>ZTS1</c>): readable on <c>net10.0</c> and <c>net11.0</c> outside the browser.</summary>
    Brotli = 1,

    /// <summary>Deflate in a ZLib wrapper with an Adler-32 checksum (<c>ZTS3</c>): readable on every platform, including the browser.</summary>
    Deflate = 2,

    /// <summary>Zstandard (<c>ZTS2</c>): only <c>net11.0</c> outside the browser; unreadable on <c>net10.0</c> and in the browser.</summary>
    Zstandard = 3,
}
