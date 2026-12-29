using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using Ziarno.Budgets;
using Ziarno.Usage.PostgreSql;

namespace Ziarno.Tests;

/// <summary>
/// The PostgreSQL package with no server at all: options, currencies and settlements that cannot be written. Port 1 on this computer refuses at once.
/// Everything that needs a database is in Ziarno.DatabaseTests.
/// </summary>
public sealed class PostgresWithoutDatabaseTests
{
    private const string Nowhere = "Host=127.0.0.1;Port=1;Database=none;Username=none;Timeout=2";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static PostgresLlmBudget Budget(Lines? log = null, bool failOpen = false, string currency = "USD") =>
        new(new() { ConnectionString = Nowhere, FailOpen = failOpen, Currency = currency }, logger: log) { CloseWindow = TimeSpan.FromMilliseconds(300) };

    // A handle gives a reservation without a database.
    private static BudgetReservation Reservation(ILlmBudget budget, string tenant)
    {
        var subject = new BudgetSubject(tenant, "private-user");
        var id = Guid.NewGuid();
        return budget.RestoreDurableReservation(new BudgetRequest(subject, "chat", "model", 0.05m, "USD"),
            $"{id:N}|2026-12-23|2026-12|{PostgresLlmBudget.HandleFingerprint(id, "2026-12-23", "2026-12", subject)}")!;
    }

    /// <summary>The tables have no currency column, so another currency has to be refused before the database is asked, also with FailOpen.</summary>
    [Fact]
    public async Task Another_currency_is_refused_before_the_database()
    {
        await using var budget = Budget(failOpen: true);
        ILlmBudget api = budget;
        var request = new BudgetRequest(new BudgetSubject("tenant-a"), "chat", "model", 0.05m, "EUR");
        foreach (var refused in new[] { request, request with { EstimatedCost = 0m, CostUnknown = true } })
        {
            var reserved = await Assert.ThrowsAsync<LlmException>(() => budget.ReserveAsync(refused, Ct).AsTask());
            var restored = Assert.Throws<LlmException>(() => api.RestoreDurableReservation(refused, "handle"));
            Assert.All([reserved, restored], static error => Assert.Equal(
                (LlmErrorKind.InvalidRequest, LlmException.BudgetCurrencyMismatchCode, ChatRecoveryMode.Stop), (error.Kind, error.ProviderCode, error.ChatRecovery)));
        }

        Assert.Null(api.RestoreDurableReservation(request with { Currency = "usd" }, "handle"));
        Assert.Null(api.RestoreDurableReservation(request with { EstimatedCost = 0m }, "handle"));   // without a cost there is nothing to add up
        await using var euro = Budget(currency: "EUR");
        Assert.Null(((ILlmBudget)euro).RestoreDurableReservation(request, "handle"));
        Assert.Throws<ArgumentException>(() => Budget(currency: " "));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_settlement_returns_at_once_and_closing_logs_the_amount_without_the_user(bool failOpen)
    {
        var log = new Lines();
        var budget = Budget(log, failOpen);
        await budget.SettleAsync(Reservation(budget, "tenant-a"), 0.01m, Ct);
        var watch = Stopwatch.StartNew();   // the first one asks the database (Windows takes about 2 s to refuse), the next ones do not
        await budget.SettleAsync(Reservation(budget, "tenant-a"), 0.02m, Ct);
        await budget.SettleAsync(Reservation(budget, "tenant-b"), 0.04m, Ct);
        await budget.SettleAsync(Reservation(budget, "tenant-c"), 0m, Ct);   // only releases a reservation, so no cost is lost
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(1), $"It took {watch.Elapsed.TotalMilliseconds:0} ms.");
        Assert.Equal(0, budget.Unsettled);

        await budget.DisposeAsync();
        await budget.DisposeAsync();   // a container disposes the same object twice, by its type and by its interface

        Assert.Equal(3, budget.Unsettled);
        var errors = log.All.Where(static line => line.StartsWith("Error", StringComparison.Ordinal)).Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(2, errors.Length);
        Assert.Contains("0.03 USD for tenant-a (2 settlements)", errors[0], StringComparison.Ordinal);
        Assert.Contains("0.04 USD for tenant-b (1 settlements)", errors[1], StringComparison.Ordinal);
        Assert.DoesNotContain("private-user", string.Join('\n', log.All), StringComparison.Ordinal);
    }

    /// <summary>A caller may settle again after an error elsewhere (CompositeLlmBudget). One cost waits once and is reported once.</summary>
    [Fact]
    public async Task A_settlement_repeated_while_it_waits_is_counted_once()
    {
        var log = new Lines();
        var budget = Budget(log);
        var reservation = Reservation(budget, "tenant-a");
        for (var i = 0; i < 3; i++) await budget.SettleAsync(reservation, 0.02m, Ct);
        await budget.DisposeAsync();
        Assert.Equal(1, budget.Unsettled);
        Assert.Contains("0.02 USD for tenant-a (1 settlements)", Assert.Single(log.All, static line => line.StartsWith("Error", StringComparison.Ordinal)), StringComparison.Ordinal);
    }

    /// <summary>With several hosts in the connection string Npgsql wraps one error for each of them. It is an outage as with one host, so the cost waits in the queue.</summary>
    [Fact]
    public async Task Several_hosts_that_do_not_answer_are_an_outage_too()
    {
        await using var source = NpgsqlDataSource.Create("Host=127.0.0.1:1,127.0.0.1:2;Database=none;Username=none;Timeout=2");
        var error = await Assert.ThrowsAsync<NpgsqlException>(() => source.OpenConnectionAsync(Ct).AsTask());
        Assert.IsType<AggregateException>(error.InnerException);
        Assert.True(PostgresOutage.Is(error));
    }

    /// <summary>A server that asks for a password when the connection string has none is a wrong setting, so FailOpen must not switch the budget off.</summary>
    [Fact]
    public async Task Fail_open_does_not_cover_a_missing_password()
    {
        using var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        var asking = Task.Run(async () =>
        {
            using var client = await server.AcceptTcpClientAsync(Ct);
            var stream = client.GetStream();
            var length = new byte[4];
            await stream.ReadExactlyAsync(length, Ct);
            await stream.ReadExactlyAsync(new byte[BinaryPrimitives.ReadInt32BigEndian(length) - 4], Ct);   // StartupMessage
            await stream.WriteAsync(new byte[] { (byte)'R', 0, 0, 0, 8, 0, 0, 0, 3 }, Ct);   // AuthenticationCleartextPassword
            await stream.ReadAtLeastAsync(length, 1, throwOnEndOfStream: false, Ct);   // until the client closes
        }, Ct);
        var passwords = Path.GetTempFileName();   // empty, instead of the one of the developer
        await using var budget = new PostgresLlmBudget(new()
        {
            ConnectionString = $"Host=127.0.0.1;Port={((IPEndPoint)server.LocalEndpoint).Port};Database=none;Username=none;Passfile={passwords};SSL Mode=Disable;GSS Encryption Mode=Disable;Timeout=5",
            FailOpen = true,
        });
        var request = new BudgetRequest(new BudgetSubject("tenant-a"), "chat", "model", 0.01m, "USD");
        var error = await Assert.ThrowsAsync<NpgsqlException>(() => budget.ReserveAsync(request, Ct).AsTask());
        Assert.Contains("No password", error.Message, StringComparison.Ordinal);
        await asking;
        File.Delete(passwords);
    }

    [Fact]
    public async Task A_durable_reservation_gives_the_error_to_the_caller()
    {
        var log = new Lines();
        await using var owner = Budget(log, failOpen: true);
        ILlmBudget budget = owner;
        await Assert.ThrowsAnyAsync<NpgsqlException>(() => budget.SettleDurableAsync(Reservation(budget, "tenant-a"), 0.01m, Ct).AsTask());
        Assert.Empty(log.All);
    }

    [Fact]
    public async Task A_closed_budget_takes_no_settlements()
    {
        var budget = Budget();
        var reservation = Reservation(budget, "tenant-a");
        await budget.DisposeAsync();
        await Assert.ThrowsAnyAsync<Exception>(() => budget.SettleAsync(reservation, 0.01m, Ct).AsTask());
    }

    [Theory]
    [InlineData("1", "79228162514264337593543950335", "10", true)]
    [InlineData("-5", "79228162514264337593543950335", "10", true)]
    [InlineData("4", "6", "10", false)]
    [InlineData("4", "6.01", "10", true)]
    [InlineData("10", "0", "10", true)]
    public void Comparing_with_a_limit_does_not_overflow(string used, string estimate, string limit, bool expected) =>
        Assert.Equal(expected, PostgresLlmBudget.ExceedsLimit(
            decimal.Parse(used, CultureInfo.InvariantCulture), decimal.Parse(estimate, CultureInfo.InvariantCulture), decimal.Parse(limit, CultureInfo.InvariantCulture)));

    /// <summary>The name goes into SQL. PostgreSQL cuts identifiers at 63 bytes, so a longer one could point at someone else's schema.</summary>
    [Fact]
    public async Task A_schema_name_is_checked_before_any_connection()
    {
        foreach (var name in new[] { "", "Upper", "with space", "a;drop", "s\n", new string('s', 62) + "\n", new string('s', 64) })
        {
            Assert.ThrowsAny<ArgumentException>(() => new PostgresUsageSink(new() { ConnectionString = Nowhere, Schema = name }));
            Assert.ThrowsAny<ArgumentException>(() => new PostgresLlmBudget(new() { ConnectionString = Nowhere, Schema = name }));
        }

        await using var usage = new PostgresUsageSink(new() { ConnectionString = Nowhere, Schema = new string('s', 63) });
        await using var budget = new PostgresLlmBudget(new() { ConnectionString = Nowhere, Schema = new string('s', 63) });
        Assert.All([usage.GetSchemaScript(), budget.GetSchemaScript()], static script => Assert.Contains(new string('s', 63) + ".llm_", script, StringComparison.Ordinal));
    }

    /// <summary>A missing tenant, such as an empty identifier from a sign-in, must not return the costs of every tenant.</summary>
    [Fact]
    public async Task A_report_without_a_tenant_is_an_error()
    {
        await using var sink = new PostgresUsageSink(new() { ConnectionString = Nowhere });
        var (from, to) = (DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch.AddDays(1));
        await Assert.ThrowsAsync<ArgumentNullException>(() => sink.ByModelAsync(null!, from, to, Ct));
        await Assert.ThrowsAsync<ArgumentNullException>(() => sink.ByDayAsync(null!, from, to, Ct));
        await Assert.ThrowsAnyAsync<ArgumentException>(() => sink.ByDimensionAsync(" ", UsageDimension.User, from, to, Ct));
    }

    [Fact]
    public async Task Registering_twice_writes_each_record_once()
    {
        var services = new ServiceCollection();
        for (var i = 0; i < 2; i++)
        {
            services.AddZiarnoUsagePostgreSql(static o => o.ConnectionString = Nowhere);
            services.AddZiarnoBudgetPostgreSql(static o => o.ConnectionString = Nowhere);
        }

        await using var provider = services.BuildServiceProvider();
        Assert.Same(provider.GetRequiredService<PostgresUsageSink>(), Assert.Single(provider.GetServices<ILlmUsageSink>()));
        Assert.Same(provider.GetRequiredService<PostgresLlmBudget>(), provider.GetRequiredService<ILlmBudget>());
    }

    private sealed class Lines : ILogger
    {
        private readonly ConcurrentQueue<string> _lines = new();

        public IReadOnlyCollection<string> All => _lines;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (IsEnabled(logLevel))
            {
                _lines.Enqueue(string.Create(CultureInfo.InvariantCulture, $"{logLevel}: {formatter(state, exception)} | {exception}"));
            }
        }
    }
}
