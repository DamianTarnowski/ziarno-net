using Microsoft.Extensions.AI;
using Ziarno.Verification;

namespace Ziarno.Tests;

/// <summary>Everyday notation that correct answers use: English amounts, dates and times, ranges, bold, list numbers, compact JSON and CSV sources.</summary>
public sealed class AnswerVerifierNotationTests
{
    private static string[] Unsupported(string answer, string source) =>
        [.. AnswerVerifier.Verify(answer, [source]).Claims.Where(c => !c.Supported).Select(c => c.Text)];

    [Theory]
    [InlineData("Total revenue was $1,234,567.", "{\"total\": 1234567}")]
    [InlineData("Revenue reached $3.4 million.", "{\"revenue\": 3412345}")]
    [InlineData("Revenue reached $3.4M and debt €2bn.", "Revenue 3,400,000; debt 2,000,000,000")]
    [InlineData("There are about 45,000 users.", "{\"users\": 45210}")]
    [InlineData("Koszt to około **45 000 zł**.", "Koszt: 45 210 zł")]
    [InlineData("The cost is about $45,000.", "Cost: 45210")]
    [InlineData("Średnio 157,89 zł, udział 33,33%.", "{\"avg\":157.894736842,\"share\":33.333333333}")]
    [InlineData("The invoice is due on November 24, 2026.", "{\"due\": \"2026-11-24\"}")]
    [InlineData("The invoice is due on 24th of November 2026 or Nov. 24.", "Due: 24.11.2026")]
    [InlineData("Open from 9:00 AM to 5:30 PM, on Sunday until 12 PM.", "Opens 09:00, closes 17:30, Sunday 12:00")]
    [InlineData("Koszt 15–20 tys. zł, potem od 1,5 do 2 mln zł.", "od 15 000 do 20 000 zł, 1 500 000 – 2 000 000 zł")]
    [InlineData("It costs $15 to $20 million.", "between 15,000,000 and 20,000,000 USD")]
    [InlineData("Urlop trwa od 12 do 21 sierpnia 2026 r.", "od 2026-08-12 do 2026-08-21")]
    [InlineData("The fair is on November 12-21, 2026.", "2026-11-12 – 2026-11-21")]
    [InlineData("Steps:\n10. pay\n11. sign\n### 12) Summary", "pay sign summary")]
    [InlineData("The bank fee is $450.00.", "{\"title\":\"x\",\"amount\":-450.00}")]
    [InlineData("Prowizja banku: 450,00 zł", "{\"title\":\"x\",\"amount\":-450.00}")]
    [InlineData("It has 500 GB of storage and 100 Mbps.", "Capacity 500GB, speed 100Mbps")]
    [InlineData("January 1,200, February 1,345, March 1,412.", "{\"Units\":[1200,1345,1412,412],\"Ok\":true}")]
    [InlineData("March sales were $14,120.50.", "{\"sales\":[12000.5,13450.25,14120.5]}")]
    [InlineData("The score was 87.", "{\"scores\":[91,87,78]}")]
    [InlineData("Marzec: 412 szt. za 8 240 zł.", "miesiąc,sztuki,wartość\nluty,380,7600.00\nmarzec,412,8240.00")]
    public void Correct_answer_gives_no_warning(string answer, string source) => Assert.Empty(Unsupported(answer, source));

    [Theory]
    [InlineData("Total revenue was $1,234,999.", "Total revenue was $1,234,567.", "1,234,999")]
    [InlineData("Revenue reached $3.5 million.", "{\"revenue\": 3412345}", "3.5 million")]
    [InlineData("The meeting is on January 5, 2027.", "Meeting: 2027-03-09", "January 5, 2027")]
    [InlineData("Closes at 5:30 PM.", "Closes 05:30", "5:30 PM")]
    [InlineData("Koszt 16–20 tys. zł.", "od 15 000 do 20 000 zł", "16")]
    [InlineData("Średnio 157,88 zł.", "{\"avg\":157.894736842}", "157,88")]
    [InlineData("The score was 88.", "{\"scores\":[91,87,78]}", "88")]
    [InlineData("It has 600GB of storage.", "Capacity 500 GB", "600")]
    [InlineData("There are 45,000 users.", "{\"users\": 45210}", "45,000")]
    [InlineData("There are about 46,000 users.", "{\"users\": 45210}", "46,000")]
    [InlineData("Section 11. applies", "Section 12. applies", "11")]
    public void Wrong_value_is_still_reported(string answer, string source, string claim) => Assert.Equal([claim], Unsupported(answer, source));

    [Fact]
    public void Tool_result_is_checked_as_the_text_that_the_model_got()
    {
        using var result = System.Text.Json.JsonDocument.Parse("{\"Customer\":\"Za\\u017C\\u00F3\\u0142\\u0107\",\"Client\":\"O\\u0027Brien \\u0026 Sons\",\"Note\":\"Line one\\nline two\"}");
        var sources = AnswerVerifier.ToolResults([new ChatMessage(ChatRole.Tool, [new FunctionResultContent("c1", result.RootElement.Clone())])]);

        var check = AnswerVerifier.Verify("Klient „O'Brien & Sons” i „Zażółć”, notatka „Line one line two”.", sources);

        Assert.All(check.Claims, claim => Assert.True(claim.Supported, claim.Text));
    }

    [Fact]
    public void Found_quote_can_be_checked_again_with_its_full_stop()
    {
        const string Page = "The goods are delivered. Then paid.";
        var located = AnswerVerifier.LocateQuote("The goods are delivered.", Page);

        var again = AnswerVerifier.VerifySpan(Page, located.Start, located.Length, "The goods are delivered.", null, normalizedTextComparison: true);

        Assert.Equal(SpanVerificationStatus.Verified, again.Status);
    }
}
