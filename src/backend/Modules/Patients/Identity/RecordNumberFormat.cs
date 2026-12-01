using System.Globalization;

namespace DentalClinic.Modules.Patients.Identity;

/// <summary>
/// OD-PAT-01 record numbers: <c>P-</c>, the sequence padded to AT LEAST six digits (longer values are never truncated),
/// then one Damm check digit with no separator. The database function <c>patients.format_record_number</c> generates
/// them; this class pins the same table for validation and tests.
/// </summary>
internal static class RecordNumberFormat
{
    /// <summary>The standard order-10 Damm quasigroup, row-major. The database function embeds the same 100 digits.</summary>
    public const string DammTable =
        "0317598642" +
        "7092154863" +
        "4206871359" +
        "1750983426" +
        "6123045978" +
        "3674209581" +
        "5869720134" +
        "8945362017" +
        "9438617205" +
        "2581436790";

    public static int CheckDigit(string digits)
    {
        ArgumentException.ThrowIfNullOrEmpty(digits);
        var interim = 0;
        foreach (var c in digits)
        {
            if (!char.IsAsciiDigit(c))
            {
                throw new ArgumentException("Only ASCII digits are allowed.", nameof(digits));
            }

            interim = DammTable[(interim * 10) + (c - '0')] - '0';
        }

        return interim;
    }

    public static string Format(long sequence)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(sequence, 1);
        var digits = sequence.ToString(CultureInfo.InvariantCulture).PadLeft(6, '0');
        return $"P-{digits}{CheckDigit(digits)}";
    }
}
