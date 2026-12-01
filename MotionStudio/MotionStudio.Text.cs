using System;
using System.Globalization;

namespace Stellar.PhotoStudio;

// Motion Studio — localized text (Rule 10: every user-facing string is an `ms.*` key in Lang\*.json).
//
// Per-poll Funcs only call L(key) (a dictionary lookup, no allocation). Strings COMPOSED from catalog text (slot names,
// status lines, "N dancers", count-in captions) are cached and rebuilt only when _msLangGen changes — LanguageChanged
// bumps it (KB Stellar-Design-Language.md "Localized plugins: house-style kit with _loc"). Transient messages keep WHAT
// happened (an enum / counts / names), not the finished string, so a message still on screen follows a language switch.
//
// Log lines and probe output stay English (developer diagnostics, never shown in a window).
internal sealed partial class MotionStudio
{
    private int _msLangGen;   // bumped on every language switch; caches compare against it

    private string L(string key) => _loc.T(key);
    private string LF(string key, params object[] args) => _loc.TFormat(key, args);

    private static string Inv(int n) => n.ToString(CultureInfo.InvariantCulture);

    private void InitMsText() => _loc.LanguageChanged += OnMsLanguageChanged;
    private void DisposeMsText() { try { _loc.LanguageChanged -= OnMsLanguageChanged; } catch { } }

    private void OnMsLanguageChanged()
    {
        _msLangGen++;
        MpStatusDirty();
        MsRelocalizeErr();          // a red header line still up (MotionStudio.Play.cs)
        MpRebuildMotionOptions();   // "Stand still" + every combo row cache (_msListGen)
        _mpCountOptsBuilt = false;
    }

    // ── "You" / "Copy N" (row labels, header / footer sentences) ─────────────────────────────────────────────────
    private readonly string[] _msSlotNames = new string[MpSlots];
    private int _msSlotNamesGen = -1;

    private string MpSlotName(int slot)
    {
        if (_msSlotNamesGen != _msLangGen)
        {
            _msSlotNamesGen = _msLangGen;
            _msSlotNames[0] = L("ms.you");
            for (int i = 1; i < _msSlotNames.Length; i++) _msSlotNames[i] = LF("ms.copyN", Inv(i));
        }
        return slot >= 0 && slot < _msSlotNames.Length ? _msSlotNames[slot] : "?";
    }

    // "1 dancer" / "N dancers" — two keys so every language can pick its own wording.
    private string MsDancers(int n) => n == 1 ? LF("ms.n.dancer", Inv(n)) : LF("ms.n.dancers", Inv(n));

    // "You, Copy 1 and Copy 2" (≤ 3 names) — localized separators.
    private string MsJoinNames(System.Collections.Generic.IReadOnlyList<string> names)
    {
        if (names.Count == 0) return "";
        if (names.Count == 1) return names[0];
        var sb = new System.Text.StringBuilder(names[0]);
        for (int i = 1; i < names.Count - 1; i++) sb.Append(L("ms.list.sep")).Append(names[i]);
        sb.Append(L("ms.list.and")).Append(names[names.Count - 1]);
        return sb.ToString();
    }
}
