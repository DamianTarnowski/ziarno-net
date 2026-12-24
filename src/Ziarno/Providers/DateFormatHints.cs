using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Nodes;

namespace Ziarno.Providers;

/// <summary>
/// Tells the model how to write dates and times in a structured answer. A schema produced from <c>DateOnly</c> or <c>TimeOnly</c> carries only
/// <c>"format": "date"</c>. The provider enforces that format while the model writes, but does not explain it, so a model that starts with
/// "3 November 2026" is forced to continue the digit 3 as a year and returns a valid but wrong date such as <c>3113-11-03</c>. Measured in
/// December 2026 with <c>gpt-6-luna</c> on invoices with a date written in words: 20 of 30 correct without the hint, 30 of 30 with it.
/// </summary>
[Experimental(ZiarnoDiagnostics.ProviderKit)]
public static class DateFormatHints
{
    /// <summary>Instruction for a provider that does not show the schema to the model.</summary>
    public static string Instruction => ZiarnoTexts.Polish
        ? "Daty zapisuj w formacie RRRR-MM-DD, a godziny w formacie gg:mm:ss (zegar 24-godzinny)."
        : "Write dates in the format YYYY-MM-DD and times in the format HH:mm:ss (24-hour clock).";

    /// <summary>
    /// Adds the format to the description of every date and time field that does not mention it yet. Returns whether the schema has such a field.
    /// </summary>
    public static bool Apply(JsonNode? node)
    {
        switch (node)
        {
            case JsonArray array:
                var any = false;
                foreach (var item in array)
                {
                    any |= Apply(item);
                }

                return any;
            case JsonObject schema:
                var found = Describe(schema);
                foreach (var (key, value) in schema.ToList())
                {
                    if (key is "properties" or "$defs" or "definitions" or "patternProperties" && value is JsonObject named)
                    {
                        foreach (var (_, subschema) in named)
                        {
                            found |= Apply(subschema);
                        }
                    }
                    else if (key is not ("enum" or "const" or "default" or "examples" or "required"))
                    {
                        found |= Apply(value);
                    }
                }

                return found;
            default:
                return false;
        }
    }

    private static bool Describe(JsonObject schema)
    {
        if (schema["format"] is not JsonValue format || !format.TryGetValue<string>(out var name) || name is not ("date" or "time"))
        {
            return false;
        }

        var description = schema["description"] is JsonValue value && value.TryGetValue<string>(out var text) ? text.Trim() : "";
        var known = name == "date" ? (string[])["YYYY", "RRRR"] : ["hh:mm", "gg:mm"];
        if (!known.Any(k => description.Contains(k, StringComparison.OrdinalIgnoreCase)))
        {
            var hint = (name, ZiarnoTexts.Polish) switch
            {
                ("date", false) => "Date in the format YYYY-MM-DD.",
                ("date", true) => "Data w formacie RRRR-MM-DD.",
                (_, false) => "Time in the format HH:mm:ss (24-hour clock).",
                _ => "Godzina w formacie gg:mm:ss (zegar 24-godzinny).",
            };
            schema["description"] = description.Length == 0 ? hint
                : description + (description[^1] is '.' or '!' or '?' ? " " : ". ") + hint;
        }

        return true;
    }
}
