namespace Stellar.PhotoStudio;

// The framework's UID rule for ISummons.Search (fw 2.38.0 SummonService.IsUid, internal there): the trimmed text is 1–15
// digits and above 0 (15 digits are always below 2^53). A UID is looked up directly and neither waits for nor starts the
// game's friend-search cooldown (Framework-Summon-Service.md "UID search"), so the Summon player / Clone player windows let
// a UID through while the name cooldown runs. Allocation-free (no Trim / Parse); callers cache it per text change.
internal static class SummonQuery
{
    public static bool IsUid(string? text)
    {
        if (text == null) return false;
        int a = 0, b = text.Length - 1;
        while (a <= b && char.IsWhiteSpace(text[a])) a++;
        while (b >= a && char.IsWhiteSpace(text[b])) b--;
        int n = b - a + 1;
        if (n is 0 or > 15) return false;
        bool nonZero = false;
        for (int i = a; i <= b; i++)
        {
            char c = text[i];
            if (c is < '0' or > '9') return false;
            if (c != '0') nonZero = true;
        }
        return nonZero;
    }
}
