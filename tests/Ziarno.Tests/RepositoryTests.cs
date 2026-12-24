using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Ziarno.Anthropic;
using Ziarno.Google;
using Ziarno.Ollama;
using Ziarno.OpenAI;

namespace Ziarno.Tests;

/// <summary>The files a visitor reads first: sample configurations start, documentation examples are valid, links work, nothing private leaks.</summary>
public sealed partial class RepositoryTests
{
    private static readonly string Root = FindRepoRoot();

    [Fact]
    public void Sample_configurations_start_and_every_paid_model_has_a_price()
    {
        var files = Directory.GetFiles(Path.Combine(Root, "samples"), "appsettings*.json", SearchOption.AllDirectories)
            .Where(f => !IsBuildOutput(f)).ToList();
        Assert.NotEmpty(files);
        foreach (var file in files)
        {
            AssertStarts(Relative(file), JsonNode.Parse(File.ReadAllText(file), documentOptions: new() { CommentHandling = System.Text.Json.JsonCommentHandling.Skip })!.AsObject());
        }
    }

    [Fact]
    public void Configuration_examples_in_the_documentation_start()
    {
        var started = 0;
        foreach (var file in MarkdownFiles())
        {
            foreach (Match block in JsonBlock().Matches(File.ReadAllText(file).ReplaceLineEndings("\n")))
            {
                // Every example has to be valid JSON; a complete one, with tasks, also has to pass the startup validation.
                var json = JsonNode.Parse(block.Groups["json"].Value)!.AsObject();
                if (json["Ziarno"]?["Tasks"] is not null)
                {
                    AssertStarts(Relative(file), json);
                    started++;
                }
            }
        }

        Assert.True(started >= 3, $"Only {started} complete configuration examples were found.");
    }

    [Fact]
    public void Links_in_the_documentation_work()
    {
        var headings = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in MarkdownFiles())
        {
            // The package README is shown on nuget.org, where relative links do not work.
            if (Relative(file) == "src/README.md")
            {
                Assert.DoesNotContain(MarkdownLink().Matches(File.ReadAllText(file)), m => !m.Groups["target"].Value.StartsWith("https://", StringComparison.Ordinal));
            }

            AssertMarkdownLinksAndAnchors(Relative(file), file, File.ReadAllText(file), headings);
        }
    }

    [Fact]
    public void Experimental_identifiers_are_documented()
    {
        var documented = Identifier().Matches(File.ReadAllText(Path.Combine(Root, "docs", "experimental-apis.md"))).Select(m => m.Value).ToHashSet();
        var used = Identifier().Matches(File.ReadAllText(Path.Combine(Root, "src", "Ziarno", "ZiarnoDiagnostics.cs"))).Select(m => m.Value).ToHashSet();
        Assert.Equal(used.Order(), documented.Order());
    }

    [Fact]
    public void Files_contain_no_keys_and_no_paths_of_a_private_machine()
    {
        string[] extensions = [".cs", ".md", ".json", ".jsonl", ".ndjson", ".sse", ".sdp", ".csproj", ".props", ".slnx", ".txt", ".xml"];
        var problems = new StringBuilder();
        foreach (var file in Directory.EnumerateFiles(Root, "*", SearchOption.AllDirectories))
        {
            var relative = Relative(file);
            if (IsBuildOutput(file) || relative.StartsWith(".git/", StringComparison.Ordinal) || !extensions.Contains(Path.GetExtension(file)))
            {
                continue;
            }

            foreach (Match match in Secret().Matches(File.ReadAllText(file)))
            {
                // The name of the rule is enough; the value itself must not reach a test log.
                problems.AppendLine($"{relative}: {match.Groups.Values.First(g => g is not Match && g.Success && g.Name != "0").Name} at {match.Index}");
            }
        }

        Assert.True(problems.Length == 0, problems.ToString());
    }

    private static void AssertStarts(string name, JsonObject settings)
    {
        var configuration = new ConfigurationBuilder().AddJsonStream(new MemoryStream(Encoding.UTF8.GetBytes(settings.ToJsonString())))
            .AddInMemoryCollection([new("Ziarno:FailOnMissingCredentials", "false")]).Build();
        var services = new ServiceCollection().AddLogging();
        services.AddZiarno(configuration).AddOpenAI().AddAnthropic().AddGoogle().AddOllama();
        using var provider = services.BuildServiceProvider();
        var ai = provider.GetRequiredService<IZiarno>();
        Assert.True(ai.Tasks.Count > 0, $"{name}: no tasks.");
        var routes = ai.Tasks.SelectMany(t => ai.Route(t).Candidates).DistinctBy(m => m.ModelAlias).ToList();
        if (configuration["Ziarno:UseKnownPricing"] is "True" or "true")
        {
            // Models with a data region are left out: the catalog has no regional prices on purpose (docs/budgets.md).
            Assert.All(routes.Where(m => !m.Local && configuration[$"Ziarno:Models:{m.ModelAlias}:Residency"] is null), m => Assert.True(m.Pricing is not null, $"{name}: '{m.ModelId}' has no known price."));
        }
    }

    private static IEnumerable<string> MarkdownFiles() => Directory.EnumerateFiles(Root, "*.md", SearchOption.AllDirectories)
        .Where(f => !IsBuildOutput(f) && !Relative(f).StartsWith(".git/", StringComparison.Ordinal));

    private static bool IsBuildOutput(string path) => Relative(path).Split('/') is var parts
        && parts.Any(p => p is "bin" or "obj" or "artifacts" or "out" or "node_modules" or ".vs" or "TestResults");

    private static string Relative(string path) => Path.GetRelativePath(Root, path).Replace('\\', '/');

    private static void AssertMarkdownLinksAndAnchors(
        string relative,
        string fullPath,
        string text,
        Dictionary<string, HashSet<string>> headingCache)
    {
        var directory = Path.GetDirectoryName(fullPath)!;
        var prose = StripFencedCodeBlocks(text);
        foreach (Match match in MarkdownLink().Matches(prose))
        {
            var target = match.Groups["target"].Value.Trim();
            if (string.IsNullOrEmpty(target)
                || target.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                || target.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
                || target.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            Assert.DoesNotContain('\\', target);

            var hashIndex = target.IndexOf('#');
            var pathPart = hashIndex >= 0 ? target[..hashIndex] : target;
            var anchorPart = hashIndex >= 0 ? Uri.UnescapeDataString(target[(hashIndex + 1)..]) : null;
            var resolved = string.IsNullOrEmpty(pathPart)
                ? fullPath
                : Path.GetFullPath(Path.Combine(directory, pathPart.Replace('/', Path.DirectorySeparatorChar)));

            Assert.True(
                File.Exists(resolved) || Directory.Exists(resolved),
                $"{relative}: broken local link '{target}' (looked for: {resolved}).");

            if (!string.IsNullOrEmpty(anchorPart) && File.Exists(resolved) && resolved.EndsWith(".md", StringComparison.OrdinalIgnoreCase))
            {
                if (!headingCache.TryGetValue(resolved, out var anchors))
                {
                    anchors = ExtractGithubAnchors(File.ReadAllText(resolved));
                    headingCache[resolved] = anchors;
                }

                Assert.True(
                    anchors.Contains(anchorPart),
                    $"{relative}: anchor '#{anchorPart}' does not exist in {(string.IsNullOrEmpty(pathPart) ? relative : pathPart)}.");
            }
        }
    }

    private static string StripFencedCodeBlocks(string markdown)
    {
        var lines = new List<string>();
        char fenceChar = '\0';
        var fenceLength = 0;
        foreach (var rawLine in markdown.Split('\n'))
        {
            var line = rawLine.TrimEnd('\r');
            if (TryToggleFence(line, ref fenceChar, ref fenceLength))
            {
                continue;
            }

            if (fenceLength == 0)
            {
                lines.Add(line);
            }
        }

        return string.Join('\n', lines);
    }

    private static HashSet<string> ExtractGithubAnchors(string markdown)
    {
        var anchors = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        char fenceChar = '\0';
        var fenceLength = 0;
        foreach (var rawLine in markdown.Split('\n'))
        {
            var line = rawLine.TrimEnd('\r');
            if (TryToggleFence(line, ref fenceChar, ref fenceLength) || fenceLength > 0)
            {
                continue;
            }

            var match = MarkdownHeading().Match(line);
            if (!match.Success)
            {
                continue;
            }

            var heading = MarkdownLink().Replace(match.Groups["text"].Value.Trim(), "$1").TrimEnd('#').Trim();
            var slug = ToGithubSlug(heading);
            if (string.IsNullOrEmpty(slug))
            {
                continue;
            }

            if (counts.TryGetValue(slug, out var seen))
            {
                counts[slug] = seen + 1;
                anchors.Add($"{slug}-{seen}");
            }
            else
            {
                counts[slug] = 1;
                anchors.Add(slug);
            }
        }

        return anchors;
    }

    private static bool TryToggleFence(string line, ref char fenceChar, ref int fenceLength)
    {
        var trimmed = line.TrimStart();
        if (trimmed.Length < 3 || (trimmed[0] != '`' && trimmed[0] != '~'))
        {
            return false;
        }

        var ch = trimmed[0];
        var len = 0;
        while (len < trimmed.Length && trimmed[len] == ch)
        {
            len++;
        }

        if (len < 3)
        {
            return false;
        }

        if (fenceLength == 0)
        {
            fenceChar = ch;
            fenceLength = len;
            return true;
        }

        if (ch == fenceChar && len >= fenceLength && string.IsNullOrWhiteSpace(trimmed[len..]))
        {
            fenceChar = '\0';
            fenceLength = 0;
            return true;
        }

        return false;
    }

    private static string ToGithubSlug(string heading)
    {
        var chars = new List<char>(heading.Length);
        foreach (var c in heading.ToLowerInvariant())
        {
            if (char.IsLetterOrDigit(c) || c is ' ' or '-' or '_')
            {
                chars.Add(c == ' ' ? '-' : c);
            }
        }

        return new string([.. chars]);
    }

    private static string FindRepoRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "Ziarno.slnx")))
            {
                return directory.FullName;
            }

            directory = directory.Parent;
        }

        throw new InvalidOperationException($"Ziarno.slnx was not found above {AppContext.BaseDirectory}.");
    }

    [GeneratedRegex(@"```json\n(?<json>.*?)\n```", RegexOptions.CultureInvariant | RegexOptions.Singleline)]
    private static partial Regex JsonBlock();

    [GeneratedRegex(@"ZIARNO0\d\d", RegexOptions.CultureInvariant)]
    private static partial Regex Identifier();

    [GeneratedRegex(
        @"(?<openai_key>\bsk-(proj|svcacct|ant)-[A-Za-z0-9_\-]{30,})|(?<google_key>\bAIza[A-Za-z0-9_\-]{35}\b)"
        + @"|(?<sdp_password>a=ice-pwd[:](?!synthetic)\S+)"
        + @"|(?<google_token>\bya29\.[A-Za-z0-9_\-]{30,})|(?<windows_home>[A-Za-z]:\\{1,2}Users\\{1,2}(?!me\b|user\b|name\b|[<%{])\w+)"
        + @"|(?<unix_home>/(home|Users)/(?!me\b|user\b|app\b|name\b|[<{])\w+/)",
        RegexOptions.CultureInvariant)]
    private static partial Regex Secret();

    [GeneratedRegex(@"\[(?<label>[^\]]+)\]\((?<target>[^)\s]+)\)", RegexOptions.CultureInvariant)]
    private static partial Regex MarkdownLink();

    [GeneratedRegex(@"^#{1,6}\s+(?<text>.+?)\s*$", RegexOptions.CultureInvariant)]
    private static partial Regex MarkdownHeading();
}
