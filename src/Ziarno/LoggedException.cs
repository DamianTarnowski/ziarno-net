using System.Data.Common;
using System.Net.Http;
using System.Net.Sockets;
using Ziarno.Tools.Execution;

namespace Ziarno;

/// <summary>
/// What a log may keep of an exception thrown by an application callback, or by code that reads prompts, tool arguments and results:
/// the type, a safe error code and the stack trace, for inner exceptions too. The message is left out, because parsers and tools quote
/// their input in it. <see cref="LlmException"/> keeps its message, which describes the provider's error, whoever throws it.
/// </summary>
internal sealed class LoggedException : Exception
{
    private readonly string? _stackTrace;

    private LoggedException(Exception error)
        : base(Describe(error), error.InnerException is { } inner ? From(inner) : null)
    {
        _stackTrace = error.StackTrace;
        HResult = error.HResult;
    }

    /// <summary>Method names and source lines of the original exception; never argument values.</summary>
    public override string? StackTrace => _stackTrace;

    public static LoggedException From(Exception error) => error as LoggedException ?? new(error);

    private static string Describe(Exception error)
    {
        var type = error.GetType().FullName ?? error.GetType().Name;
        var detail = error switch
        {
            LlmException llm => $"{llm.Kind}, {llm.Message}",
            ToolExecutionException tool => tool.Kind.ToString(),
            HttpRequestException { StatusCode: { } status } => ((int)status).ToString(System.Globalization.CultureInfo.InvariantCulture),
            HttpRequestException http => http.HttpRequestError.ToString(),
            SocketException socket => socket.SocketErrorCode.ToString(),
            DbException { SqlState: { } state } => state,
            _ => null,
        };
        return detail is null ? type : $"{type} ({detail})";
    }
}
