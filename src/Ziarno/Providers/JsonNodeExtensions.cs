using System.Text.Json.Nodes;

namespace Ziarno.Providers;

/// <summary>AOT-compatible helpers for <see cref="JsonNode"/>.</summary>
[System.Diagnostics.CodeAnalysis.Experimental(ZiarnoDiagnostics.ProviderKit)]
public static class JsonNodeExtensions
{
    /// <summary>
    /// Adds a node to the array. <c>JsonArray.Add(new JsonObject())</c> picks the generic overload <c>Add&lt;T&gt;</c>,
    /// which relies on reflection (AOT warnings); this method always binds to <c>Add(JsonNode?)</c>.
    /// </summary>
    public static JsonArray AddNode(this JsonArray array, JsonNode? node)
    {
        ArgumentNullException.ThrowIfNull(array);
        array.Add(node);
        return array;
    }
}
