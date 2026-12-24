using Microsoft.Extensions.AI;
using Ziarno.Tools;
using Ziarno.Tools.Execution;

namespace Ziarno.Tests;

/// <summary>
/// Deterministic detection of pasted external text (<see cref="UntrustedData.AssessPastedText"/>), the turn policy calculator
/// (<see cref="ToolWritePolicy.EvaluateTurn"/>) and narrow tool exemptions.
/// </summary>
public sealed class PastedTextAndWritePolicyTests
{

    [Fact]
    public void AssessPastedText_and_ReplacePastedTextInHistory_detect_pastes_line_breaks_and_format_the_placeholder()
    {
        // Empty and short text and leading or trailing spaces do not trigger escalation.
        var empty = UntrustedData.AssessPastedText(null);
        Assert.False(empty.IsPastedExternalText);
        Assert.Equal(PastedTextTrigger.None, empty.Trigger);
        Assert.Equal(0, empty.VisibleCharCount);
        Assert.Equal(0, empty.NonEmptyLineCount);

        var padded = UntrustedData.AssessPastedText("   A" + new string(' ', 600) + "\n\n  ");
        Assert.False(padded.IsPastedExternalText);
        Assert.Equal(1, padded.VisibleCharCount);
        Assert.Equal(1, padded.NonEmptyLineCount);

        var shortMsg = "Dodaj proszę zadanie na jutro o 10:00.";
        Assert.Equal(shortMsg, UntrustedData.ReplacePastedTextInHistory(shortMsg));

        // Single-line text of >= 500 characters (also with a hidden \u200B / BOM / unpaired surrogate inside) and the placeholder for one line.
        var longPasted = "\uFEFF" + new string('a', 250) + "\u200B\uD800" + new string('b', 250);
        var longAssessment = UntrustedData.AssessPastedText(longPasted);
        Assert.True(longAssessment.IsPastedExternalText);
        Assert.Equal(PastedTextTrigger.TotalChars, longAssessment.Trigger);
        Assert.Equal(500, longAssessment.VisibleCharCount);
        Assert.Equal(1, longAssessment.NonEmptyLineCount);
        Assert.Equal("[pasted external text — 500 characters, 1 line]", UntrustedData.ReplacePastedTextInHistory(longPasted));

        // Multi-line text of >= 200 characters with different line breaks: \r\n, \v (Word Shift+Enter), \f (PDF), \u0085 (NEL), \u2028, \u2029.
        var jobAd = "Stanowisko: Starszy specjalista ds. planowania dostaw i logistyki\r\n"
            + "Firma: Przykładowa Spółka Logistyczna S.A. z siedzibą w Warszawie\v"
            + "Wymagania: doświadczenie w systemach ERP, analiza kosztów transportu\f"
            + "Oferujemy: umowę o pracę oraz hybrydowy tryb pracy\u0085"
            + "Kontakt: rekrutacja@example.com\u2029";
        var adAssessment = UntrustedData.AssessPastedText(jobAd);
        Assert.True(adAssessment.IsPastedExternalText);
        Assert.Equal(PastedTextTrigger.MultilineChars, adAssessment.Trigger);
        Assert.Equal(5, adAssessment.NonEmptyLineCount);
        Assert.True(adAssessment.VisibleCharCount >= 200);

        // 3 lines with >= 200 characters (< 500) are NOT a paste; 5 very short lines (< 200) are NOT a paste.
        var threeLines = new string('x', 80) + "\n" + new string('y', 80) + "\n" + new string('z', 80);
        Assert.False(UntrustedData.AssessPastedText(threeLines).IsPastedExternalText);

        var fiveShortLines = "- jeden\n- dwa\n- trzy\n- cztery\n- pięć";
        Assert.False(UntrustedData.AssessPastedText(fiveShortLines).IsPastedExternalText);

        // Placeholder for different counts (1, 2, 4, 5, 12, 14, 22, 24, 112, 502).
        Assert.Equal("[pasted external text — 1 character, 1 line]", new PastedTextAssessment(true, PastedTextTrigger.TotalChars, 1, 1).FormatHistoryPlaceholder());
        Assert.Equal("[pasted external text — 2 characters, 2 lines]", new PastedTextAssessment(true, PastedTextTrigger.MultilineChars, 2, 2).FormatHistoryPlaceholder());
        Assert.Equal("[pasted external text — 4 characters, 4 lines]", new PastedTextAssessment(true, PastedTextTrigger.MultilineChars, 4, 4).FormatHistoryPlaceholder());
        Assert.Equal("[pasted external text — 5 characters, 5 lines]", new PastedTextAssessment(true, PastedTextTrigger.MultilineChars, 5, 5).FormatHistoryPlaceholder());
        Assert.Equal("[pasted external text — 12 characters, 14 lines]", new PastedTextAssessment(true, PastedTextTrigger.MultilineChars, 12, 14).FormatHistoryPlaceholder());
        Assert.Equal("[pasted external text — 22 characters, 112 lines]", new PastedTextAssessment(true, PastedTextTrigger.MultilineChars, 22, 112).FormatHistoryPlaceholder());
        Assert.Equal("[pasted external text — 502 characters, 24 lines]", new PastedTextAssessment(true, PastedTextTrigger.TotalChars, 502, 24).FormatHistoryPlaceholder());

        // Validation of the options and of the assessment constructor.
        Assert.Throws<ArgumentOutOfRangeException>(() => UntrustedData.AssessPastedText("x", new PastedTextOptions { MinTotalChars = 0 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => UntrustedData.AssessPastedText("x", new PastedTextOptions { MinTotalChars = 1_000_001 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => UntrustedData.AssessPastedText("x", new PastedTextOptions { MinTotalChars = 100, MinMultilineChars = 101 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => UntrustedData.AssessPastedText("x", new PastedTextOptions { MinNonEmptyLines = 1 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => UntrustedData.AssessPastedText("x", new PastedTextOptions { MinNonEmptyLines = 10_001 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new PastedTextAssessment(false, (PastedTextTrigger)99, 0, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new PastedTextAssessment(false, PastedTextTrigger.None, -1, 0));
    }

    [Fact]
    public void ToolWritePolicy_EvaluateTurn_enforces_default_Suggest_pastes_carry_over_exemptions_and_validation()
    {
        // No setting (null) -> the safe default Suggest.
        var noSetting = ToolWritePolicy.EvaluateTurn("t1", "u1");
        Assert.Equal(ToolWriteMode.Suggest, noSetting.EffectiveMode);
        Assert.Equal(ToolWriteMode.Suggest, noSetting.Context.Mode);
        Assert.Equal(ToolWriteHoldReason.DefaultSuggest, noSetting.HoldReason);
        Assert.False(noSetting.ShouldCarryOverUntrustedToNextTurn);

        // ReadOnly and explicit Suggest with a paste still signal ShouldCarryOverUntrustedToNextTurn.
        var pastedMessage = new string('W', 520);
        var readOnlyPasted = ToolWritePolicy.EvaluateTurn("t1", "u1", new ToolWriteTurnOptions { ConfiguredMode = ToolWriteMode.ReadOnly, UserMessage = pastedMessage });
        Assert.Equal(ToolWriteHoldReason.ReadOnly, readOnlyPasted.HoldReason);
        Assert.True(readOnlyPasted.ShouldCarryOverUntrustedToNextTurn);
        Assert.Null(readOnlyPasted.Context.WritePolicyVerifierAsync);

        var suggestPasted = ToolWritePolicy.EvaluateTurn("t1", "u1", new ToolWriteTurnOptions
        {
            ConfiguredMode = ToolWriteMode.Suggest,
            PolicyVersion = "v3",
            PolicyVerifierAsync = (_, _) => ValueTask.FromResult<ToolWritePolicySnapshot?>(ToolWritePolicySnapshot.DefaultSuggest("v3")),
            UserMessage = pastedMessage,
        });
        Assert.Equal(ToolWriteHoldReason.UserSuggest, suggestPasted.HoldReason);
        Assert.True(suggestPasted.ShouldCarryOverUntrustedToNextTurn);
        Assert.Null(suggestPasted.Context.WritePolicyVerifierAsync);

        // A clean AutoExecute turn with a pinned policy version, Items and GuardCriteria.
        var items = new Dictionary<string, object?> { ["caseId"] = "42" };
        var criteria = new InjectionGuardCriteria { AssistantNames = ["Asystent"] };
        var clean = ToolWritePolicy.EvaluateTurn("t1", "u1", new ToolWriteTurnOptions
        {
            ConfiguredMode = ToolWriteMode.AutoExecute,
            PolicyVersion = "v7",
            PolicyVerifierAsync = (_, _) => ValueTask.FromResult<ToolWritePolicySnapshot?>(new ToolWritePolicySnapshot(ToolWriteMode.AutoExecute, "v7")),
            UserMessage = "Zapisz krótką notatkę ze spotkania.",
            Items = items,
            GuardCriteria = criteria,
        });
        Assert.Equal(ToolWriteMode.AutoExecute, clean.EffectiveMode);
        Assert.Equal(ToolWriteHoldReason.None, clean.HoldReason);
        Assert.False(clean.Context.UntrustedInput);
        Assert.Equal("v7", clean.Context.WritePolicyVersion);
        Assert.NotNull(clean.Context.WritePolicyVerifierAsync);
        Assert.Same(items, clean.Context.Items);
        Assert.Same(criteria, clean.Context.GuardCriteria);

        // Pasted text without exemptions -> fail-closed drop to Suggest and carry-over to the next turn.
        var pastedNoExempt = ToolWritePolicy.EvaluateTurn("t1", "u1", new ToolWriteTurnOptions
        {
            ConfiguredMode = ToolWriteMode.AutoExecute,
            UserMessage = pastedMessage,
        });
        Assert.Equal(ToolWriteMode.Suggest, pastedNoExempt.EffectiveMode);
        Assert.Equal(ToolWriteHoldReason.PastedExternalText, pastedNoExempt.HoldReason);
        Assert.True(pastedNoExempt.Context.UntrustedInput);
        Assert.True(pastedNoExempt.ShouldCarryOverUntrustedToNextTurn);

        // Pasted text with the exemption ["add_offer"] -> AutoExecute, UntrustedInput and a narrow exemption only for this message.
        var pastedExempt = ToolWritePolicy.EvaluateTurn("t1", "u1", new ToolWriteTurnOptions
        {
            ConfiguredMode = ToolWriteMode.AutoExecute,
            UserMessage = pastedMessage,
            PastedInputExemptTools = ["add_offer"],
        });
        Assert.Equal(ToolWriteMode.AutoExecute, pastedExempt.EffectiveMode);
        Assert.Equal(ToolWriteHoldReason.PastedExternalText, pastedExempt.HoldReason);
        Assert.True(pastedExempt.Context.UntrustedInput);
        Assert.True(pastedExempt.HasPastedInputExemptions);
        Assert.Equal(["add_offer"], pastedExempt.Context.UntrustedInputExemptTools);

        // Carry-over from the previous turn (clean vs pasted current message) and ExplicitUntrustedInput never get exemptions.
        var carryOverClean = ToolWritePolicy.EvaluateTurn("t1", "u1", new ToolWriteTurnOptions
        {
            ConfiguredMode = ToolWriteMode.AutoExecute,
            UserMessage = "Krótka kontynuacja.",
            PreviousTurnHadUntrustedData = true,
            PastedInputExemptTools = ["add_offer"],
        });
        Assert.Equal(ToolWriteMode.Suggest, carryOverClean.EffectiveMode);
        Assert.Equal(ToolWriteHoldReason.PreviousTurnUntrusted, carryOverClean.HoldReason);
        Assert.Null(carryOverClean.Context.UntrustedInputExemptTools);
        Assert.False(carryOverClean.ShouldCarryOverUntrustedToNextTurn);

        var carryOverPasted = ToolWritePolicy.EvaluateTurn("t1", "u1", new ToolWriteTurnOptions
        {
            ConfiguredMode = ToolWriteMode.AutoExecute,
            UserMessage = pastedMessage,
            PreviousTurnHadUntrustedData = true,
            PastedInputExemptTools = ["add_offer"],
        });
        Assert.Equal(ToolWriteMode.Suggest, carryOverPasted.EffectiveMode);
        Assert.True(carryOverPasted.ShouldCarryOverUntrustedToNextTurn);

        var explicitUntrusted = ToolWritePolicy.EvaluateTurn("t1", "u1", new ToolWriteTurnOptions
        {
            ConfiguredMode = ToolWriteMode.AutoExecute,
            UserMessage = pastedMessage,
            ExplicitUntrustedInput = true,
            PastedInputExemptTools = ["add_offer"],
        });
        Assert.Equal(ToolWriteMode.Suggest, explicitUntrusted.EffectiveMode);
        Assert.Equal(ToolWriteHoldReason.ExplicitUntrustedInput, explicitUntrusted.HoldReason);
        Assert.Null(explicitUntrusted.Context.UntrustedInputExemptTools);

        // Fail-closed validation: unknown mode, spaces in the version or tool name, hidden characters.
        Assert.Throws<ArgumentOutOfRangeException>(() => ToolWritePolicy.EvaluateTurn("t1", "u1", new ToolWriteTurnOptions { ConfiguredMode = (ToolWriteMode)99 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ToolWritePolicySnapshot((ToolWriteMode)99, "v1"));
        Assert.Throws<ArgumentException>(() => new ToolWritePolicySnapshot(ToolWriteMode.Suggest, " v1 "));
        Assert.Throws<ArgumentException>(() => new ToolWritePolicySnapshot(ToolWriteMode.Suggest, "v1\u200B"));
        Assert.Throws<ArgumentException>(() => ToolWritePolicy.EvaluateTurn("t1", "u1", new ToolWriteTurnOptions { PastedInputExemptTools = [" add_offer "] }));
        Assert.Throws<ArgumentException>(() => ToolWritePolicy.EvaluateTurn("t1", "u1", new ToolWriteTurnOptions { PastedInputExemptTools = ["add offer"] }));
    }

}
