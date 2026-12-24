using System.Globalization;
using System.Numerics;

namespace Ziarno.Polish;

/// <summary>
/// Polish noun forms after a numeral: 1 termin; 2–4 terminy (but 12–14 terminów); 0, 5–21, 25… terminów; 22–24 terminy. Fractions take the
/// genitive singular, which is a separate form for masculine nouns ("1,5 godziny", but "2,5 kilograma").
/// </summary>
public static class PolishPlural
{
    /// <summary>Form of the noun for an integer (without the number).</summary>
    public static string Form(long count, string one, string few, string many)
    {
        if (count is 1 or -1)
        {
            return one;
        }

        var lastTwo = Math.Abs(count % 100);
        var last = lastTwo % 10;
        return last is >= 2 and <= 4 && lastTwo is < 12 or > 14 ? few : many;
    }

    /// <summary>Number with the noun: "1 termin", "3 terminy", "12 terminów".</summary>
    public static string Format(long count, string one, string few, string many) =>
        count.ToString(CultureInfo.InvariantCulture) + " " + Form(count, one, few, many);

    /// <summary>
    /// Number with the noun, also for fractions: integers as in <see cref="Format(long, string, string, string)"/>, a fraction takes
    /// <paramref name="fraction"/> (genitive singular: "godziny", "kilograma"), with a decimal comma. A fraction is rounded to two decimal
    /// places, or to as many as it needs to stay a fraction (0.001 is "0,001 kilograma", not "0 kilograma").
    /// </summary>
    public static string Format(decimal count, string one, string few, string many, string fraction)
    {
        if (decimal.IsInteger(count))
        {
            // The form depends on the last two digits; an amount above 100 is never the singular.
            var form = Math.Abs(count) < 100m ? (long)count : 100 + Math.Abs((long)(count % 100m));
            return new BigInteger(count).ToString(CultureInfo.InvariantCulture) + " " + Form(form, one, few, many);
        }

        var places = 2;
        while (decimal.IsInteger(Math.Round(count, places, MidpointRounding.AwayFromZero)))
        {
            places++;
        }

        // Without the pl-PL culture: an application with InvariantGlobalization does not have it and would get an exception.
        return Math.Round(count, places, MidpointRounding.AwayFromZero).ToString("0.############################", CultureInfo.InvariantCulture)
            .Replace('.', ',') + " " + fraction;
    }
}
