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
    [InlineData("Etap 1 – 31.12.2026.", "Etap 1: termin 31.12.2026, etap 2: termin 15.03.2027")]   // the number in front of a date is not the start of a range
    [InlineData("Faktura 11 – 24.11.2026.", "Faktura nr 11 z dnia 24.11.2026")]
    [InlineData("Order 12 - 2026-08-21.", "Order 12, dated 2026-08-21")]
    [InlineData("Order 12 - 2026-08-21.", "[{\"order\":12,\"date\":\"2026-08-21\"}]")]
    [InlineData("In March 12 invoices were issued.", "{\"month\":\"March\",\"invoices\":12}")]
    [InlineData("January 25, February 30.", "{\"january\":25,\"february\":30}")]
    [InlineData("January 5, February 7.", "{\"january\":5,\"february\":7}")]
    [InlineData("In March 5 invoices were issued.", "March: F/1, F/2, F/3, F/4, F/5")]   // counted by the model, as other small numbers
    [InlineData("In March 5 IT tickets were closed.", "In March five IT tickets were closed.")]
    [InlineData("1–5 March 2026 is the first of two stages.", "Stages: 5 March 2026, 9 March 2026")]   // the 1 may be a label, like the 2 in "two"
    [InlineData("The deadline is March 5.", "Deadline: 2026-03-05")]
    [InlineData("Urlop trwa od 5 do 10 marca 2026 r.", "od 5 marca do 10 marca 2026 r.")]
    [InlineData("Urlop trwa od 5 do 10.03.2026.", "Urlop: 5.03–10.03.2026")]
    [InlineData("Urlop trwa od 28.02 do 10.03.2026.", "Urlop: 2026-02-28 – 2026-03-10")]
    [InlineData("The fair is on November 12-21.", "2026-11-12 – 2026-11-21")]
    [InlineData("W marcu 1345,75 zł.", "month,amount,currency\nfebruary,\"1,200.50\",PLN\nmarch,\"1,345.75\",PLN")]
    [InlineData("Alpha: 1,250 and 500.", "name,amount,count\nAlpha,\"1,250\",500\nBeta,\"2,300\",600")]
    [InlineData("Długopis kosztuje 12,50 zł.", "nazwa,cena,sztuki\nDługopis,\"12,50\",10\nKsiążka,\"24,99\",5")]
    [InlineData("Rura kosztuje 345 zł.", "nazwa,sztuki,cena\n\"Rura 5\"\", stal\",112,345\n\"Kolano, stal\",118,220")]
    [InlineData("Druga kwota to 345 zł.", "{\"kwoty\":[200,345,412],\"uwagi\":\"patrz \\\"A\\\" [1]\"}")]
    [InlineData("The second score was 200.", "{\"scores\":[100,200,300],\"note\":\"Line 1\\nSee [1]\"}")]
    [InlineData("The second score was 200.", "{\"result\":\"{\\\"scores\\\":[100,200,300]}\"}")]   // JSON inside a string of JSON
    [InlineData("Kara wynosi od 500 do 2 tys. zł.", "od 500 zł do 2000 zł")]
    [InlineData("It costs $500 to $2k.", "from 500 to 2,000 USD")]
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
    [InlineData("Urlop trwa od 5 do 10.03.2026.", "Urlop: 3–10.03.2026", "5")]
    [InlineData("The fair is on March 12.", "The fair is on March 14.", "March 12")]
    [InlineData("In March 15 invoices were issued.", "{\"month\":\"March\",\"invoices\":12}", "15")]
    [InlineData("The deadline is March 5.", "The deadline is March 6.", "5")]
    [InlineData("The deadline March 5 is final.", "The deadline is 6.03.2026.", "5")]
    [InlineData("March 5 has passed.", "March 6 has passed.", "5")]
    [InlineData("250.", "Limit wynosi 350 osób.", "250")]
    [InlineData("Limit osób:\n250.", "Limit wynosi 350 osób.", "250")]
    [InlineData("Według umowy kara wynosi\n500. Termin jest krótki.", "Kara wynosi 700 zł.", "500")]
    [InlineData("Alpha: 1,260.", "name,amount,count\nAlpha,\"1,250\",500\nBeta,\"2,300\",600", "1,260")]
    [InlineData("Kara wynosi 500 tys. zł.", "Kara wynosi od 500 do 2 tys. zł.", "500 tys.")]
    [InlineData("It costs $500 million.", "It costs $500 to $2 million.", "500 million")]
    public void Wrong_value_is_still_reported(string answer, string source, string claim) => Assert.Equal([claim], Unsupported(answer, source));

    /// <summary>A tool that cuts a text by length may leave half of an emoji, written as an escape or as a raw character.</summary>
    [Theory]
    [InlineData("{\"count\":1345,\"text\":\"abc\\ud83d\"}")]
    [InlineData("{\"count\":1345,\"text\":\"first\\nabc\ud83d\"}")]
    [InlineData("[1345, \"abc\ud83d\"]")]
    public void Source_with_half_of_a_surrogate_pair_is_read(string source)
    {
        Assert.Empty(Unsupported("There are 1345 users.", source));
        Assert.Equal(["1346"], Unsupported("There are 1346 users.", source));
    }

    /// <summary>
    /// The source has a loss of 1200. A plus in front of the amount contradicts it, even when the answer says „rabat” about another amount.
    /// Without a plus, or with the word about this amount, there is no warning.
    /// </summary>
    [Theory]
    [InlineData("Wynik: +1200,00 zł.", false)]
    [InlineData("Rabat wyniósł 50,00 zł, a wynik: +1200,00 zł.", false)]
    [InlineData("Rabat wyniósł 50,00 zł. Wynik: +1200,00 zł.", false)]
    [InlineData("Wynik: +1200,00 zł, po rabacie 50,00 zł.", false)]
    [InlineData("Rabat 50,00 zł; wynik **+ 1200,00 zł**.", false)]
    [InlineData("Rabat wyniósł 50,00 zł, a wynik: -1200,00 zł.", true)]
    [InlineData("Rabat wyniósł 50,00 zł, a strata wyniosła 1200,00 zł.", true)]
    [InlineData("Rabat wyniósł 50,00 zł, a wynik 1200,00 zł.", true)]
    [InlineData("Zwrot, zgodnie z fakturą 15/2026: +1200,00 zł.", true)]
    [InlineData("Dostaniesz +1200,00 zł zwrotu, a rabat to 50,00 zł.", true)]
    [InlineData("Na konto wpłynie +1200,00 zł, czyli zwrot.", true)]
    public void Plus_is_judged_by_the_words_about_its_own_amount(string answer, bool supported)
    {
        var check = AnswerVerifier.Verify(answer, ["Faktura 15/2026. Rabat: 50,00 zł. Wynik: -1200,00 zł."]);

        Assert.Equal(supported, Assert.Single(check.Claims, c => c.Text.Contains("1200", StringComparison.Ordinal)).Supported);
    }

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
