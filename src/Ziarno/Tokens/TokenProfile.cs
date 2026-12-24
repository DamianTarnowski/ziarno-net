using System.Diagnostics.CodeAnalysis;

namespace Ziarno.Tokens;

/// <summary>
/// Measured token estimation parameters of a model family: tokens per character by character kind and language, and the overhead of
/// the request, messages and tools. Fitted by least squares (relative error) to the numbers from the free counting endpoints of
/// providers on a Polish and English corpus (741 requests per model); message overhead comes from probes.
/// </summary>
/// <param name="Family">Family name (in the method description and in logs).</param>
/// <param name="EnglishLetter">Tokens per ASCII letter in English text.</param>
/// <param name="PolishLetter">Tokens per ASCII letter in Polish text.</param>
/// <param name="PolishDiacritic">Tokens per Polish letter with a diacritic (ą, ć, ę, ł, ń, ó, ś, ź, ż).</param>
/// <param name="OtherLetter">Tokens per other non-ASCII letter (only 40 such characters in the corpus, so treated like a Polish letter).</param>
/// <param name="Digit">Tokens per digit.</param>
/// <param name="Punctuation">Tokens per ASCII punctuation mark or symbol.</param>
/// <param name="OtherSymbol">Tokens per other non-ASCII character (emoji, dashes, typographic quotes, math symbols).</param>
/// <param name="Space">Tokens per whitespace character (in practice per word, because tokenizers attach the space to the word).</param>
/// <param name="RequestOverhead">Overhead of the whole request (e.g. the start of the assistant response in the template).</param>
/// <param name="MessageOverhead">Overhead of a user message, a tool message and a tool call (role, separators).</param>
/// <param name="AssistantOverhead">Overhead of an assistant message.</param>
/// <param name="InstructionsOverhead">Overhead of instructions (system prompt, <c>ChatOptions.Instructions</c>).</param>
/// <param name="ToolTextScale">Multiplier for the tokens of a tool's name, description and JSON schema (providers write the schema more concisely than JSON).</param>
/// <param name="ToolOverhead">Overhead of one tool.</param>
/// <param name="ToolsOverhead">Overhead of the tool list (description of the call format in the provider template) when there is at least one tool.</param>
[Experimental(ZiarnoDiagnostics.ProviderKit)]
public sealed record TokenProfile(
    string Family,
    double EnglishLetter,
    double PolishLetter,
    double PolishDiacritic,
    double OtherLetter,
    double Digit,
    double Punctuation,
    double OtherSymbol,
    double Space,
    int RequestOverhead,
    int MessageOverhead,
    int AssistantOverhead,
    int InstructionsOverhead,
    double ToolTextScale,
    int ToolOverhead,
    int ToolsOverhead)
{
    /// <summary>An image: a constant cost at providers regardless of bytes (the budget uses the same estimate).</summary>
    public const int ImageTokens = 1600;

    /// <summary>
    /// GPT (gpt-6-luna, gpt-6.1-sol; the numbers of both models are identical) without a tokenizer. Overhead from probes and a conversation:
    /// request 2, user message and instructions 4, assistant 6 (with the o200k_base tokenizer the count equals usage to the token in 741 requests).
    /// </summary>
    public static readonly TokenProfile OpenAI = new(
        "openai", 0.1251, 0.2645, 0.6618, 0.6618, 0.9820, 0.5953, 1.1485, 0.4896, 2, 4, 6, 4, 0.598, 65, 27);

    /// <summary>GPT with the o200k_base tokenizer: the same overheads, tools fitted to o200k tokens (the schema in the provider's notation is about 70%).</summary>
    public static readonly TokenProfile OpenAITokenizer = OpenAI with { Family = "openai", ToolTextScale = 0.701, ToolOverhead = 48, ToolsOverhead = 30 };

    /// <summary>Gemini (3.8 and 3.6 Flash and 4 Carbon; identical numbers in <c>countTokens</c>): no message overhead (Vertex counts only the content).</summary>
    public static readonly TokenProfile Gemini = new(
        "gemini", 0.1325, 0.2649, 0.5089, 0.5089, 1.3808, 0.5123, 0.8297, 0.4619, 0, 0, 0, 0, 0.542, 89, 13);

    /// <summary>
    /// Claude (Haiku 5.5 and Sonnet 5.5; identical numbers): the tokenizer is about 1.5 times less economical for Polish than o200k;
    /// request 6, message 3, instructions 2; the tool list about 336 tokens (description of tools in the template).
    /// </summary>
    public static readonly TokenProfile Claude = new(
        "claude", 0.2001, 0.4419, 0.6924, 1.1203, 1.0495, 0.9481, 2.1631, 0.6294, 6, 3, 3, 2, 0.899, 6, 336);

    /// <summary>
    /// Other models (Ollama, decision models and unknown providers): the highest value measured across the three families for
    /// each character kind, with the Claude overheads. The estimate tends to be too high, so the budget does not let oversized calls through.
    /// </summary>
    public static readonly TokenProfile Other = new(
        "other", 0.2001, 0.4419, 0.6924, 1.1203, 1.3808, 0.9481, 2.1631, 0.6294, 6, 3, 3, 2, 0.899, 6, 336);

    /// <summary>Family by provider type: OpenAI and Azure OpenAI, Vertex and Gemini API, Anthropic; anything else is <see cref="Other"/>.</summary>
    public static TokenProfile ForProviderType(string? providerType) => providerType?.ToLowerInvariant() switch
    {
        "openai" or "azureopenai" => OpenAI,
        "vertex" or "geminiapi" => Gemini,
        "anthropic" => Claude,
        _ => Other,
    };

    /// <summary>Profile with a single characters-per-token ratio for all characters (<c>Models:{m}:CharsPerToken</c>); overheads unchanged.</summary>
    public TokenProfile WithCharsPerToken(double charsPerToken)
    {
        var perChar = 1 / charsPerToken;
        return this with
        {
            Family = $"{Family}, {charsPerToken.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture)} znaku/token",
            EnglishLetter = perChar, PolishLetter = perChar, PolishDiacritic = perChar, OtherLetter = perChar, Digit = perChar,
            Punctuation = perChar, OtherSymbol = perChar, Space = perChar, ToolTextScale = 1,
        };
    }
}
