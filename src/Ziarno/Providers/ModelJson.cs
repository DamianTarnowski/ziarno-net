using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace Ziarno.Providers;

/// <summary>
/// Reading application types from JSON written by a model. The discriminator of a derived type (<c>$type</c>) may come after other fields: models do not
/// keep the order of the schema (Gemini usually writes it last), and System.Text.Json by default accepts it only as the first field.
/// </summary>
internal static class ModelJson
{
    private static readonly ConditionalWeakTable<JsonSerializerOptions, JsonSerializerOptions> Derived = new();

    /// <summary>The options of the application, with the fields accepted in any order; the same contract and the same schema.</summary>
    public static JsonSerializerOptions InAnyOrder(JsonSerializerOptions options)
    {
        if (options.AllowOutOfOrderMetadataProperties || options.TypeInfoResolver is null)
        {
            return options;
        }

        return Derived.GetValue(options, static source =>
        {
            source.MakeReadOnly();   // as every use of the options does; a later change would not reach the copy
            var copy = new JsonSerializerOptions(source) { AllowOutOfOrderMetadataProperties = true };
            copy.MakeReadOnly();
            return copy;
        });
    }

    /// <summary>
    /// The same for one type. Metadata that is not the one its options give for the type stays as it is: the application may have changed it, and the
    /// copy of the options would not know the change.
    /// </summary>
    public static JsonTypeInfo<T> InAnyOrder<T>(JsonTypeInfo<T> typeInfo)
    {
        var options = InAnyOrder(typeInfo.Options);
        return ReferenceEquals(options, typeInfo.Options)
            || !typeInfo.Options.TryGetTypeInfo(typeof(T), out var own) || !ReferenceEquals(own, typeInfo) ? typeInfo : (JsonTypeInfo<T>)options.GetTypeInfo(typeof(T));
    }
}
