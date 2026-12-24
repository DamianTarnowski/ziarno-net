namespace Ziarno;

/// <summary>
/// Reorders passages by relevance to a query (reranking), typically the largest single quality gain in RAG.
/// Microsoft.Extensions.AI has no such abstraction. Possible implementations: a ranking model (Vertex Ranking API), a listwise LLM
/// (any chat model), or a decision model.
/// </summary>
public interface IReranker
{
    /// <summary>The best <paramref name="top"/> passages: indexes into <paramref name="passages"/> with a score, best first.</summary>
    Task<IReadOnlyList<RerankResult>> RerankAsync(string query, IReadOnlyList<string> passages, int top, CancellationToken cancellationToken = default);
}

/// <summary>
/// A reranker that shortens passages itself before sending them. A retrieval layer can fit the context and heading to this limit so that
/// the end of the content is not lost, and can report passages that were shortened anyway.
/// A wrapper around a reranker should pass on the value of the wrapped reranker; otherwise its limit is not visible.
/// </summary>
public interface IRerankPassageLimit
{
    /// <summary>Maximum number of characters of one passage sent to the model; null when the reranker does not shorten on the application side.</summary>
    int? MaxPassageChars { get; }
}

/// <summary>Reranking result: the index of the passage in the input list and its score (higher is more relevant).</summary>
public readonly record struct RerankResult(int Index, double Score);
