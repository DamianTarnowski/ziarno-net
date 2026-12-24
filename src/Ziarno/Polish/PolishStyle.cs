namespace Ziarno.Polish;

/// <summary>
/// Instruction fragments for Polish texts written to customers. They address two common problems: guessing the gender from a first name and
/// wrongly inflected names. Append them to the task's <c>ChatOptions.Instructions</c>.
/// </summary>
public static class PolishStyle
{
    /// <summary>No guessing of the gender of the addressee or third persons: impersonal and neutral forms.</summary>
    public const string GenderNeutral =
        "Nie zakładaj płci adresata ani osób, o których piszesz — także na podstawie imienia. Pisz bezosobowo albo formami " +
        "neutralnymi („Rezerwacja została potwierdzona”, „Możesz zmienić termin”, „Dziękujemy za wizytę”) zamiast zwrotów " +
        "„Pani/Pan” i czasowników z rodzajem („zarezerwowała Pani”, „zapisałeś się”).";

    /// <summary>First names and surnames in the nominative when the inflected form is uncertain.</summary>
    public const string Names =
        "Imion i nazwisk nie odmieniaj, jeśli nie masz pewności co do poprawnej formy — użyj wtedy konstrukcji, w której " +
        "zostają w mianowniku (np. „Klient: Ola Kowalska”, „Wizyta — Jan Nowak”).";

    /// <summary>Both fragments together.</summary>
    public const string All = GenderNeutral + " " + Names;
}
