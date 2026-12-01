using System.Text;

namespace DentalClinic.Modules.Patients.Identity;

/// <summary>
/// The documented name heuristic (docs/edhr/IDENTITY_AND_MIGRATION.md §3): exact ordinal equality after
/// <list type="number">
/// <item>Unicode canonical composition (NFC), so composed and decomposed hamza forms compare alike;</item>
/// <item>trimming and collapsing every run of white space to one space;</item>
/// <item>removing Arabic diacritics (harakat and Quranic marks) and tatweel;</item>
/// <item>folding alef variants (أ إ آ ٱ) to ا, alef maqsura (ى) to ي and ta marbuta (ة) to ه.</item>
/// </list>
/// Nothing else is folded (not letter case, not ؤ or ئ). It only chooses among records the SAME phone may already use;
/// it never identifies a person and the result is never stored as a name.
/// </summary>
internal static class PatientNameNormalizer
{
    public static string Normalize(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        var composed = name.Normalize(NormalizationForm.FormC);
        var result = new StringBuilder(composed.Length);
        var pendingSpace = false;
        foreach (var c in composed)
        {
            if (char.IsWhiteSpace(c))
            {
                pendingSpace = result.Length > 0;
                continue;
            }

            if (IsRemoved(c))
            {
                continue;
            }

            if (pendingSpace)
            {
                result.Append(' ');
                pendingSpace = false;
            }

            result.Append(c switch
            {
                'أ' or 'إ' or 'آ' or 'ٱ' => 'ا',
                'ى' => 'ي',
                'ة' => 'ه',
                _ => c,
            });
        }

        return result.ToString();
    }

    private static bool IsRemoved(char c) =>
        c == 'ـ' // tatweel
        || c is >= 'ً' and <= 'ٟ'
        || c == 'ٰ'
        || c is >= 'ؐ' and <= 'ؚ'
        || c is >= 'ۖ' and <= 'ۜ'
        || c is >= '۟' and <= 'ۤ'
        || c is 'ۧ' or 'ۨ'
        || c is >= '۪' and <= 'ۭ';
}
