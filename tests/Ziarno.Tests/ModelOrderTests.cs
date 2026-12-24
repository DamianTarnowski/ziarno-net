using Ziarno.Pipeline;

namespace Ziarno.Tests;

/// <summary>The order of models in speech, image, video and voice tasks.</summary>
public sealed class ModelOrderTests
{
    [Fact]
    public void Circuit_that_closes_while_the_order_is_built_neither_drops_nor_repeats_a_model()
    {
        // The clock moves on every reading, so for some starting point the break ends between any two readings.
        for (var start = 0; start < 12; start++)
        {
            var clock = new SteppingClock();
            var health = new ModelHealth(new FailoverOptions { BreakAfterFailures = 1, BreakSeconds = 60 }, clock);
            health.Failure("a", new LlmException(LlmErrorKind.ServerError, "down", "p", "m"));
            health.Failure("b", new LlmException(LlmErrorKind.ServerError, "down", "p", "m"));
            clock.Skip(TimeSpan.FromSeconds(48 + start));
            clock.Step = TimeSpan.FromSeconds(1);

            Assert.Equal(["a", "b", "c"], health.Order(["a", "b", "c"], static m => m).Order(StringComparer.Ordinal));
        }
    }

    [Fact]
    public void Models_with_an_open_circuit_go_last_and_unconfigured_ones_are_left_out()
    {
        var health = new ModelHealth(new FailoverOptions { BreakAfterFailures = 1 }, TimeProvider.System);
        health.Failure("a", new LlmException(LlmErrorKind.ServerError, "down", "p", "m"));
        health.MarkNotConfigured("b", new LlmException(LlmErrorKind.Unauthorized, "no key", "p", "m"));

        Assert.Equal(["c", "d", "a"], health.Order(["a", "b", "c", "d"], static m => m));
        Assert.Equal(["b"], health.Order(["b"], static m => m));
    }

    private sealed class SteppingClock : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

        public TimeSpan Step { get; set; }

        public void Skip(TimeSpan time) => _now += time;

        public override DateTimeOffset GetUtcNow() => _now += Step;
    }
}
