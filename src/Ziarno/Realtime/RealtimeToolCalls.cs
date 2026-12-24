using Microsoft.Extensions.AI;

namespace Ziarno;

/// <summary>Execution of tool calls in a voice session (the tool loop itself comes from Microsoft.Extensions.AI).</summary>
internal static class RealtimeToolCalls
{
    private static string TruncatedNotice => ZiarnoTexts.Polish
        ? "Błąd: odpowiedź z tym wywołaniem została ucięta przez limit długości — narzędzie nie zostało wykonane. Jeśli nadal jest potrzebne, wywołaj je ponownie."
        : "Error: the response with this call was cut off by the output limit, so the tool was not executed. If you still need it, call it again.";

    /// <summary>
    /// The loop does not look at <see cref="FunctionCallContent.Exception"/> and would run the tool with empty or default arguments. A call
    /// that the provider marked as cut off (<see cref="LlmErrorKind.OutputTruncated"/>), or whose arguments are unreadable or outside the
    /// schema (as in chat), does not run: the model gets an error.
    /// </summary>
    public static ValueTask<object?> InvokeAsync(FunctionInvocationContext context, bool detailedErrors, CancellationToken cancellationToken) =>
        context.CallContent.Exception is LlmException { Kind: LlmErrorKind.OutputTruncated } ? new ValueTask<object?>(TruncatedNotice)
        : Tools.ToolArguments.Refusal(context.Function, context.CallContent, detailedErrors) is { } refusal ? new ValueTask<object?>(refusal)
        : context.Function.InvokeAsync(context.Arguments, cancellationToken);
}
