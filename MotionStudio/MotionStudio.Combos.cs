using System;
using System.Collections.Generic;
using Stellar.Abstractions.Domain;
using Stellar.Abstractions.Services;
using Stellar.PhotoStudio.Vmd;

namespace Stellar.PhotoStudio;

// Motion Studio — every file picker is the framework ComboBoxElement in Pick mode (fw 2.36+, WindowBuilder-Patterns
// §ComboBoxElement; prototype §2 / §4): closed it is the house Pill (28 px), a click turns it into a search field with the
// list under it, typing filters, Enter picks the top match.
//
// Row lists ("snapshots") are SHARED per picker kind (every dancer card's Dance combo reads the same rows) and rebuilt only
// when _msListGen (any listing / scan / kind / theme / language change, MotionStudio.List.cs) or the selected song moved —
// and only when a list OPENS (ComboBoxElement reads Rows / Selected at open; OnPick indexes the snapshot it read).
// Order = the selected song's files first, then a group header + every other song's files ("this song first, then
// OTHER SONGS"). The header is a row too — ComboBoxElement (SDK 2.37) has no non-pickable group header, so it is a muted
// bold UPPERCASE label whose SearchKey can never match typed text (it hides as soon as you type) and whose pick is ignored.
// Row text: the file name (escaped: <noparse> when it holds a '<'), muted RightText = its length or its kind, a green
// ComboRow.Dot marks a song with a saved setup (a drawn circle — never a glyph, KB).
//
// Captions (polled every refresh) are cached per call site: "<muted prefix>  name", rebuilt only when the shown file or
// _msListGen changes. Bold applies to the WHOLE caption (fw known gap), so the muted "Dance" prefix is bold too.
internal sealed partial class MotionStudio
{
    private sealed class MsCombo
    {
        public readonly List<ComboRow> Rows = new();
        public readonly List<MpFile?> Files = new();   // per row: the file; null = the none / default / stand-still row
        public readonly List<bool> Header = new();     // per row: a group header (pick ignored)
        public int Gen = int.MinValue;
        public MsSong? Song;
    }

    private sealed class MsCap { public object? For; public int Gen = int.MinValue; public string Text = ""; }

    private readonly MsCombo _msDanceRows = new(), _msLayerRows = new(), _msMusicRows = new(), _msCamRows = new();
    private const string MsNeverMatches = "\u0001";   // a group header's SearchKey: nobody types U+0001

    private static string MsEsc(string s) => s.IndexOf('<') >= 0 ? "<noparse>" + s + "</noparse>" : s;

    private string MsMutedHex() => "<color=#" + Hex(_mpOptMuted) + ">";

    private void MsComboAdd(MsCombo c, string label, MpFile? f, string? right = null, string? search = null)
    {
        c.Rows.Add(new ComboRow(label) { RightText = right, SearchKey = search });
        c.Files.Add(f);
        c.Header.Add(false);
    }

    private void MsComboHeader(MsCombo c, string key)
    {
        c.Rows.Add(new ComboRow(MsMutedHex() + "<b>" + L(key).ToUpperInvariant() + "</b></color>") { SearchKey = MsNeverMatches });
        c.Files.Add(null);
        c.Header.Add(true);
    }

    // Rebuild `c` when stale: `first` rows, then the selected song's files passing `take`, then OTHER SONGS.
    private MsCombo MsComboRows(MsCombo c, Action<MsCombo>? first, Func<MpFile, bool> take, Func<MpFile, string?> right,
        bool kindOrder = false)
    {
        if (c.Gen == _msListGen && ReferenceEquals(c.Song, _msSong)) return c;
        c.Gen = _msListGen; c.Song = _msSong;
        c.Rows.Clear(); c.Files.Clear(); c.Header.Clear();
        first?.Invoke(c);
        // kindOrder (layer picker): face / lip files before dance files inside each group.
        bool header = false;
        for (int pass = 0; pass < 2; pass++)
        {
            bool mine = pass == 0;   // no song selected: every file is "other", without a header
            for (int k = 0; k < (kindOrder ? 2 : 1); k++)
                foreach (var f in _msAll)
                {
                    if ((f.Song == _msSong) != mine || !take(f)) continue;
                    if (kindOrder && (f.Kind == VmdKind.FaceLip) != (k == 0)) continue;
                    if (!mine && !header && _msSong != null && c.Rows.Count > 0) { MsComboHeader(c, "ms.combo.otherSongs"); header = true; }
                    MsComboAdd(c, MsEsc(f.Name), f, right(f), f.Name);
                }
        }
        return c;
    }

    private static int MsComboIndexOf(MsCombo c, MpFile? f)
    {
        for (int i = 0; i < c.Files.Count; i++) if (!c.Header[i] && ReferenceEquals(c.Files[i], f)) return i;
        return -1;
    }

    private static bool MsComboPick(MsCombo c, int i, out MpFile? f)
    {
        f = null;
        if (i < 0 || i >= c.Files.Count || c.Header[i]) return false;
        f = c.Files[i];
        return true;
    }

    // ── the four file lists ───────────────────────────────────────────────────────────────────────────────────────
    private bool MsIsDanceChoice(MpFile f) => !f.IsMusic && f.Kind != VmdKind.Camera && f.Kind != VmdKind.Music
                                               && f.Kind != VmdKind.FaceLip && _mpFiles.Contains(f);

    private MsCombo MsDanceCombo() => MsComboRows(_msDanceRows,
        c => MsComboAdd(c, L("ms.standStill"), null),
        MsIsDanceChoice, f => f.LenText.Length > 0 ? f.LenText : null);

    // Layers: "From the dance file" (= no layer) first, then face / lip files, then any .vmd (dances) — this song first.
    private MsCombo MsLayerCombo() => MsComboRows(_msLayerRows,
        c => MsComboAdd(c, L("ms.layer.fromDance"), null, L("ms.layer.default")),
        f => !f.IsMusic && f.Kind is VmdKind.FaceLip or VmdKind.Dance && _mpFiles.Contains(f),
        f => f.Kind == VmdKind.FaceLip ? L("ms.kind.faceLip") : L("ms.kind.dance"), kindOrder: true);

    private MsCombo MsMusicCombo() => MsComboRows(_msMusicRows,
        c => MsComboAdd(c, L("ms.music.none"), null), f => f.IsMusic, _ => null);

    private MsCombo MsCamCombo() => MsComboRows(_msCamRows, null, f => _mpCamFiles.Contains(f),
        f => f.LenText.Length > 0 ? f.LenText : null);

    // ── captions ──────────────────────────────────────────────────────────────────────────────────────────────────
    // "<muted>Dance</color>  <name>"; prefixKey null = the name alone. The cache keys on the name INSTANCE (a file keeps
    // its Name string) and _msListGen (theme / language).
    private string MsCaption(MsCap c, string? prefixKey, string name)
    {
        if (ReferenceEquals(c.For, name) && c.Gen == _msListGen) return c.Text;
        c.For = name; c.Gen = _msListGen;
        c.Text = prefixKey == null ? MsEsc(name) : MsMutedHex() + L(prefixKey) + "</color>  " + MsEsc(name);
        return c.Text;
    }

    // ── combo builders ────────────────────────────────────────────────────────────────────────────────────────────
    // A Pick ComboBox in house trim: search placeholder + "No matches" from the catalog. Put it in a weighted Cell to fill.
    private ComboBoxElement MsPicker(Func<IReadOnlyList<ComboRow>> rows, Func<string> caption, Func<int> selected,
        Action<int> pick, float width, Func<bool>? enabled = null, bool placeholder = false, int maxRows = 8) =>
        new(ComboBoxMode.Pick, rows, width)
        {
            Caption = caption, Selected = selected, OnPick = pick, Enabled = enabled,
            Placeholder = () => L("ms.combo.search"), EmptyText = () => L("ms.combo.noMatch"),
            CaptionIsPlaceholder = placeholder, MaxVisibleRows = maxRows,
        };

    // MUSIC: "None" + every .wav / .mp3 (this song first). Picks map back to the music list by path (MotionStudio.Music.cs).
    private readonly MsCap _msMusicCap = new();

    private HudElement MsMusicPicker(float width) => MsPicker(
        () => MsMusicCombo().Rows,
        () => MsCaption(_msMusicCap, null, _mpMusicIdx > 0 ? _mpMusicOptions[_mpMusicIdx] : L("ms.music.none")),
        () => MsComboIndexOf(MsMusicCombo(), _mpMusicIdx > 0 ? MsFileByPath(_mpMusicPath) : null),
        i =>
        {
            if (!MsComboPick(_msMusicRows, i, out var f)) return;
            int mi = f == null ? 0 : _mpMusicPaths.IndexOf(f.Path);
            if (mi >= 0) MpMusicPick(mi);
        }, width);

    // CAMERA: every camera file (this song first). The pick loads the track (MotionStudio.CameraPanel.cs).
    private readonly MsCap _msCamCap = new();

    private HudElement MsCamPicker(float width) => MsPicker(
        () => MsCamCombo().Rows,
        () => MsCaption(_msCamCap, null, _mpCamIdx >= 0 && _mpCamIdx < _mpCamFiles.Count ? _mpCamFiles[_mpCamIdx].Name : ""),
        () => MsComboIndexOf(MsCamCombo(), _mpCamIdx >= 0 && _mpCamIdx < _mpCamFiles.Count ? _mpCamFiles[_mpCamIdx] : null),
        i =>
        {
            if (!MsComboPick(_msCamRows, i, out var f) || f == null) return;
            int ci = MpCamIndexOfPath(f.Path);
            if (ci >= 0) MpCamPickIdx(ci);
        }, width);

    // A recessed, closed placeholder pill (no files of that kind): same 28 px look, muted caption, never opens.
    private static readonly IReadOnlyList<ComboRow> MsNoRows = Array.Empty<ComboRow>();

    private HudElement MsEmptyPicker(string key, float width) => MsPicker(() => MsNoRows, () => L(key), () => -1, _ => { },
        width, enabled: () => false, placeholder: true);
}
