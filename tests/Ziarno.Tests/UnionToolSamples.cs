#if NET11_0_OR_GREATER
// SYSLIB1227: the STJ generator warns when it sees a union with several object cases and no classifier (ZrodloCeny, Wynik<Kwota>
// in record fields from the context), because it cannot recognize the case itself. Ziarno reads them with a classifier based on the "case"
// field, which the tests prove, so the warning is suppressed here; an application would rather add
// [JsonUnion(TypeClassifier = typeof(UnionCaseClassifier))].
#pragma warning disable SYSLIB1227
using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Serialization;
using Ziarno.Tools;

namespace Ziarno.Tests.Unions;

// C# 15 unions in generated tools, in shapes typical of applications: Wynik<T>(T, Odmowa), a price source with several object cases,
// a union of simple cases, a union in a record field, a union with a union as a case. Only net11.0: unions need the
// UnionAttribute/IUnion types from runtime 11.

/// <summary>A refusal record with its own <c>Case</c> property (STJ writes "Case": "Odmowa").</summary>
public sealed record Odmowa(IReadOnlyList<string> Powody)
{
    [JsonPropertyOrder(-1)]
    public string Case => nameof(Odmowa);
}

public sealed record Kwota(decimal Wartosc, string Waluta);

public sealed record OfertaDostawcy([property: Description("Nazwa dostawcy")] string Dostawca, decimal Cena, DateOnly WaznaDo);

public sealed record Cennik(string Nazwa, string Wersja);

public sealed record Zalozenie(string Opis, decimal Minimum, decimal Maksimum);

public enum Jednostka
{
    Sztuka,
    Metr,
}

public union ZrodloCeny(OfertaDostawcy, Cennik, Zalozenie);

public union Wynik<T>(T, Odmowa);

public union LiczbaLubTekst(int, string);

/// <summary>A union with a union as a case: the cases of the outer union are the cases of ZrodloCeny and Odmowa.</summary>
public union ZrodloAlboOdmowa(ZrodloCeny, Odmowa);

/// <summary>A union of value cases: an array, an enum (written as a name), true/false.</summary>
public union Wartosci(IReadOnlyList<int>, Jednostka, bool);

/// <summary>A union with the Ziarno classifier: STJ reads it everywhere (also without Ziarno) by the "case" field.</summary>
[JsonUnion(TypeClassifier = typeof(UnionCaseClassifier))]
public union ZrodloZKlasyfikatorem(OfertaDostawcy, Cennik);

/// <summary>A record with a union in a field, read by STJ from the context; a union without its own classifier gets the Ziarno classifier.</summary>
public sealed record PozycjaKosztorysu(string Nazwa, decimal Ilosc, ZrodloCeny Zrodlo, ZrodloCeny? Alternatywa = null);

/// <summary>A record with a union that has the application's classifier.</summary>
public sealed record PozycjaZKlasyfikatorem(string Nazwa, ZrodloZKlasyfikatorem Zrodlo);

/// <summary>A union with a dictionary case, which in JSON has no room for the "case" field (structured output refuses it with a description).</summary>
public union ZeSlownikiem(Dictionary<string, int>, Kwota);

public sealed record RekordZeSlownikiem(ZeSlownikiem Wartosc);

[JsonPolymorphic(TypeDiscriminatorPropertyName = "case")]
[JsonDerivedType(typeof(Przelew), "przelew")]
public abstract record Polecenie;

public sealed record Przelew(decimal Kwota) : Polecenie;

/// <summary>A union whose case has a discriminator of the same name as the field of the union.</summary>
public union PolecenieLubTekst(Polecenie, string);

public sealed record ZPoleceniem(PolecenieLubTekst Wartosc);

/// <summary>A number or an enum (written as a number in this context); the numeric case takes precedence over the enum.</summary>
public union LiczbaLubJednostka(int, Jednostka);

public sealed record ZJednostka(LiczbaLubJednostka W);

/// <summary>A result with a union in a field, written by STJ (a case has no "case" field unless the record has its own "Case").</summary>
public sealed record WycenaPozycji(string Nazwa, Wynik<Kwota> Cena);

// A context with a union without a classifier (the PozycjaKosztorysu.Zrodlo field): the STJ generator reports SYSLIB1227 at the union
// declaration because it cannot recognize the case itself. Ziarno reads it with a classifier based on the "case" field, so the warning
// is suppressed in the tests.
[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(Kwota))]
[JsonSerializable(typeof(Odmowa))]
[JsonSerializable(typeof(OfertaDostawcy))]
[JsonSerializable(typeof(Cennik))]
[JsonSerializable(typeof(Zalozenie))]
[JsonSerializable(typeof(PozycjaKosztorysu))]
[JsonSerializable(typeof(PozycjaZKlasyfikatorem))]
[JsonSerializable(typeof(WycenaPozycji))]
[JsonSerializable(typeof(ZrodloZKlasyfikatorem))]
[JsonSerializable(typeof(List<int>))]
[JsonSerializable(typeof(IReadOnlyList<int>))]
[JsonSerializable(typeof(RekordZeSlownikiem))]
[JsonSerializable(typeof(ZJednostka))]
[JsonSerializable(typeof(ZPoleceniem))]
[JsonSerializable(typeof(List<PozycjaKosztorysu>))]
public sealed partial class UnieJson : JsonSerializerContext;

/// <summary>Tools with unions in arguments and results.</summary>
[ZiarnoToolJson(typeof(UnieJson))]
public static partial class NarzedziaZUniami
{
    [ZiarnoTool("wycen"), Description("Wycenia pozycję na podstawie źródła ceny.")]
    public static Wynik<Kwota> Wycen([Description("Źródło ceny pozycji")] ZrodloCeny zrodlo, decimal ilosc = 1) => zrodlo switch
    {
        OfertaDostawcy oferta => new Kwota(oferta.Cena * ilosc, "PLN"),
        Cennik cennik => new Odmowa([$"Cennik {cennik.Nazwa} {cennik.Wersja} nie ma tej pozycji."]),
        Zalozenie zalozenie => new Kwota((zalozenie.Minimum + zalozenie.Maksimum) / 2 * ilosc, "PLN"),
        null => new Odmowa(["Brak źródła ceny."]),
    };

    [ZiarnoTool("opisz_wartosc"), Description("Opisuje liczbę albo tekst.")]
    public static LiczbaLubTekst Opisz(LiczbaLubTekst wartosc, LiczbaLubTekst? druga = null) => wartosc switch
    {
        int liczba => liczba * 2,
        string tekst => tekst.ToUpperInvariant() + (druga.HasValue ? "+" : ""),
        null => "pusto",
    };

    [ZiarnoTool("zrodlo_lub_odmowa"), Description("Zwraca przekazaną wartość — unia z unią w przypadku.")]
    public static ZrodloAlboOdmowa Powtorz(ZrodloAlboOdmowa wartosc) => wartosc;

    [ZiarnoTool("wartosci"), Description("Zwraca przekazaną wartość — przypadki proste i tablica.")]
    public static Wartosci PowtorzWartosci(Wartosci wartosc) => wartosc;

    [ZiarnoTool("dodaj_pozycje"), Description("Dodaje pozycję kosztorysu; zwraca nazwę przypadku źródła.")]
    public static string DodajPozycje(PozycjaKosztorysu pozycja, IReadOnlyList<ZrodloCeny>? inne = null) =>
        Nazwa(pozycja.Zrodlo) + "/" + (pozycja.Alternatywa is { } alternatywa ? Nazwa(alternatywa) : "-") + "/" + (inne?.Count ?? 0);

    [ZiarnoTool("pozycja_z_klasyfikatorem"), Description("Pozycja z unią z klasyfikatorem aplikacji.")]
    public static string PozycjaKlasyfikator(PozycjaZKlasyfikatorem pozycja) => pozycja.Zrodlo switch
    {
        OfertaDostawcy => "oferta",
        Cennik => "cennik",
        null => "brak",
    };

    [ZiarnoTool("wycena_pozycji"), Description("Wynik z unią w polu rekordu.")]
    public static WycenaPozycji Wycena(bool odmowa) =>
        new("Kabel", odmowa ? new Wynik<Kwota>(new Odmowa(["brak ceny"])) : new Wynik<Kwota>(new Kwota(10m, "PLN")));

    [ZiarnoTool("pusta_unia"), Description("Zwraca pustą unię (default).")]
    public static Task<Wynik<Kwota>> PustaAsync() => Task.FromResult(default(Wynik<Kwota>));

    [ZiarnoTool("moze_bez_wyniku"), Description("Wynik T? z unią.")]
    public static Wynik<Kwota>? MozeBezWyniku(bool jest) => jest ? new Wynik<Kwota>(new Kwota(1m, "EUR")) : default(Wynik<Kwota>?);   // "jest ? kwota : null" gives CS8604 (null passed to the case constructor)

    internal static string Nazwa(ZrodloCeny zrodlo) => zrodlo switch
    {
        OfertaDostawcy => "oferta",
        Cennik => "cennik",
        Zalozenie => "zalozenie",
        null => "brak",
    };
}
#endif
