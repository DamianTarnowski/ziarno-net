using Microsoft.Extensions.AI;

namespace Ziarno.Tools.Execution;

/// <summary>
/// A mark on an exception: the call ended before the code of the tool started, so it certainly wrote nothing. The mark names the function that knows it.
/// A call made inside a running tool says nothing about that tool, although its exception goes through it.
/// </summary>
internal static class ToolStart
{
    private const string Key = "ziarno.tool.not_started";

    public static Exception Missed(Exception error, AIFunction function)
    {
        error.Data[Key] = function;
        return error;
    }

    /// <summary>Removes the mark that <paramref name="function"/> left in a call made inside itself: the outer call has started.</summary>
    public static void Happened(Exception error, AIFunction function)
    {
        if (ReferenceEquals(error.Data[Key], function))
        {
            error.Data.Remove(Key);
        }
    }

    /// <summary>Whether <paramref name="tool"/> did not start: cancelled in its Toolbox before the call, or not accepted by its journal. If the journal did store the step, it decides about it later.</summary>
    public static bool WasMissed(Exception error, AIFunction tool) => error.Data[Key] is AIFunction function
        && (ReferenceEquals(function, tool.GetService(typeof(IToolWriteLimitBoundary))) || ReferenceEquals(function, tool.GetService(typeof(JournaledAIFunction))));
}
