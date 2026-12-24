using System.Text.Json;

namespace Ziarno.Tools.Execution;

/// <summary>Restricted replay format. Zero means neither a null result nor a correctly saved value.</summary>
[System.Diagnostics.CodeAnalysis.Experimental(ZiarnoDiagnostics.ToolJournal)]
public enum ToolStoredResultKind { Null = 1, Text = 2, Json = 3 }

/// <summary>
/// Explicitly stored tool result. Supports only null, string and JsonElement, up to 64 KiB of UTF-8.
/// The data may be personal: the application chooses retention and permissions; the result is never part of the metadata audit.
/// </summary>
[System.Diagnostics.CodeAnalysis.Experimental(ZiarnoDiagnostics.ToolJournal)]
public sealed record ToolStoredResult
{
    public const int MaxBytes = 65_536;

    public ToolStoredResult(ToolStoredResultKind kind, string? value)
    {
        if (!Enum.IsDefined(kind) || (kind == ToolStoredResultKind.Null ? value is not null : value is null))
            throw new ToolExecutionException(ToolExecutionErrorKind.InvalidResult);
        if (value is not null)
        {
            try
            {
                if (ExecutionValues.Utf8.GetByteCount(value) > MaxBytes)
                    throw new ToolExecutionException(ToolExecutionErrorKind.InvalidResult);
                if (kind == ToolStoredResultKind.Json)
                {
                    using var document = JsonDocument.Parse(value, new JsonDocumentOptions { MaxDepth = 32 });
                    ToolArgumentsSnapshot.ValidateJson(document.RootElement);
                }
            }
            catch (Exception ex) when (ex is ArgumentException or JsonException or InvalidOperationException)
            {
                throw new ToolExecutionException(ToolExecutionErrorKind.InvalidResult);
            }
        }
        Kind = kind;
        Value = value;
    }

    public ToolStoredResultKind Kind { get; }
    public string? Value { get; }
    public static ToolStoredResult Null { get; } = new(ToolStoredResultKind.Null, null);

    public static ToolStoredResult FromValue(object? value) => value switch
    {
        null => Null,
        ToolStoredResult stored => stored,
        string text => new(ToolStoredResultKind.Text, text),
        JsonElement element when element.ValueKind != JsonValueKind.Undefined => new(ToolStoredResultKind.Json, element.GetRawText()),
        _ => throw new ToolExecutionException(ToolExecutionErrorKind.InvalidResult),
    };

    public object? Restore()
    {
        if (Kind == ToolStoredResultKind.Null) return null;
        if (Kind == ToolStoredResultKind.Text) return Value;
        using var document = JsonDocument.Parse(Value!);
        return document.RootElement.Clone();
    }
}
