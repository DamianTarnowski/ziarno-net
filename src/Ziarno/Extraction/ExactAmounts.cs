using System.Globalization;
using System.Numerics;

namespace Ziarno.Extraction;

// Adding decimals can round away a discrepancy before we subtract the total.
// Every decimal is an exact integer multiple of 10^-28, even when the scales differ.
internal static class ExactAmounts
{
    private static readonly BigInteger[] Factors = Enumerable.Range(0, 29)
        .Select(scale => BigInteger.Pow(10, 28 - scale)).ToArray();

    private static readonly BigInteger Limit = Units(decimal.MaxValue);

    internal static bool OutOfRange(BigInteger units) => BigInteger.Abs(units) > Limit;

    internal static BigInteger Units(decimal value)
    {
        Span<int> bits = stackalloc int[4];
        decimal.GetBits(value, bits);
        BigInteger coefficient = unchecked((uint)bits[2]);
        coefficient = (coefficient << 32) + unchecked((uint)bits[1]);
        coefficient = (coefficient << 32) + unchecked((uint)bits[0]);
        return (bits[3] < 0 ? -coefficient : coefficient) * Factors[value.Scale];
    }

    internal static string AmountText(decimal value) => AmountText(Units(value));

    // A sum can have more significant digits than decimal. Keep at least two decimal places.
    internal static string AmountText(BigInteger units)
    {
        var digits = BigInteger.Abs(units).ToString("D29", CultureInfo.InvariantCulture);
        int point = digits.Length - 28;
        int end = digits.Length;
        while (end > point + 2 && digits[end - 1] == '0')
        {
            end--;
        }

        return string.Concat(units.Sign < 0 ? "-" : "", digits.AsSpan(0, point), ".", digits.AsSpan(point, end - point));
    }
}
