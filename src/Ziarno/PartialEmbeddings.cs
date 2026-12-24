using Microsoft.Extensions.AI;

namespace Ziarno;

/// <summary>
/// Vectors of the batches computed before a later batch failed or was canceled. The provider attaches them to the exception, and the retry layer then sends
/// only the missing texts: the finished batches are already paid for. The same file is linked into the provider packages.
/// </summary>
internal static class PartialEmbeddings
{
    private const string VectorsKey = "ziarno.embeddings.partial_vectors";
    private const string UsageKey = "ziarno.embeddings.partial_usage";

    /// <summary><paramref name="vectors"/> in the order of the request texts; null means a text without a vector; <paramref name="usage"/> is null when no answer said anything about it.</summary>
    public static void Attach(Exception error, Embedding<float>?[] vectors, UsageDetails? usage)
    {
        error.Data[VectorsKey] = vectors;
        error.Data[UsageKey] = usage;
    }

    /// <summary>Takes the vectors from the exception so that they do not reach the application or the log with it.</summary>
    public static (Embedding<float>?[] Vectors, UsageDetails? Usage)? Take(Exception error, int inputs)
    {
        var partial = error.Data[VectorsKey] is Embedding<float>?[] vectors && vectors.Length == inputs
            ? (vectors, error.Data[UsageKey] as UsageDetails)
            : ((Embedding<float>?[], UsageDetails?)?)null;
        error.Data.Remove(VectorsKey);
        error.Data.Remove(UsageKey);
        return partial;
    }
}
