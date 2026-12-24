namespace Ziarno.Polish;

/// <summary>
/// Polish identifiers with a checksum, for validating in code the data read by a model (invoices, contracts, forms): a NIP with a wrong
/// checksum after reading is almost always a reading error, not an error in the document. Spaces, hyphens and dots are ignored, and a
/// country prefix is allowed where documents use it ("PL 123-456-32-18"); any other character makes the identifier invalid.
/// Validity in a register (the Polish VAT white list, VIES, GUS) is a separate matter; only the form and the checksum are checked here.
/// </summary>
public static class PolishIds
{
    private static readonly int[] NipWeights = [6, 5, 7, 2, 3, 4, 5, 6, 7];
    private static readonly int[] Regon9Weights = [8, 9, 2, 3, 4, 5, 6, 7];
    private static readonly int[] Regon14Weights = [2, 4, 8, 5, 0, 9, 7, 3, 6, 1, 2, 4, 8];
    private static readonly int[] PeselWeights = [1, 3, 7, 9, 1, 3, 7, 9, 1, 3];

    /// <summary>
    /// NIP (tax ID): 10 digits, checksum with weights 6, 5, 7, 2, 3, 4, 5, 6, 7 (a remainder of 10 = impossible NIP). The "PL" prefix is allowed.
    /// All zeros have a correct checksum, but they are a model's placeholder for an unreadable field, so they are invalid.
    /// </summary>
    public static bool IsValidNip(string? nip) =>
        Compact(nip, "PL") is { Length: 10 } d && !AllZeros(d) && Checksum(d, NipWeights) % 11 is var control && control != 10
        && control == d[9] - '0';

    /// <summary>
    /// REGON (business register number): 9 or 14 digits with a checksum (a remainder of 10 counts as 0); in the 14-digit form (a local unit) the
    /// first 9 digits are the REGON of the entity and must be valid too. All zeros are invalid.
    /// </summary>
    public static bool IsValidRegon(string? regon) => Compact(regon, null) switch
    {
        { Length: 9 } d => !AllZeros(d) && Regon9(d),
        { Length: 14 } d => !AllZeros(d[..9]) && Regon9(d[..9]) && Checksum(d, Regon14Weights) % 11 % 10 == d[13] - '0',
        _ => false,
    };

    /// <summary>PESEL (personal ID): 11 digits, a checksum and an existing date of birth (the month encodes the century: +80, 0, +20, +40, +60).</summary>
    public static bool IsValidPesel(string? pesel) =>
        Compact(pesel, null) is { Length: 11 } d && (10 - Checksum(d, PeselWeights) % 10) % 10 == d[10] - '0' && BirthDate(d) is not null;

    /// <summary>Date of birth from a valid PESEL (null when the PESEL is invalid).</summary>
    public static DateOnly? PeselBirthDate(string? pesel) => IsValidPesel(pesel) ? BirthDate(Compact(pesel, null)!) : null;

    /// <summary>
    /// IBAN: mod 97 check (ISO 13616) for any country; a Polish IBAN has 28 characters. 26 digits alone (an NRB from an invoice, without "PL")
    /// are checked as a Polish account.
    /// </summary>
    public static bool IsValidIban(string? iban)
    {
        if (string.IsNullOrWhiteSpace(iban))
        {
            return false;
        }

        var compact = new string([.. iban.Where(c => !IsSeparator(c)).Select(char.ToUpperInvariant)]);
        if (compact.Length == 26 && compact.All(char.IsAsciiDigit))
        {
            compact = "PL" + compact;
        }

        if (compact.Length is < 15 or > 34 || !char.IsAsciiLetterUpper(compact[0]) || !char.IsAsciiLetterUpper(compact[1])
            || !char.IsAsciiDigit(compact[2]) || !char.IsAsciiDigit(compact[3]) || !compact.Skip(4).All(char.IsAsciiLetterOrDigit)
            || (compact.StartsWith("PL", StringComparison.Ordinal) && (compact.Length != 28 || !compact.Skip(2).All(char.IsAsciiDigit))))
        {
            return false;
        }

        // The first four characters go to the end, letters count as 10–35, and the remainder of division by 97 is computed piecewise.
        var remainder = 0;
        foreach (var c in compact[4..] + compact[..4])
        {
            remainder = char.IsAsciiDigit(c)
                ? (remainder * 10 + (c - '0')) % 97
                : (remainder * 100 + (c - 'A' + 10)) % 97;
        }

        return remainder == 1;
    }

    /// <summary>
    /// Luhn algorithm (mod 10) for a string of at least 2 ASCII digits. Spaces, hyphens and dots are ignored; all zeros or any other characters
    /// are rejected. To check payment card numbers (length 13–19 and IIN prefix), use <see cref="IsValidPaymentCard"/>.
    /// </summary>
    public static bool IsValidLuhn(string? number)
    {
        if (Compact(number, null) is not { Length: >= 2 } digits || AllZeros(digits))
        {
            return false;
        }

        return CheckLuhnDigits(digits);
    }

    /// <summary>
    /// Payment card number (ISO/IEC 7812): 13–19 ASCII digits, a recognizable issuer prefix IIN/BIN
    /// (Visa <c>4</c>, Mastercard <c>51–55</c>/<c>2221–2720</c>, Maestro/Discover/UnionPay <c>50</c>/<c>56–59</c>/<c>6</c>,
    /// Amex/Diners/JCB <c>30</c>/<c>34–39</c>) and a valid Luhn checksum. This avoids confusion with Unix timestamps, EAN-13 codes and the
    /// 14-digit REGON.
    /// </summary>
    public static bool IsValidPaymentCard(string? cardNumber)
    {
        if (Compact(cardNumber, null) is not { Length: >= 13 and <= 19 } digits
            || AllZeros(digits)
            || !HasPaymentCardIinPrefix(digits))
        {
            return false;
        }

        return CheckLuhnDigits(digits);
    }

    private static bool HasPaymentCardIinPrefix(string digits)
    {
        var first = digits[0];
        if (first is '4' or '5' or '6')
        {
            return true;
        }

        if (first == '3')
        {
            return digits[1] is '0' or (>= '4' and <= '9');
        }

        if (first == '2' && digits.Length >= 4)
        {
            var bin4 = (digits[0] - '0') * 1000 + (digits[1] - '0') * 100 + (digits[2] - '0') * 10 + (digits[3] - '0');
            return bin4 is >= 2221 and <= 2720;
        }

        return false;
    }

    private static bool CheckLuhnDigits(string digits)
    {
        var sum = 0;
        var doubleDigit = false;
        for (var i = digits.Length - 1; i >= 0; i--)
        {
            var d = digits[i] - '0';
            if (doubleDigit)
            {
                d *= 2;
                if (d > 9)
                {
                    d -= 9;
                }
            }

            sum += d;
            doubleDigit = !doubleDigit;
        }

        return sum % 10 == 0;
    }

    /// <summary>Digits only, without separators and the country prefix; null when there are other characters.</summary>
    private static string? Compact(string? text, string? countryPrefix)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var compact = new string([.. text.Where(c => !IsSeparator(c)).Select(char.ToUpperInvariant)]);
        if (countryPrefix is not null && compact.StartsWith(countryPrefix, StringComparison.Ordinal))
        {
            compact = compact[countryPrefix.Length..];
        }

        return compact.All(char.IsAsciiDigit) ? compact : null;
    }

    private static bool Regon9(string d) => Checksum(d, Regon9Weights) % 11 % 10 == d[8] - '0';

    private static bool AllZeros(string digits) => digits.All(c => c == '0');

    private static bool IsSeparator(char c) => c is ' ' or '-' or '.' or '\u00A0' or '\u202F';

    private static int Checksum(string digits, int[] weights)
    {
        var sum = 0;
        for (var i = 0; i < weights.Length; i++)
        {
            sum += (digits[i] - '0') * weights[i];
        }

        return sum;
    }

    private static DateOnly? BirthDate(string pesel)
    {
        var year = (pesel[0] - '0') * 10 + (pesel[1] - '0');
        var month = (pesel[2] - '0') * 10 + (pesel[3] - '0');
        var day = (pesel[4] - '0') * 10 + (pesel[5] - '0');
        var (century, realMonth) = month switch
        {
            > 80 and <= 92 => (1800, month - 80),
            > 0 and <= 12 => (1900, month),
            > 20 and <= 32 => (2000, month - 20),
            > 40 and <= 52 => (2100, month - 40),
            > 60 and <= 72 => (2200, month - 60),
            _ => (0, 0),
        };

        return century > 0 && day >= 1 && day <= DateTime.DaysInMonth(century + year, realMonth)
            ? new DateOnly(century + year, realMonth, day)
            : null;
    }
}
