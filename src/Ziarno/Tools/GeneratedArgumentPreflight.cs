using System.Text.Json;
using System.Buffers;
using System.Text.Encodings.Web;
using Microsoft.Extensions.AI;

namespace Ziarno.Tools;

public abstract partial class GeneratedAIFunction
{
    /// <summary>
    /// Opt-in of the newer generator to check its own readers without the domain method. Null means an older generator or
    /// an unsupported representation and keeps the former validation scope. In ReadJson subtrees only what
    /// <see cref="CheckJson"/> judges is checked.
    /// </summary>
    protected virtual bool? PreflightArgumentsCore(AIFunctionArguments arguments) => null;

    internal bool? PreflightArguments(AIFunctionArguments arguments)
    {
        try { return PreflightArgumentsCore(arguments); }
        catch (PreflightNotApplicableException) { return null; }
        catch (Exception ex) when (ex is ArgumentException or JsonException or OverflowException or InvalidOperationException) { return false; }
    }

    /// <summary>The readers refuse a value. Arguments that are only over the budget of the check are left to the call, whose readers have none.</summary>
    internal bool RefusesArguments(AIFunctionArguments arguments)
    {
        try { return PreflightArgumentsCore(arguments) == false; }
        catch (Exception ex) when (ex is PreflightNotApplicableException or PreflightLimitException) { return false; }
        catch (Exception ex) when (ex is ArgumentException or JsonException or OverflowException or InvalidOperationException) { return true; }
    }

    /// <summary>Budget for the checked readers only: 256 KiB, 32 levels of own arrays, 65,536 visits.</summary>
    protected sealed class ArgumentPreflight
    {
        private int _bytes = 2;
        private int _visits;
        private int _depth;
        private int _arguments;

        public ArgumentPreflight() { }

        internal void Input(JsonElement value, string name)
        {
            if (name.Length > 262144 || (value.ValueKind == JsonValueKind.Array && value.GetArrayLength() > 65536)) throw Limit();
            var overhead = System.Text.Encoding.UTF8.GetByteCount(name) + 3 + (_arguments++ > 0 ? 1 : 0);
            if (overhead > 262144 - _bytes) throw Limit();
            var sink = new ByteBudget(262144 - _bytes - overhead);
            using (var writer = new Utf8JsonWriter(sink, new JsonWriterOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
            {
                value.WriteTo(writer); // JSON DOM, without GetRawText of the whole document and without serializing arbitrary CLR objects.
                writer.Flush();
            }
            _bytes += overhead + sink.Written;
            Visit();
        }

        internal void Visit()
        {
            if (++_visits > 65536) throw Limit();
        }

        internal IDisposable Array(int count)
        {
            if (count > 65536 - _visits || ++_depth > 32) throw Limit();
            return new Depth(this);
        }

        private static PreflightLimitException Limit() => new("The limit for checking the arguments of a generated tool was exceeded.");

        private sealed class ByteBudget(int max) : IBufferWriter<byte>
        {
            private byte[] _buffer = new byte[256];
            public int Written { get; private set; }
            public void Advance(int count)
            {
                if (count < 0 || count > _buffer.Length || count > max - Written) throw Limit();
                Written += count;
            }
            public Memory<byte> GetMemory(int sizeHint = 0)
            {
                // Utf8JsonWriter may reserve space for the worst-case escaping; the scratch buffer has a fixed upper limit.
                if (sizeHint > 6 * 262144 + 256) throw Limit();
                if (_buffer.Length < sizeHint) _buffer = new byte[sizeHint];
                return _buffer;
            }
            public Span<byte> GetSpan(int sizeHint = 0) => GetMemory(sizeHint).Span;
        }

        private sealed class Depth(ArgumentPreflight owner) : IDisposable
        {
            public void Dispose() => owner._depth--;
        }
    }

    /// <summary>The same normalization as the binder, without serializing an arbitrary DTO or a JsonValue from CLR.</summary>
    protected static bool TryGetPreflightArgument(AIFunctionArguments arguments, string name, ArgumentPreflight scope, out JsonElement value)
    {
        if (!arguments.TryGetValue(name, out var raw)) { value = default; return false; }
        if (raw is not (null or JsonElement or JsonDocument or string or bool or byte or sbyte or short or ushort
            or int or uint or long or ulong or float or double or decimal or Guid or DateTime or DateTimeOffset or DateOnly or TimeOnly or Enum))
            throw new PreflightNotApplicableException();
        if (raw is string text && text.Length > 262144) throw new PreflightLimitException("An argument of a generated tool exceeds the checking limit.");
        try
        {
            if (!TryGetArgument(arguments, name, out value)) return false;
            scope.Input(value, name);
            return true;
        }
        catch (ObjectDisposedException) { throw new PreflightNotApplicableException(); }
    }

    /// <summary>
    /// An argument read by System.Text.Json, for <see cref="CheckJson"/>. False when it is missing or not in JSON yet; the check then
    /// waits for the call. Such an argument does not count toward the budget of the checked readers, so a large document is not refused.
    /// </summary>
    protected static bool TryGetJsonArgument(AIFunctionArguments arguments, string name, out JsonElement value)
    {
        value = default;
        try { return arguments.TryGetValue(name, out var raw) && raw is null or JsonElement or JsonDocument or string && TryGetArgument(arguments, name, out value); }
        catch (ObjectDisposedException) { throw new PreflightNotApplicableException(); }
    }

    /// <summary>Visits an own array with the same envelope parser as ReadArray; creates neither a result nor a DTO.</summary>
    protected static void PreflightArray(JsonElement value, string name, ArgumentPreflight scope,
        Action<JsonElement, string, ArgumentPreflight> inspect)
    {
        var array = ArrayValue(value, name);
        using var depth = scope.Array(array.GetArrayLength());
        var index = 0;
        foreach (var item in array.EnumerateArray())
        {
            scope.Visit();
            inspect(item, $"{name}[{index++}]", scope);
        }
    }

    private sealed class PreflightNotApplicableException : Exception;

    private sealed class PreflightLimitException(string message) : ArgumentException(message);
}
