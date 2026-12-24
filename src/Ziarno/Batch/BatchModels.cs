using System.Text;
using Microsoft.Extensions.AI;

namespace Ziarno.Batch;

/// <summary>
/// One batch request: an identifier assigned by the application, plus messages and options as in a regular call
/// (<c>ai.Chat(task).GetResponseAsync(messages, options)</c>). The task adds its instructions, reasoning and output limit
/// the same way as in chat. There is no tool loop: a batch is a single model round (tool calls are returned in the response).
/// </summary>
/// <param name="CustomId">
/// Identifier used to match the result: 1–64 characters, letters, digits, "-" and "_" (an Anthropic requirement, applied to all
/// providers so that a batch can be moved between them), unique within the batch.
/// </param>
/// <param name="Messages">Messages as in <c>GetResponseAsync</c>.</param>
/// <param name="Options">Options as in <c>GetResponseAsync</c> (without <c>ModelId</c>; the task selects the model).</param>
public sealed record BatchRequest(string CustomId, IReadOnlyList<ChatMessage> Messages, ChatOptions? Options = null)
{
    /// <summary>A request with a single user message.</summary>
    public BatchRequest(string customId, string userMessage, ChatOptions? options = null)
        : this(customId, [new ChatMessage(ChatRole.User, userMessage)], options)
    {
    }
}

/// <summary>Unified batch state at the provider (OpenAI <c>status</c>, Anthropic <c>processing_status</c>).</summary>
public enum BatchStatus
{
    /// <summary>The provider is checking the input file (OpenAI <c>validating</c>).</summary>
    Validating,

    /// <summary>In progress.</summary>
    InProgress,

    /// <summary>The results are being assembled (OpenAI <c>finalizing</c>).</summary>
    Finalizing,

    /// <summary>Cancellation in progress: requests already sent to the model run to completion (up to about 10 minutes).</summary>
    Cancelling,

    /// <summary>Completed: every request has a result (a success or an error of that single request).</summary>
    Completed,

    /// <summary>Canceled: results of requests executed before the cancellation are available, the rest have the outcome "canceled".</summary>
    Cancelled,

    /// <summary>The 24 h window has passed: results of executed requests are available, the rest have the outcome "expired" (no charge).</summary>
    Expired,

    /// <summary>The whole batch was rejected (OpenAI: input file error). There are no results; see <see cref="BatchJob.Error"/> for the description.</summary>
    Failed,
}

/// <summary>Number of batch requests by outcome (providers report it with every state check).</summary>
/// <param name="Total">All requests in the batch.</param>
/// <param name="Succeeded">Succeeded.</param>
/// <param name="Failed">Failed, canceled and expired together (OpenAI does not distinguish them in the counts, Anthropic does).</param>
/// <param name="Processing">Still in progress.</param>
public sealed record BatchCounts(int Total, int Succeeded, int Failed, int Processing);

/// <summary>
/// A batch at the provider. <see cref="Id"/> is a durable identifier to save in the application database. It contains the task, the
/// model alias, the provider's batch identifier and the payer at the time of sending, so the state and results can be fetched in another
/// process (a worker, after a restart) with the correct pricing and the correct tenant in usage records. The identifier is readable and not
/// signed: whoever supplies it chooses the payer, so keep it on the server and do not accept it from a client.
/// </summary>
public sealed record BatchJob
{
    public required string Id { get; init; }

    /// <summary>The provider's identifier (<c>batch_…</c>, <c>msgbatch_…</c>), for use in the provider's console.</summary>
    public required string ProviderBatchId { get; init; }

    public required string Task { get; init; }

    /// <summary>Model alias from the configuration.</summary>
    public required string Model { get; init; }

    public required string Provider { get; init; }

    public required BatchStatus Status { get; init; }

    public required BatchCounts Counts { get; init; }

    public DateTimeOffset? CreatedAt { get; init; }

    public DateTimeOffset? EndedAt { get; init; }

    /// <summary>When the batch expires if it does not finish (24 h after sending).</summary>
    public DateTimeOffset? ExpiresAt { get; init; }

    /// <summary>Description of why the whole batch was rejected (<see cref="BatchStatus.Failed"/>).</summary>
    public string? Error { get; init; }

    /// <summary>The batch has ended (results are ready to fetch, or it was rejected as a whole); further checks will not change anything.</summary>
    public bool IsEnded => Status is BatchStatus.Completed or BatchStatus.Cancelled or BatchStatus.Expired or BatchStatus.Failed;

    /// <summary>The results can be fetched (<see cref="IZiarnoBatch.GetResultsAsync"/>).</summary>
    public bool HasResults => Status is BatchStatus.Completed or BatchStatus.Cancelled or BatchStatus.Expired;
}

/// <summary>Outcome of a single batch request.</summary>
public enum BatchItemOutcome
{
    /// <summary>No outcome, for example a stored result without this field. Never returned by a batch.</summary>
    Unknown = 0,

    Succeeded = 1,

    /// <summary>The request failed or its response could not be read. See <see cref="BatchItemResult.Error"/>; chargeability is reported separately.</summary>
    Failed = 2,

    /// <summary>The batch was canceled before the request reached the model; no charge.</summary>
    Cancelled = 3,

    /// <summary>The 24 h window passed before the request reached the model; no charge.</summary>
    Expired = 4,
}

/// <summary>
/// Whether a batch item's result may require settlement. This is the provider's information about execution, not a confirmation of an
/// invoice, of available credits or of complete token counts. The state of the whole batch does not replace assessing each item.
/// </summary>
public enum BatchChargeability
{
    /// <summary>The provider did not specify chargeability; an error must not automatically be treated as free of charge.</summary>
    Unknown = 0,

    /// <summary>Confirmed rejection, or billable work confirmed as not performed, for example canceled before execution.</summary>
    NotChargeable = 1,

    /// <summary>Execution may have generated a cost, also when reading the response ended with an error.</summary>
    PotentiallyBillable = 2,
}

/// <summary>
/// Result of a batch request: a response as from <c>GetResponseAsync</c> (with the model alias, provider and cost at the batch rate
/// in <c>AdditionalProperties</c> under <see cref="ZiarnoKeys.Model"/>, <see cref="ZiarnoKeys.Cost"/>…) or an error.
/// </summary>
public sealed record BatchItemResult(string CustomId, BatchItemOutcome Outcome, ChatResponse? Response, LlmException? Error)
{
    /// <summary>Chargeability of the item according to the provider's contract, regardless of whether the response could be read.</summary>
    public BatchChargeability Chargeability { get; init; }

    public bool Succeeded => Outcome == BatchItemOutcome.Succeeded && Response is not null;

    /// <summary>
    /// Cost at the batch rate. Null means an unknown amount or a neutral error with no charge; <see cref="Chargeability"/> distinguishes
    /// them. Missing tokens or missing pricing never confirm that the execution was free.
    /// </summary>
    public decimal? Cost { get; init; }
}

/// <summary>Batch results, with lookup by identifier and the total cost.</summary>
public sealed class BatchResults(BatchJob job, IReadOnlyList<BatchItemResult> items, decimal? cost, string? currency)
{
    private readonly Dictionary<string, BatchItemResult> _byId = items
        .Where(i => !string.IsNullOrWhiteSpace(i.CustomId))
        .GroupBy(i => i.CustomId, StringComparer.Ordinal)
        .Where(g => g.Count() == 1)
        .ToDictionary(g => g.Key, g => g.Single(), StringComparer.Ordinal);

    public BatchJob Job { get; } = job;

    /// <summary>All results (in any order; providers do not preserve the order of requests).</summary>
    public IReadOnlyList<BatchItemResult> Items { get; } = items;

    /// <summary>
    /// Full known cost of the items at the batch rate. Null if at least one potentially billable or unclassified item has an unknown
    /// cost. The known part remains available in <see cref="Items"/>; it is not the full cost of the batch.
    /// </summary>
    public decimal? Cost { get; } = cost;

    public string? Currency { get; } = currency;

    public int Succeeded => Items.Count(i => i.Succeeded);

    public int Failed => Items.Count - Succeeded;

    public BatchItemResult? this[string customId] => _byId.GetValueOrDefault(customId);

    public bool TryGet(string customId, out BatchItemResult result) => _byId.TryGetValue(customId, out result!);

    /// <summary>Response text of a request, or null (no result, error).</summary>
    public string? Text(string customId) => this[customId] is { Succeeded: true } r ? r.Response!.Text : null;
}

/// <summary>
/// Durable batch identifier (<see cref="BatchJob.Id"/>): <c>zb1:{task}:{alias}:{provider id}[:{tenant}[:{user}[:{cost scope}]]]</c>,
/// with the tenant, user and scope in base64url (an empty user before a scope means a batch without a user). A task or alias set in code may
/// contain ":"; the prefix is then <c>zb2</c> and the task, alias and provider identifier are in base64url too.
/// </summary>
internal sealed record BatchHandle(string Task, string Model, string ProviderBatchId, Budgets.BudgetSubject? Payer)
{
    private const string Prefix = "zb1";
    private const string EncodedPrefix = "zb2";

    public override string ToString()
    {
        List<string> parts = [Prefix, Task, Model, ProviderBatchId];
        if (parts.Any(p => p.Contains(':')))
        {
            parts = [EncodedPrefix, Encode(Task), Encode(Model), Encode(ProviderBatchId)];
        }

        if (Payer is { } payer)
        {
            parts.Add(Encode(payer.Tenant));
            if (payer.User is { } user)
            {
                parts.Add(Encode(user));
            }
            else if (payer.Scope is not null)
            {
                parts.Add("");
            }

            if (payer.Scope is { } scope)
            {
                parts.Add(Encode(scope));
            }
        }

        return string.Join(':', parts);
    }

    public static BatchHandle Parse(string id)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        var parts = id.Split(':');
        if (parts.Length is < 4 or > 7 || parts[0] is not (Prefix or EncodedPrefix) || parts.Take(4).Any(p => p.Length == 0))
        {
            throw new ArgumentException(
                $"'{id}' is not a Ziarno batch identifier (BatchJob.Id: zb1:task:model:id[:tenant[:user[:scope]]]).", nameof(id));
        }

        var encoded = parts[0] == EncodedPrefix;
        var payer = parts.Length >= 5
            ? new Budgets.BudgetSubject(Decode(parts[4], id), parts.Length == 6 || (parts.Length == 7 && parts[5].Length > 0) ? Decode(parts[5], id) : null)
            {
                Scope = parts.Length == 7 ? Decode(parts[6], id) : null,
            }
            : null;
        return encoded
            ? new BatchHandle(Decode(parts[1], id), Decode(parts[2], id), Decode(parts[3], id), payer)
            : new BatchHandle(parts[1], parts[2], parts[3], payer);
    }

    private static string Encode(string value) =>
        Convert.ToBase64String(Encoding.UTF8.GetBytes(value)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static string Decode(string value, string id)
    {
        try
        {
            var base64 = value.Replace('-', '+').Replace('_', '/');
            base64 = base64.PadRight(base64.Length + ((4 - (base64.Length % 4)) % 4), '=');
            return Encoding.UTF8.GetString(Convert.FromBase64String(base64));
        }
        catch (FormatException ex)
        {
            throw new ArgumentException($"'{id}': damaged batch identifier.", nameof(id), ex);
        }
    }
}
