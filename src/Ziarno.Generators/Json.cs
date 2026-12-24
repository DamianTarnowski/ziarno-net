using System.Globalization;
using System.Text;

namespace Ziarno.Generators;

/// <summary>
/// Minimal JSON model for assembling schemas (a netstandard2.0 analyzer cannot depend on the application's System.Text.Json).
/// An object keeps its key order, the same order as in an <c>AIFunctionFactory</c> schema (description, type, the rest, default).
/// </summary>
internal abstract class JNode
{
    public abstract void Write(StringBuilder builder);

    public override string ToString()
    {
        var builder = new StringBuilder();
        Write(builder);
        return builder.ToString();
    }

    public static JNode Str(string value) => new JRaw(Quote(value));

    public static JNode Raw(string json) => new JRaw(json);

    public static readonly JNode Null = new JRaw("null");

    public static string Quote(string value)
    {
        var builder = new StringBuilder(value.Length + 2).Append('"');
        foreach (var c in value)
        {
            switch (c)
            {
                case '"': builder.Append("\\\""); break;
                case '\\': builder.Append("\\\\"); break;
                case '\n': builder.Append("\\n"); break;
                case '\r': builder.Append("\\r"); break;
                case '\t': builder.Append("\\t"); break;
                case '\b': builder.Append("\\b"); break;
                case '\f': builder.Append("\\f"); break;
                default:
                    if (c < 0x20)
                    {
                        builder.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                    }
                    else
                    {
                        builder.Append(c);
                    }

                    break;
            }
        }

        return builder.Append('"').ToString();
    }
}

internal sealed class JRaw(string json) : JNode
{
    public string Json { get; } = json;

    public override void Write(StringBuilder builder) => builder.Append(Json);
}

internal sealed class JArr : JNode
{
    public List<JNode> Items { get; } = [];

    public JArr Add(JNode item)
    {
        Items.Add(item);
        return this;
    }

    public override void Write(StringBuilder builder)
    {
        builder.Append('[');
        for (var i = 0; i < Items.Count; i++)
        {
            if (i > 0)
            {
                builder.Append(',');
            }

            Items[i].Write(builder);
        }

        builder.Append(']');
    }
}

internal sealed class JObj : JNode
{
    public List<KeyValuePair<string, JNode>> Entries { get; } = [];

    public JObj Set(string key, JNode value)
    {
        var index = Entries.FindIndex(e => e.Key == key);
        if (index >= 0)
        {
            Entries[index] = new(key, value);
        }
        else
        {
            Entries.Add(new(key, value));
        }

        return this;
    }

    public JNode? Get(string key) => Entries.FirstOrDefault(e => e.Key == key).Value;

    public override void Write(StringBuilder builder)
    {
        builder.Append('{');
        for (var i = 0; i < Entries.Count; i++)
        {
            if (i > 0)
            {
                builder.Append(',');
            }

            builder.Append(Quote(Entries[i].Key)).Append(':');
            Entries[i].Value.Write(builder);
        }

        builder.Append('}');
    }
}
