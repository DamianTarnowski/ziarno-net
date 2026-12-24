using System.Globalization;
using Microsoft.Extensions.Hosting;

namespace Ziarno;

/// <summary>How strictly the legal requirements of the configuration (data residency, sensitive data) are enforced.</summary>
public enum ComplianceMode
{
    /// <summary>
    /// Derived from the hosting environment (<c>IHostEnvironment</c>): <c>Development</c>, <c>Test</c>, <c>Testing</c> and <c>Local</c> are
    /// relaxed; any other environment (including <c>Staging</c> and <c>Production</c>), or no environment in DI, is strict. ASP.NET Core
    /// without a configured environment runs as <c>Production</c>, so a forgotten variable on a server results in strict mode.
    /// </summary>
    Auto,

    /// <summary>A violation stops application startup (fail-closed).</summary>
    Strict,

    /// <summary>
    /// A residency violation is a startup log warning and an entry in <c>CheckAsync</c> and the health check, so development work on
    /// models outside the required region (for example on free OpenAI credits) is not blocked. A violation of
    /// <see cref="TaskOptions.Sensitive"/> still stops startup unless <see cref="ComplianceOptions.RelaxSensitive"/> is set.
    /// </summary>
    Relaxed,
}

/// <summary>
/// Legal requirements of the configuration, section <c>Ziarno:Compliance</c>. Structural configuration errors (unknown model, invalid
/// region) always stop startup. The mode only affects requirement violations: a model outside the region in a task with a residency
/// requirement, or a cloud model in a sensitive task.
/// </summary>
public sealed class ComplianceOptions
{
    /// <summary>Enforcement mode (default <see cref="ComplianceMode.Auto"/>: strict everywhere except development and test environments).</summary>
    public ComplianceMode Mode { get; set; }

    /// <summary>
    /// Data residency required for the whole application (for example <c>eu</c>): the default for chat tasks (<see cref="TaskOptions.Residency"/>),
    /// voice tasks (<see cref="RealtimeTaskOptions.Residency"/>), image tasks (<see cref="ImageTaskOptions.Residency"/>) and video tasks
    /// (<see cref="VideoTaskOptions.Residency"/>), and the only requirement for embedding models and for speech synthesis and transcription
    /// tasks. Not set: no requirement.
    /// </summary>
    public string? Residency { get; set; }

    /// <summary>
    /// Whether relaxed mode also covers <see cref="TaskOptions.Sensitive"/> (default no: a sensitive task with a cloud model stops startup
    /// in every mode). When true in relaxed mode, <b>sensitive data can reach a cloud model</b> (a warning remains).
    /// Has no effect in strict mode.
    /// </summary>
    public bool RelaxSensitive { get; set; }
}

/// <summary>Kind of requirement violation.</summary>
public enum ComplianceViolationKind
{
    /// <summary>A model outside the required region in a task with a data residency requirement.</summary>
    Residency,

    /// <summary>A model that is not local in a <see cref="TaskOptions.Sensitive"/> task.</summary>
    Sensitive,
}

/// <summary>A single requirement violation: where (<c>Tasks:x</c>, <c>Realtime:Tasks:x</c>, <c>Embeddings:x</c>), which model, and a description.</summary>
public sealed record ComplianceViolation(ComplianceViolationKind Kind, string Path, string Model, string Message);

/// <summary>
/// Compliance state after startup: the mode, where it came from, and the violations tolerated in relaxed mode (in strict mode
/// violations stop startup, so the list is empty). Intended for dashboards, <c>CheckAsync</c> and the health check.
/// </summary>
public sealed record ComplianceReport(ComplianceMode Mode, string Source, IReadOnlyList<ComplianceViolation> Violations)
{
    /// <summary>Strict mode without violations: the state of an application without <c>IHostEnvironment</c> and without settings.</summary>
    public static ComplianceReport StrictDefault { get; } = new(ComplianceMode.Strict, "no environment, strict", []);

    /// <summary>Short description for logs and dashboards: the mode, its source and the number of violations of each kind.</summary>
    public string Summary
    {
        get
        {
            var mode = Mode == ComplianceMode.Relaxed ? "relaxed" : "strict";
            if (Violations.Count == 0)
            {
                return $"compliance: {mode} ({Source}), no violations";
            }

            var parts = new List<string>();
            var residency = Violations.Count(v => v.Kind == ComplianceViolationKind.Residency);
            var sensitive = Violations.Count(v => v.Kind == ComplianceViolationKind.Sensitive);
            if (residency > 0)
            {
                parts.Add(string.Create(CultureInfo.InvariantCulture, $"{residency} residency {(residency == 1 ? "violation" : "violations")}"));
            }

            if (sensitive > 0)
            {
                parts.Add(string.Create(CultureInfo.InvariantCulture, $"{sensitive} Sensitive {(sensitive == 1 ? "violation" : "violations")}"));
            }

            return $"compliance: {mode} ({Source}), {string.Join(", ", parts)}";
        }
    }
}

/// <summary>
/// Data residency and compliance mode rules for packages outside the core that have their own models. For example, a moderation
/// component can check its stages (decision model, classifier, LLM) with the same rules as chat tasks.
/// </summary>
public static class ComplianceRules
{
    /// <summary>Requirement value meaning "no residency" in a task: an exception from <see cref="ComplianceOptions.Residency"/>.</summary>
    public const string Any = ZiarnoCompliance.Any;

    /// <summary>The task's requirement: its own (<c>any</c> means none), or the global one when it has none; null means no requirement.</summary>
    public static string? RequiredResidency(string? own, string? global) => ZiarnoCompliance.Required(own, global);

    /// <summary>
    /// Whether the model meets the requirement: it is local or lists this region in its label (several regions are comma-separated). Letter
    /// case does not matter, and <c>any</c> or an empty requirement is met by every model, as in <see cref="RequiredResidency"/>.
    /// </summary>
    public static bool Satisfies(bool local, string? residency, string required)
    {
        ArgumentNullException.ThrowIfNull(required);
        return ZiarnoCompliance.Required(required, null) is not { } region || ZiarnoCompliance.Satisfies(local, residency, region);
    }

    /// <summary>Whether the region label is valid (empty means no label, which is valid).</summary>
    public static bool IsValidResidency(string? residency)
    {
        var errors = new List<string>();
        ZiarnoCompliance.CheckRegionsPublic(errors, residency);
        return errors.Count == 0;
    }

    /// <summary>Whether the requirement (<c>eu</c>, <c>any</c>, empty) is valid.</summary>
    public static bool IsValidRequirement(string? required)
    {
        var errors = new List<string>();
        ZiarnoCompliance.CheckRequiredPublic(errors, required);
        return errors.Count == 0;
    }

    /// <summary>
    /// Whether the Ollama model identifier routes requests to the remote Ollama Cloud (tag <c>:cloud</c> or <c>-cloud</c>, also before a
    /// <c>@sha256:…</c> digest). Such a model must not be marked <c>Local: true</c>.
    /// </summary>
    public static bool IsOllamaCloudModel(string? modelId) => ZiarnoCompliance.IsOllamaCloudModel(modelId);

    /// <summary>
    /// The mode resolved from configuration and the hosting environment, the same one the core computes (<c>Auto</c>: relaxed only in
    /// development and test environments). <paramref name="source"/> is a description for the log.
    /// </summary>
    public static ComplianceMode ResolveMode(ComplianceOptions options, Microsoft.Extensions.Hosting.IHostEnvironment? environment, out string source)
    {
        ArgumentNullException.ThrowIfNull(options);
        var resolution = ZiarnoCompliance.Resolve(options, environment);
        source = resolution.Source;
        return resolution.Mode;
    }
}

/// <summary>Data residency and compliance mode: violations found in configuration, mode resolution, model checks.</summary>
internal static class ZiarnoCompliance
{
    /// <summary>Requirement value meaning "no residency" in a task: an exception from <see cref="ComplianceOptions.Residency"/>.</summary>
    public const string Any = "any";

    private static readonly string[] RelaxedEnvironments = ["Development", "Test", "Testing", "Local"];

    /// <summary>The resolved mode: strict or relaxed, its source, and whether relaxed mode covers <c>Sensitive</c>.</summary>
    public sealed record Resolution(bool Strict, bool RelaxSensitive, string Source)
    {
        public static Resolution StrictDefault { get; } = new(true, false, "default, strict");

        public ComplianceMode Mode => Strict ? ComplianceMode.Strict : ComplianceMode.Relaxed;

        /// <summary>Whether this violation stops startup in this mode.</summary>
        public bool Blocks(ComplianceViolation violation) =>
            Strict || (violation.Kind == ComplianceViolationKind.Sensitive && !RelaxSensitive);
    }

    /// <summary>The mode from configuration and the hosting environment (<c>Auto</c>: relaxed only in development and test environments).</summary>
    public static Resolution Resolve(ComplianceOptions options, IHostEnvironment? environment)
    {
        switch (options.Mode)
        {
            case ComplianceMode.Strict:
                return new Resolution(true, options.RelaxSensitive, "Strict");
            case ComplianceMode.Relaxed:
                return new Resolution(false, options.RelaxSensitive, "Relaxed");
            default:
                var name = environment?.EnvironmentName;
                if (string.IsNullOrWhiteSpace(name))
                {
                    return new Resolution(true, options.RelaxSensitive, "Auto: no environment, strict");
                }

                var relaxed = RelaxedEnvironments.Contains(name.Trim(), StringComparer.OrdinalIgnoreCase);
                return new Resolution(!relaxed, options.RelaxSensitive, $"Auto: environment {name.Trim()}");
        }
    }

    /// <summary>Regions from the model label (separated by comma, semicolon or space; case-insensitive).</summary>
    public static HashSet<string> Regions(string? residency) =>
        new((residency ?? "").Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(r => r.ToLowerInvariant()), StringComparer.Ordinal);

    /// <summary>The task's requirement: its own (<c>any</c> means none), or the global one when it has none.</summary>
    public static string? Required(string? task, string? global)
    {
        var value = string.IsNullOrWhiteSpace(task) ? global : task;
        return string.IsNullOrWhiteSpace(value) || value.Trim().Equals(Any, StringComparison.OrdinalIgnoreCase)
            ? null
            : value.Trim().ToLowerInvariant();
    }

    /// <summary>Whether the model meets the requirement: it is local or lists this region in its label.</summary>
    public static bool Satisfies(bool local, string? residency, string required) => local || Regions(residency).Contains(required);

    /// <summary>
    /// Whether the Ollama model identifier points to the remote Ollama Cloud (tag <c>:cloud</c>, <c>-cloud</c> or <c>cloud-</c>,
    /// or the name suffix <c>-cloud</c>, also with <c>:latest</c> or a <c>@sha256:…</c> digest).
    /// </summary>
    public static bool IsOllamaCloudModel(string? modelId)
    {
        if (string.IsNullOrWhiteSpace(modelId))
        {
            return false;
        }

        var span = modelId.AsSpan().Trim();
        var at = span.IndexOf('@');
        if (at >= 0)
        {
            span = span[..at].TrimEnd();
        }

        var slash = span.LastIndexOf('/');
        if (slash >= 0)
        {
            span = span[(slash + 1)..];
        }

        if (span.Length == 0)
        {
            return false;
        }

        var colon = span.IndexOf(':');
        if (colon >= 0)
        {
            var name = span[..colon].TrimEnd();
            var tag = span[(colon + 1)..].Trim();
            if (tag.Equals("cloud", StringComparison.OrdinalIgnoreCase)
                || tag.EndsWith("-cloud", StringComparison.OrdinalIgnoreCase)
                || tag.StartsWith("cloud-", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            return name.EndsWith("-cloud", StringComparison.OrdinalIgnoreCase);
        }

        return span.EndsWith("-cloud", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Whether the endpoint points directly to a remote Ollama Cloud host (<c>ollama.com</c>/<c>ollama.ai</c>).</summary>
    internal static bool IsOllamaCloudEndpoint(string? endpoint)
    {
        if (string.IsNullOrWhiteSpace(endpoint) || !Uri.TryCreate(endpoint.Trim(), UriKind.Absolute, out var uri))
        {
            return false;
        }

        var host = uri.Host;
        return host.Equals("ollama.com", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".ollama.com", StringComparison.OrdinalIgnoreCase)
            || host.Equals("ollama.ai", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".ollama.ai", StringComparison.OrdinalIgnoreCase);
    }

    private static bool SupportsOllamaCloudTag(ProviderOptions provider) =>
        string.Equals(provider.Type, "Ollama", StringComparison.OrdinalIgnoreCase)
        || string.Equals(provider.Type, "OpenAICompatible", StringComparison.OrdinalIgnoreCase);

    /// <summary>Structural errors (always stop startup): an invalid region in a label or requirement, or an Ollama Cloud model marked as local.</summary>
    public static void StructureErrors(ZiarnoOptions options, List<string> errors)
    {
        CheckRequired(errors, "Compliance:Residency", options.Compliance.Residency);
        if (!Enum.IsDefined(options.Compliance.Mode))
        {
            errors.Add("Compliance:Mode: allowed values are Auto, Strict or Relaxed.");
        }

        foreach (var (name, model) in options.Models)
        {
            CheckRegions(errors, $"Models:{name}:Residency", model.Residency);
            CheckLocalCloudTarget(options, $"Models:{name}", model.Local, model.Provider, model.Model, errors);
        }

        foreach (var (name, embedding) in options.Embeddings)
        {
            CheckRegions(errors, $"Embeddings:{name}:Residency", embedding.Residency);
            CheckLocalCloudTarget(options, $"Embeddings:{name}", embedding.Local, embedding.Provider, embedding.Model, errors);
        }

        static void CheckLocalCloudTarget(
            ZiarnoOptions options, string path, bool local, string providerName, string? modelId, List<string> errors)
        {
            if (!local || string.IsNullOrWhiteSpace(providerName) || !options.Providers.TryGetValue(providerName, out var provider))
            {
                return;
            }

            if (IsOllamaCloudEndpoint(provider.Endpoint))
            {
                errors.Add(
                    $"{path}: provider '{providerName}' routes requests to the remote Ollama Cloud ({provider.Endpoint}) " +
                    "and cannot serve a model marked Local: true.");
                return;
            }

            if (SupportsOllamaCloudTag(provider))
            {
                var effective = ZiarnoCatalog.MapRetired(options, modelId ?? "", []);
                if (IsOllamaCloudModel(effective))
                {
                    errors.Add(
                        $"{path}: model '{effective}' routes requests to the remote Ollama Cloud (tag :cloud/-cloud) " +
                        "and cannot be marked Local: true.");
                }
            }
        }

        foreach (var (name, task) in options.Tasks)
        {
            CheckRequired(errors, $"Tasks:{name}:Residency", task.Residency);
        }

        foreach (var (name, task) in options.Realtime.Tasks)
        {
            CheckRequired(errors, $"Realtime:Tasks:{name}:Residency", task.Residency);
        }

        foreach (var (name, task) in options.Images.Tasks)
        {
            CheckRequired(errors, $"Images:Tasks:{name}:Residency", task.Residency);
        }

        foreach (var (name, task) in options.Video.Tasks)
        {
            CheckRequired(errors, $"Video:Tasks:{name}:Residency", task.Residency);
        }
    }

    /// <summary>All requirement violations in the configuration, regardless of mode.</summary>
    public static List<ComplianceViolation> Violations(ZiarnoOptions options)
    {
        var violations = new List<ComplianceViolation>();
        var global = options.Compliance.Residency;
        foreach (var (name, task) in options.Tasks)
        {
            var required = Required(task.Residency, global);
            foreach (var alias in new[] { task.Model }.Concat(task.Fallback).Where(a => !string.IsNullOrWhiteSpace(a)).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (!options.Models.TryGetValue(alias, out var model))
                {
                    continue;   // task validation reports the structural error
                }

                if (task.Sensitive && !model.Local)
                {
                    violations.Add(new ComplianceViolation(ComplianceViolationKind.Sensitive, $"Tasks:{name}", alias,
                        $"Tasks:{name}: the sensitive task (Sensitive) points to model '{alias}', which is not local (Local: false). " +
                        "Sensitive data may only go to models on your own hardware."));
                }

                if (required is not null && !Satisfies(model.Local, model.Residency, required))
                {
                    violations.Add(ResidencyViolation($"Tasks:{name}", alias, required, model.Residency, "Models"));
                }
            }

            // Conversation compaction: the summary task receives the content of this conversation, so this task's residency requirement also
            // applies to its models (task validation checks Sensitive: the summary task must be sensitive and its models local).
            if (required is not null && task.Compaction?.SummaryTask is { Length: > 0 } summaryName
                && options.Tasks.TryGetValue(summaryName, out var summaryTask))
            {
                foreach (var alias in new[] { summaryTask.Model }.Concat(summaryTask.Fallback).Where(a => !string.IsNullOrWhiteSpace(a)).Distinct(StringComparer.OrdinalIgnoreCase))
                {
                    if (options.Models.TryGetValue(alias, out var model) && !Satisfies(model.Local, model.Residency, required))
                    {
                        // The task path (not "…:Compaction"): the per-task violation filter in CheckAsync compares the task name.
                        var violation = ResidencyViolation($"Tasks:{name}", alias, required, model.Residency, "Models");
                        violations.Add(violation with
                        {
                            Message = $"Tasks:{name}:Compaction: the summary task '{summaryName}' receives the conversation content. " + violation.Message,
                        });
                    }
                }
            }
        }

        foreach (var (name, task) in options.Realtime.Tasks)
        {
            if (Required(task.Residency, global) is not { } required)
            {
                continue;
            }

            var aliases = new[] { task.Model }.Concat(task.Fallback);
            if (task.Transcription is { } transcription)
            {
                aliases = aliases.Concat([transcription.Model]).Concat(transcription.Fallback);
            }

            foreach (var alias in aliases.Where(a => !string.IsNullOrWhiteSpace(a)).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (options.Models.TryGetValue(alias, out var model) && !Satisfies(model.Local, model.Residency, required))
                {
                    violations.Add(ResidencyViolation($"Realtime:Tasks:{name}", alias, required, model.Residency, "Models"));
                }
            }
        }

        // Images: the prompt and source images (for example a user's photo to edit) reach the model just like chat content.
        foreach (var (name, task) in options.Images.Tasks)
        {
            if (Required(task.Residency, global) is not { } required)
            {
                continue;
            }

            foreach (var alias in new[] { task.Model }.Concat(task.Fallback).Where(a => !string.IsNullOrWhiteSpace(a)).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (options.Models.TryGetValue(alias, out var model) && !Satisfies(model.Local, model.Residency, required))
                {
                    violations.Add(ResidencyViolation($"Images:Tasks:{name}", alias, required, model.Residency, "Models"));
                }
            }
        }

        // Video: the prompt and the initial frame reach the provider as in image tasks.
        foreach (var (name, task) in options.Video.Tasks)
        {
            if (Required(task.Residency, global) is not { } required)
            {
                continue;
            }

            foreach (var alias in new[] { task.Model }.Concat(task.Fallback).Where(a => !string.IsNullOrWhiteSpace(a)).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (options.Models.TryGetValue(alias, out var model) && !Satisfies(model.Local, model.Residency, required))
                {
                    violations.Add(ResidencyViolation($"Video:Tasks:{name}", alias, required, model.Residency, "Models"));
                }
            }
        }

        if (Required(null, global) is { } embeddingsRequired)
        {
            foreach (var (name, embedding) in options.Embeddings)
            {
                if (!Satisfies(embedding.Local, embedding.Residency, embeddingsRequired))
                {
                    violations.Add(ResidencyViolation($"Embeddings:{name}", name, embeddingsRequired, embedding.Residency, "Embeddings"));
                }
            }

            // Speech: the recording and the text reach the model like chat content; speech tasks have no requirement of their own, so the global one applies.
            var speech = options.Speech.TextToSpeech.Select(t => (Path: $"Speech:TextToSpeech:{t.Key}", t.Value.Model, t.Value.Fallback))
                .Concat(options.Speech.SpeechToText.Select(t => (Path: $"Speech:SpeechToText:{t.Key}", t.Value.Model, t.Value.Fallback)));
            foreach (var (path, main, fallback) in speech)
            {
                foreach (var alias in new[] { main }.Concat(fallback).Where(a => !string.IsNullOrWhiteSpace(a)).Distinct(StringComparer.OrdinalIgnoreCase))
                {
                    if (options.Models.TryGetValue(alias, out var model) && !Satisfies(model.Local, model.Residency, embeddingsRequired))
                    {
                        violations.Add(ResidencyViolation(path, alias, embeddingsRequired, model.Residency, "Models"));
                    }
                }
            }
        }

        return violations;
    }

    private static ComplianceViolation ResidencyViolation(string path, string alias, string required, string? residency, string section) =>
        new(ComplianceViolationKind.Residency, path, alias,
            $"{path}: data residency '{required}' is required, but model '{alias}' does not have it " +
            $"({section}:{alias}:Residency: {(string.IsNullOrWhiteSpace(residency) ? "none" : $"'{residency}'")}, Local: false). " +
            $"Label the model with the region where the provider actually processes data (for example an Azure Data Zone EU deployment), or remove it from the route.");

    public static void CheckRegionsPublic(List<string> errors, string? residency) => CheckRegions(errors, "", residency);

    public static void CheckRequiredPublic(List<string> errors, string? required) => CheckRequired(errors, "", required);

    private static void CheckRegions(List<string> errors, string path, string? residency)
    {
        // Empty text means no label: an environment file (appsettings.Development.json) uses it to clear the label from the main file.
        if (string.IsNullOrWhiteSpace(residency))
        {
            return;
        }

        var regions = Regions(residency);
        foreach (var region in regions.Where(r => !IsRegion(r) || r == Any))
        {
            errors.Add($"{path}: invalid region '{region}' (letters, digits and hyphen, for example 'eu', 'europe-west4'; 'any' only in a task requirement).");
        }
    }

    private static void CheckRequired(List<string> errors, string path, string? required)
    {
        if (required is null)
        {
            return;
        }

        var value = required.Trim().ToLowerInvariant();
        if (value.Length > 0 && !IsRegion(value))
        {
            errors.Add($"{path}: invalid requirement '{required}': use one region (for example 'eu') or 'any' (no requirement).");
        }
    }

    private static bool IsRegion(string value) =>
        value.Length is > 0 and <= 64 && char.IsAsciiLetterOrDigit(value[0]) && value.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c == '-');
}
