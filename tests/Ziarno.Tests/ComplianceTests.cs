using System.Collections.Concurrent;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Ziarno.OpenAI;
using Ziarno.Testing;

namespace Ziarno.Tests;

/// <summary>
/// Data residency and compliance mode: a task with <c>Residency: eu</c> accepts only models marked with the region or local ones
/// (primary and fallback models, voice tasks with transcription, embeddings under a global requirement); strict mode stops startup,
/// relaxed mode warns once and shows the violations in <c>CheckAsync</c> and the health check; <c>Auto</c> is resolved from a real host
/// (<see cref="Host.CreateApplicationBuilder(HostApplicationBuilderSettings)"/>) in different environments.
/// </summary>
public sealed class ComplianceTests : IDisposable
{
    // Models are not called anyway, except in CheckAsync, where a silent provider on a local socket ends the check with a timeout.
    private readonly FaultyProvider _silent = new(FaultyReply.Silent());

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _silent.Dispose();

    private void Configure(ZiarnoOptions o)
    {
        o.Providers["openai"] = new() { Type = "OpenAI", Endpoint = _silent.Url, ApiKey = "nieistotny", TimeoutSeconds = 1 };
        o.Providers["azure-eu"] = new() { Type = "OpenAI", Endpoint = _silent.Url, ApiKey = "nieistotny", TimeoutSeconds = 1 };
        o.Models["luna"] = new() { Provider = "openai", Model = "gpt-6-luna" };                                // OpenAI with a key: no residency
        o.Models["luna-eu"] = new() { Provider = "azure-eu", Model = "gpt-6-luna-eu", Residency = "eu" };       // Data Zone EU
        o.Models["sol-eu"] = new() { Provider = "azure-eu", Model = "gpt-6.1-sol-eu", Residency = "EU, pl" };   // several regions, letter case
        o.Models["gemma"] = new() { Provider = "openai", Model = "gemma4:26b", Local = true };                   // local = any region
        o.Tasks["default"] = new() { Model = "luna-eu", Fallback = ["sol-eu", "gemma"], Residency = "eu" };
    }

    private static ZiarnoOptions Make(Action<ZiarnoOptions> configure)
    {
        var options = new ZiarnoOptions();
        configure(options);
        return options;
    }

    private static readonly string[] Types = ["OpenAI"];

    [Fact]
    public void Residency_is_met_by_a_region_several_regions_and_a_local_model()
    {
        var options = Make(Configure);
        Assert.Empty(ZiarnoCatalog.Validate(options, Types));
        Assert.Empty(ZiarnoCompliance.Violations(options));
        Assert.Equal("eu", ZiarnoCatalog.Build(options, Types).GetTask("default").Residency);
    }

    [Fact]
    public void Fallback_model_outside_the_region_stops_startup_in_strict_mode()
    {
        var options = Make(o =>
        {
            Configure(o);
            o.Tasks["default"].Fallback.Add("luna");
        });

        var errors = ZiarnoCatalog.Validate(options, Types);
        var error = Assert.Single(errors);
        Assert.Contains("Tasks:default", error, StringComparison.Ordinal);
        Assert.Contains("'luna'", error, StringComparison.Ordinal);
        Assert.Contains("'eu'", error, StringComparison.Ordinal);
        Assert.Throws<InvalidOperationException>(() => ZiarnoCatalog.Build(options, Types));
    }

    [Fact]
    public void Unmarked_primary_model_and_a_global_requirement_with_the_any_exception()
    {
        var options = Make(o =>
        {
            Configure(o);
            o.Compliance.Residency = "eu";
            o.Tasks["default"] = new() { Model = "luna" };                       // requirement from Compliance:Residency
            o.Tasks["publiczne"] = new() { Model = "luna", Residency = "any" };  // explicit exception
            o.Tasks["wlasny"] = new() { Model = "luna-eu" };
        });

        var violations = ZiarnoCompliance.Violations(options);
        var violation = Assert.Single(violations);
        Assert.Equal(("Tasks:default", "luna", ComplianceViolationKind.Residency), (violation.Path, violation.Model, violation.Kind));
        var catalog = ZiarnoCatalog.Build(options, Types, new ZiarnoCompliance.Resolution(false, false, "test"));
        Assert.Null(catalog.GetTask("publiczne").Residency);
        Assert.Equal("eu", catalog.GetTask("wlasny").Residency);
    }

    [Fact]
    public void Embeddings_and_voice_tasks_with_transcription_are_subject_to_the_requirement()
    {
        var options = Make(o =>
        {
            Configure(o);
            o.Compliance.Residency = "eu";
            o.Embeddings["default"] = new() { Provider = "openai", Model = "text-embedding-3-small" };
            o.Embeddings["vertex-eu"] = new() { Provider = "openai", Model = "gemini-embedding-2", Residency = "eu" };
            o.Models["transkrypcja"] = new() { Provider = "openai", Model = "gpt-4o-transcribe" };
            o.Models["realtime-eu"] = new() { Provider = "azure-eu", Model = "gpt-realtime-2.1-eu", Residency = "eu" };
            o.Realtime.Tasks["lektor"] = new()
            {
                Model = "realtime-eu",
                Transcription = new() { Model = "transkrypcja" },
            };
            o.Realtime.Tasks["bez-wymogu"] = new() { Model = "realtime-eu", Residency = "any", Transcription = new() { Model = "transkrypcja" } };
        });

        var paths = ZiarnoCompliance.Violations(options).Select(v => $"{v.Path}|{v.Model}").Order(StringComparer.Ordinal).ToList();
        Assert.Equal(["Embeddings:default|default", "Realtime:Tasks:lektor|transkrypcja"], paths);
    }

    [Fact]
    public void Invalid_region_is_a_structural_error_also_in_relaxed_mode()
    {
        var options = Make(o =>
        {
            Configure(o);
            o.Models["luna"].Residency = "eu/west";
            o.Tasks["default"].Residency = "eu,us";
            o.Compliance.Residency = "any";
        });

        var errors = ZiarnoCatalog.Validate(options, Types, new ZiarnoCompliance.Resolution(false, true, "test"));
        Assert.Contains(errors, e => e.StartsWith("Models:luna:Residency", StringComparison.Ordinal));
        Assert.Contains(errors, e => e.StartsWith("Tasks:default:Residency", StringComparison.Ordinal));
        Assert.Equal(2, errors.Count);   // "any" set globally is a valid way to have no requirement
    }

    [Fact]
    public void Empty_region_in_an_environment_file_clears_the_mark_without_a_structural_error()
    {
        // appsettings.Development.json with "Residency": "" overrides the mark from the main file: it means no region, not a typo.
        var options = Make(o =>
        {
            Configure(o);
            o.Models["luna-eu"].Residency = "";
        });

        var errors = ZiarnoCatalog.Validate(options, Types, new ZiarnoCompliance.Resolution(false, false, "test"));
        Assert.Empty(errors);
        var violation = Assert.Single(ZiarnoCompliance.Violations(options));
        Assert.Equal("luna-eu", violation.Model);
        Assert.Contains("none", violation.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Development", ComplianceMode.Relaxed)]
    [InlineData("development", ComplianceMode.Relaxed)]
    [InlineData("Test", ComplianceMode.Relaxed)]
    [InlineData("Testing", ComplianceMode.Relaxed)]
    [InlineData("Local", ComplianceMode.Relaxed)]
    [InlineData("Staging", ComplianceMode.Strict)]
    [InlineData("Production", ComplianceMode.Strict)]
    [InlineData("Produkcja", ComplianceMode.Strict)]
    public async Task Auto_from_a_real_host_in_an_environment(string environment, ComplianceMode expected)
    {
        var logs = new ListLoggerProvider();
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { EnvironmentName = environment, DisableDefaults = true });
        builder.Logging.AddProvider(logs);
        builder.Services.AddZiarno(o =>
        {
            Configure(o);
            o.Tasks["default"].Fallback.Add("luna");   // residency violation
        }).AddOpenAI();
        using var host = builder.Build();
        Assert.Equal(environment, host.Services.GetRequiredService<IHostEnvironment>().EnvironmentName);

        if (expected == ComplianceMode.Strict)
        {
            var error = await Assert.ThrowsAsync<OptionsValidationException>(() => host.StartAsync(Ct));
            Assert.Contains("residency", error.Message, StringComparison.Ordinal);
            return;
        }

        await host.StartAsync(Ct);
        var report = host.Services.GetRequiredService<IZiarno>().Compliance;
        Assert.Equal(ComplianceMode.Relaxed, report.Mode);
        Assert.Contains(environment, report.Source, StringComparison.Ordinal);
        Assert.Single(report.Violations);
        Assert.Contains("1 residency violation", report.Summary, StringComparison.Ordinal);
        var warning = Assert.Single(logs.Messages, m => m.Contains("relaxed compliance mode", StringComparison.Ordinal));
        Assert.Contains("'luna'", warning, StringComparison.Ordinal);
        await host.StopAsync(Ct);
    }

    [Fact]
    public async Task Auto_without_an_environment_in_DI_is_strict()
    {
        var services = new ServiceCollection();
        services.AddZiarno(o =>
        {
            Configure(o);
            o.Tasks["default"].Fallback.Add("luna");
        }).AddOpenAI();
        await using var provider = services.BuildServiceProvider();
        Assert.Throws<OptionsValidationException>(() => provider.GetRequiredService<IZiarno>());
    }

    [Theory]
    [InlineData(ComplianceMode.Strict, "Development", true)]   // explicit Strict wins over the environment
    [InlineData(ComplianceMode.Relaxed, "Production", false)]  // so does explicit Relaxed (a deliberate decision in the configuration)
    public async Task Explicit_mode_wins_over_the_environment(ComplianceMode mode, string environment, bool fails)
    {
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { EnvironmentName = environment, DisableDefaults = true });
        builder.Services.AddZiarno(o =>
        {
            Configure(o);
            o.Compliance.Mode = mode;
            o.Tasks["default"].Fallback.Add("luna");
        }).AddOpenAI();
        using var host = builder.Build();
        if (fails)
        {
            await Assert.ThrowsAsync<OptionsValidationException>(() => host.StartAsync(Ct));
            return;
        }

        await host.StartAsync(Ct);
        Assert.Equal(ComplianceMode.Relaxed, host.Services.GetRequiredService<IZiarno>().Compliance.Mode);
        Assert.Equal("Relaxed", host.Services.GetRequiredService<IZiarno>().Compliance.Source);
        await host.StopAsync(Ct);
    }

    [Fact]
    public async Task Sensitive_still_blocks_in_relaxed_mode_unless_RelaxSensitive()
    {
        void Sensitive(ZiarnoOptions o)
        {
            Configure(o);
            o.Compliance.Mode = ComplianceMode.Relaxed;
            o.Tasks["prywatne"] = new() { Model = "gemma", Fallback = ["luna-eu"], Sensitive = true };
        }

        var services = new ServiceCollection();
        services.AddZiarno(Sensitive).AddOpenAI();
        await using (var provider = services.BuildServiceProvider())
        {
            var error = Assert.Throws<OptionsValidationException>(() => provider.GetRequiredService<IZiarno>());
            Assert.Contains("sensitive task (Sensitive)", error.Message, StringComparison.Ordinal);
        }

        var relaxed = new ServiceCollection();
        relaxed.AddZiarno(o =>
        {
            Sensitive(o);
            o.Compliance.RelaxSensitive = true;
        }).AddOpenAI();
        await using var host = relaxed.BuildServiceProvider();
        var report = host.GetRequiredService<IZiarno>().Compliance;
        var violation = Assert.Single(report.Violations);
        Assert.Equal((ComplianceViolationKind.Sensitive, "Tasks:prywatne", "luna-eu"), (violation.Kind, violation.Path, violation.Model));
        Assert.Contains("1 Sensitive violation", report.Summary, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RelaxSensitive_changes_nothing_in_strict_mode()
    {
        var services = new ServiceCollection();
        services.AddZiarno(o =>
        {
            Configure(o);
            o.Compliance.Mode = ComplianceMode.Strict;
            o.Compliance.RelaxSensitive = true;
            o.Tasks["prywatne"] = new() { Model = "luna-eu", Sensitive = true };
        }).AddOpenAI();
        await using var provider = services.BuildServiceProvider();
        Assert.Throws<OptionsValidationException>(() => provider.GetRequiredService<IZiarno>());
    }

    [Fact]
    public async Task Relaxed_mode_in_CheckAsync_and_the_health_check()
    {
        var services = new ServiceCollection();
        services.AddZiarno(o =>
        {
            Configure(o);
            o.Compliance.Mode = ComplianceMode.Relaxed;
            o.Compliance.Residency = "eu";
            o.Tasks["default"].Fallback.Add("luna");
            o.Tasks["czat"] = new() { Model = "luna" };
            o.Tasks["czat"].CheckTimeoutSeconds = 1;
            o.Tasks["default"].CheckTimeoutSeconds = 1;
        }).AddOpenAI();
        services.AddHealthChecks().AddZiarno();
        await using var provider = services.BuildServiceProvider();
        var ai = provider.GetRequiredService<IZiarno>();
        Assert.Equal(2, ai.Compliance.Violations.Count);

        var checks = await ai.CheckAsync(cancellationToken: Ct);
        var compliance = Assert.Single(checks, c => c.Kind == "compliance");
        Assert.False(compliance.Ok);
        Assert.Equal("relaxed", compliance.Name);
        Assert.Contains("2 residency violations", compliance.Error, StringComparison.Ordinal);
        Assert.Contains("Tasks:czat → luna", compliance.Error, StringComparison.Ordinal);

        // Checking selected tasks shows only their violations.
        var one = Assert.Single(await ai.CheckAsync(["czat"], cancellationToken: Ct), c => c.Kind == "compliance");
        Assert.Contains("1 residency violation", one.Error, StringComparison.Ordinal);
        Assert.DoesNotContain("Tasks:default", one.Error, StringComparison.Ordinal);

        var health = await provider.GetRequiredService<HealthCheckService>().CheckHealthAsync(Ct);
        var entry = health.Entries["ziarno"];
        Assert.Contains("compliance: relaxed", entry.Description, StringComparison.Ordinal);
        Assert.Contains("Tasks:czat → luna", (string)entry.Data["compliance"], StringComparison.Ordinal);
    }

    [Fact]
    public async Task Strict_mode_without_violations_has_no_compliance_entry()
    {
        var services = new ServiceCollection();
        services.AddZiarno(o =>
        {
            Configure(o);
            o.Tasks["default"].CheckTimeoutSeconds = 1;
        }).AddOpenAI();
        services.AddHealthChecks().AddZiarno();
        await using var provider = services.BuildServiceProvider();
        var ai = provider.GetRequiredService<IZiarno>();
        Assert.Equal(ComplianceMode.Strict, ai.Compliance.Mode);
        Assert.DoesNotContain(await ai.CheckAsync(cancellationToken: Ct), c => c.Kind == "compliance");
        var health = await provider.GetRequiredService<HealthCheckService>().CheckHealthAsync(Ct);
        Assert.False(health.Entries["ziarno"].Data.ContainsKey("compliance"));
    }

    [Fact]
    public async Task Direct_model_outside_the_region_is_rejected_in_strict_mode()
    {
        var services = new ServiceCollection();
        services.AddZiarno(o =>
        {
            Configure(o);
            o.Compliance.Residency = "eu";
        }).AddOpenAI();
        await using var provider = services.BuildServiceProvider();
        var ai = provider.GetRequiredService<IZiarno>();
        Assert.Throws<InvalidOperationException>(() => ai.ChatModel("luna"));
        Assert.NotNull(ai.ChatModel("luna-eu"));
        Assert.NotNull(ai.ChatModel("gemma"));

        var relaxed = new ServiceCollection();
        relaxed.AddZiarno(o =>
        {
            Configure(o);
            o.Compliance.Residency = "eu";
            o.Compliance.Mode = ComplianceMode.Relaxed;
        }).AddOpenAI();
        await using var relaxedProvider = relaxed.BuildServiceProvider();
        Assert.NotNull(relaxedProvider.GetRequiredService<IZiarno>().ChatModel("luna"));
    }

    [Fact]
    public void Configuration_from_appsettings_binds_residency_and_mode()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Ziarno:Compliance:Mode"] = "Relaxed",
            ["Ziarno:Compliance:Residency"] = "eu",
            ["Ziarno:Compliance:RelaxSensitive"] = "true",
            ["Ziarno:Models:luna-eu:Residency"] = "eu",
            ["Ziarno:Tasks:default:Residency"] = "any",
            ["Ziarno:Tasks:default:CheckTimeoutSeconds"] = "200",
            ["Ziarno:Embeddings:default:Residency"] = "eu",
            ["Ziarno:Realtime:Tasks:lektor:Residency"] = "eu",
        }).Build();
        var services = new ServiceCollection();
        services.AddOptions<ZiarnoOptions>().Bind(configuration.GetSection(ZiarnoOptions.SectionName));   // the same binding as AddZiarno, without catalog validation
        var options = services.BuildServiceProvider().GetRequiredService<IOptionsMonitor<ZiarnoOptions>>().Get(Options.DefaultName);
        Assert.Equal((ComplianceMode.Relaxed, "eu", true), (options.Compliance.Mode, options.Compliance.Residency, options.Compliance.RelaxSensitive));
        Assert.Equal("eu", options.Models["luna-eu"].Residency);
        Assert.Equal(("any", 200), (options.Tasks["default"].Residency, options.Tasks["default"].CheckTimeoutSeconds));
        Assert.Equal("eu", options.Embeddings["default"].Residency);
        Assert.Equal("eu", options.Realtime.Tasks["lektor"].Residency);
    }

    private sealed class ListLoggerProvider : ILoggerProvider
    {
        private readonly ConcurrentQueue<string> _messages = new();

        public IReadOnlyList<string> Messages => [.. _messages];

        public ILogger CreateLogger(string categoryName) => new Logger(_messages);

        public void Dispose()
        {
        }

        private sealed class Logger(ConcurrentQueue<string> messages) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state)
                where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                if (IsEnabled(logLevel))
                {
                    messages.Enqueue(formatter(state, exception));
                }
            }
        }
    }

    [Fact]
    public void Global_requirement_covers_speech_synthesis_and_transcription()
    {
        var options = Make(o =>
        {
            Configure(o);
            o.Compliance.Residency = "eu";
            o.Speech.SpeechToText["notatki"] = new() { Model = "luna" };                                    // a recording to a model without residency
            o.Speech.TextToSpeech["dialogi"] = new() { Model = "luna-eu", Fallback = ["luna", "gemma"] };   // a fallback outside the region; the local one meets the requirement
        });

        Assert.Equal(
            ["Speech:SpeechToText:notatki|luna", "Speech:TextToSpeech:dialogi|luna"],
            ZiarnoCompliance.Violations(options).Select(v => $"{v.Path}|{v.Model}").Order(StringComparer.Ordinal));
        Assert.Throws<InvalidOperationException>(() => ZiarnoCatalog.Build(options, Types));

        // Without the global requirement speech has no restriction.
        options.Compliance.Residency = null;
        Assert.Empty(ZiarnoCompliance.Violations(options));
    }

    [Fact]
    public async Task CheckAsync_of_a_selected_task_does_not_report_violations_of_an_image_task()
    {
        var services = new ServiceCollection();
        services.AddZiarno(o =>
        {
            Configure(o);
            o.Compliance.Mode = ComplianceMode.Relaxed;
            o.Compliance.Residency = "eu";
            o.Tasks["default"].CheckTimeoutSeconds = 1;
            o.Models["obraz"] = new() { Provider = "openai", Model = "gpt-image-2" };   // without Residency
            o.Images.Tasks["ikony"] = new() { Model = "obraz", CheckTimeoutSeconds = 1 };
        }).AddOpenAI();
        await using var provider = services.BuildServiceProvider();
        var ai = provider.GetRequiredService<IZiarno>();
        Assert.Equal("Images:Tasks:ikony", Assert.Single(ai.Compliance.Violations).Path);

        // "default" has no violations, so there is no "compliance" entry.
        Assert.DoesNotContain(await ai.CheckAsync(["default"], cancellationToken: Ct), c => c.Kind == "compliance");

        // The selected image task still shows its own violation.
        var own = Assert.Single(await ai.CheckAsync(["ikony"], cancellationToken: Ct), c => c.Kind == "compliance");
        Assert.False(own.Ok);
        Assert.Contains("Images:Tasks:ikony → obraz", own.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Relaxed_mode_reports_speech_violations_and_strict_mode_stops_the_startup()
    {
        void Speech(ZiarnoOptions o)
        {
            Configure(o);
            o.Compliance.Residency = "eu";
            o.Speech.SpeechToText["notes"] = new() { Model = "luna-eu", Fallback = ["luna"] };
            o.Speech.TextToSpeech["reader"] = new() { Model = "luna" };
        }

        var strict = new ServiceCollection();
        strict.AddZiarno(Speech).AddOpenAI();
        await using var strictProvider = strict.BuildServiceProvider();
        var error = Assert.ThrowsAny<Exception>(() => strictProvider.GetRequiredService<IZiarno>());
        Assert.Contains("Speech:SpeechToText:notes", error.Message, StringComparison.Ordinal);
        Assert.Contains("Speech:TextToSpeech:reader", error.Message, StringComparison.Ordinal);

        var relaxed = new ServiceCollection();
        relaxed.AddZiarno(o =>
        {
            Speech(o);
            o.Compliance.Mode = ComplianceMode.Relaxed;
        }).AddOpenAI();
        await using var provider = relaxed.BuildServiceProvider();
        Assert.Equal(
            ["Speech:SpeechToText:notes|luna", "Speech:TextToSpeech:reader|luna"],
            provider.GetRequiredService<IZiarno>().Compliance.Violations.Select(v => $"{v.Path}|{v.Model}").Order(StringComparer.Ordinal));
    }

    [Theory]
    [InlineData(false, "EU", "EU", true)]
    [InlineData(false, "eu", " Eu ", true)]
    [InlineData(false, "us", "EU", false)]
    [InlineData(false, null, "EU", false)]
    [InlineData(true, null, "EU", true)]
    [InlineData(false, null, "ANY", true)]
    [InlineData(false, null, "", true)]
    public void Public_residency_rule_reads_the_requirement_like_the_configuration(bool local, string? residency, string required, bool satisfied) =>
        Assert.Equal(satisfied, ComplianceRules.Satisfies(local, residency, required));

    /// <summary>Recordings, photos and voice are as sensitive as text, so every kind of task can say it and can set its own region.</summary>
    [Fact]
    public void Every_kind_of_media_task_has_its_own_region_and_sensitive_data()
    {
        var options = Make(o =>
        {
            Configure(o);
            o.Compliance.Residency = "eu";
            o.Speech.SpeechToText["public"] = new() { Model = "luna", Residency = "any" };
            o.Speech.SpeechToText["patients"] = new() { Model = "gemma", Fallback = ["luna-eu"], Sensitive = true };
            o.Speech.TextToSpeech["reader"] = new() { Model = "luna-eu", Sensitive = true };
            o.Images.Tasks["scans"] = new() { Model = "luna-eu", Sensitive = true };
            o.Video.Tasks["clips"] = new() { Model = "luna-eu", Sensitive = true };
            o.Realtime.Tasks["calls"] = new() { Model = "gemma", Sensitive = true, Transcription = new() { Model = "luna-eu" } };
        });

        Assert.Equal(
            ["Images:Tasks:scans", "Realtime:Tasks:calls", "Speech:SpeechToText:patients", "Speech:TextToSpeech:reader", "Video:Tasks:clips"],
            ZiarnoCompliance.Violations(options).Select(v =>
            {
                Assert.Equal((ComplianceViolationKind.Sensitive, "luna-eu"), (v.Kind, v.Model));
                return v.Path;
            }).Order(StringComparer.Ordinal));
    }
}
