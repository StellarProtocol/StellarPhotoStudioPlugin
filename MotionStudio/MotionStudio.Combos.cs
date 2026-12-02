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
// Order = the `first` rows (Stand still / From the dance file / None), then ONLY the selected song's files ("Loose files"
// = the files lying directly in the motions folder) — no other songs, no group headers (user decision 2026-12-01: a
// picker shows the song you're working on). A dancer / layer / music / camera whose file belongs to ANOTHER song (song
// changed after the pick, a saved setup) keeps it: the closed caption still names it, Selected is just -1 (not listed).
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
        public int Gen = int.MinValue;
        public MsSong? Song;
    }

    private sealed class MsCap { public object? For; public int Gen = int.MinValue; public string Text = ""; }

    private readonly MsCombo _msDanceRows = new(), _msLayerRows = new(), _msMusicRows = new(), _msCamRows = new();

    private static string MsEsc(string s) => s.IndexOf('<') >= 0 ? "<noparse>" + s + "</noparse>" : s;

    private string MsMutedHex() => "<color=#" + Hex(_mpOptMuted) + ">";

    private void MsComboAdd(MsCombo c, string label, MpFile? f, string? right = null, string? search = null)
    {
        c.Rows.Add(new ComboRow(label) { RightText = right, SearchKey = search });
        c.Files.Add(f);
    }

    // Rebuild `c` when stale: `first` rows, then the selected song's files passing `take` (no song = `first` rows only;
    // that only happens with no songs at all, so there are no files either).
    private MsCombo MsComboRows(MsCombo c, Action<MsCombo>? first, Func<MpFile, bool> take, Func<MpFile, string?> right,
        bool kindOrder = false)
    {
        if (c.Gen == _msListGen && ReferenceEquals(c.Song, _msSong)) return c;
        c.Gen = _msListGen; c.Song = _msSong;
        c.Rows.Clear(); c.Files.Clear();
        first?.Invoke(c);
        if (_msSong == null) return c;
        // kindOrder (layer picker): face / lip files before dance files.
        for (int k = 0; k < (kindOrder ? 2 : 1); k++)
            foreach (var f in _msAll)
            {
                if (f.Song != _msSong || !take(f)) continue;
                if (kindOrder && (f.Kind == VmdKind.FaceLip) != (k == 0)) continue;
                MsComboAdd(c, MsEsc(f.Name), f, right(f), f.Name);
            }
        return c;
    }

    private static int MsComboIndexOf(MsCombo c, MpFile? f)
    {
        for (int i = 0; i < c.Files.Count; i++) if (ReferenceEquals(c.Files[i], f)) return i;
        return -1;
    }

    private static bool MsComboPick(MsCombo c, int i, out MpFile? f)
    {
        f = null;
        if (i < 0 || i >= c.Files.Count) return false;
        f = c.Files[i];
        return true;
    }

    // ── the four file lists ───────────────────────────────────────────────────────────────────────────────────────
    private bool MsIsDanceChoice(MpFile f) => !f.IsMusic && f.Kind != VmdKind.Camera && f.Kind != VmdKind.Music
                                               && f.Kind != VmdKind.FaceLip && _mpFiles.Contains(f);

    private MsCombo MsDanceCombo() => MsComboRows(_msDanceRows,
        c => MsComboAdd(c, L("ms.standStill"), null),
        MsIsDanceChoice, f => f.LenText.Length > 0 ? f.LenText : null);

    // Layers: "From the dance file" (= no layer) first, then the song's face / lip files, then its other .vmd (dances).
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
    // Rows is read only when the list opens and OnPick closes it: both mark the list for the folder auto refresh, which
    // waits while one is open (MotionStudio.FolderWatch.cs).
    private ComboBoxElement MsPicker(Func<IReadOnlyList<ComboRow>> rows, Func<string> caption, Func<int> selected,
        Action<int> pick, float width, Func<bool>? enabled = null, bool placeholder = false, int maxRows = 8) =>
        new(ComboBoxMode.Pick, () => { MsComboOpened(); return rows(); }, width)
        {
            Caption = caption, Selected = selected, OnPick = i => { MsComboClosed(); pick(i); }, Enabled = enabled,
            Placeholder = () => L("ms.combo.search"), EmptyText = () => L("ms.combo.noMatch"),
            CaptionIsPlaceholder = placeholder, MaxVisibleRows = maxRows,
        };

    // MUSIC: "None" + the song's .wav / .mp3. Picks map back to the music list by path (MotionStudio.Music.cs).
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

    // CAMERA: the song's camera files. The pick loads the track (MotionStudio.CameraPanel.cs).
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
