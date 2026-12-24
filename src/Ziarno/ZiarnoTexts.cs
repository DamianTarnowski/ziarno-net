namespace Ziarno;

/// <summary>Language of the texts that Ziarno itself adds to requests, tool results and descriptions (<see cref="ZiarnoTexts"/>).</summary>
public enum ZiarnoLanguage
{
    /// <summary>English texts (default).</summary>
    English = 0,

    /// <summary>Polish texts, for applications whose prompts and users are Polish.</summary>
    Polish = 1,
}

/// <summary>
/// Selects the language of the texts that Ziarno writes for a language model or an end user: limit notices in the tool loop, the
/// untrusted data note, repair prompts, conversation summaries, assistant screen notes and similar. Exceptions, logs and validation
/// messages are always English.
/// <para>
/// The setting is process-wide, because many of these texts are produced by static helpers. Set it once at startup, either here or
/// through <see cref="ZiarnoOptions.Language"/> (<c>Ziarno:Language</c>). Changing it later changes prompt prefixes, which loses the
/// provider's prompt cache. Texts that Ziarno parses back (saved drafts, tool refusals) are recognized in both languages.
/// </para>
/// </summary>
public static class ZiarnoTexts
{
    private static readonly AsyncLocal<ZiarnoLanguage?> Scoped = new();
    private static volatile int _language;

    /// <summary>The language used by the whole process. Default: <see cref="ZiarnoLanguage.English"/>.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is not a defined language.</exception>
    public static ZiarnoLanguage Language
    {
        get => Scoped.Value ?? (ZiarnoLanguage)_language;
        set
        {
            if (value is not (ZiarnoLanguage.English or ZiarnoLanguage.Polish))
            {
                throw new ArgumentOutOfRangeException(nameof(value), value, "Unknown language.");
            }

            _language = (int)value;
        }
    }

    /// <summary>True when texts are written in Polish.</summary>
    internal static bool Polish => Language == ZiarnoLanguage.Polish;

    /// <summary>Overrides the language for the current asynchronous flow. For tests, which run in parallel in one process.</summary>
    internal static IDisposable Use(ZiarnoLanguage language)
    {
        var previous = Scoped.Value;
        Scoped.Value = language;
        return new Restore(previous);
    }

    private sealed class Restore(ZiarnoLanguage? previous) : IDisposable
    {
        public void Dispose() => Scoped.Value = previous;
    }
}
