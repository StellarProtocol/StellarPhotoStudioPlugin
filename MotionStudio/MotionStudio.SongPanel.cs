using System;
using System.Collections.Generic;
using Stellar.Abstractions.Domain;
using Stellar.Abstractions.Services;

namespace Stellar.PhotoStudio;

// Motion Studio — SONG panel (prototype §1 / §2 / §5d / §8). A song = one folder in the motions folder; files lying
// directly in it = "Loose files" (always last, under its own group header).
//   row 1  song ComboBox (fills) · "Use this song" (Primary, 118) · round "?" (help popover, text §5e)
//   row 2  kind tags: "N dances" · "N face / lip" · "camera" · "music" — or green "saved setup · N dancers" (§8c) in place of
//          the dances / face tags; muted "reading files…" while the scan runs. Empty folder (§5d): muted "Press Open folder
//          and unzip a dance pack into it." + Open folder.
//   row 3  right-aligned [Save setup (96) · Open folder]; Save setup → a green "Saved" pill with a check mark ~3 s (§8b)
//          + the header / footer sentence. Empty folder: row 3 is an empty strut, so the panel keeps its height.
// Song rows (ComboBox): the name, muted RightText = what it holds ("3 dances" / "camera" …), a green Dot = saved setup.
// Use this song → MsUseSong (MotionStudio.SongUse.cs) → the header goes green ~3 s with a sentence built from the
// structured MsUseResult (MsUseSentence), problems go to the footer in red.
internal sealed partial class MotionStudio
{
    private const float MsUseW = 118f, MsSaveW = 96f, MsOpenW = 110f, MsTagH = 18f;
    private const int MsHelpSongId = 1;   // help popover id (MotionStudio.FixesTip.cs)
    private static readonly ColorRgba MsTagPink = Rgb(0xe7a0d8), MsTagBlue = Rgb(0x9cc8ff);

    private readonly List<MsSong?> _msSongRowSongs = new();   // per song-combo row (null = the group header)
    private readonly List<ComboRow> _msSongRows = new();
    private int _msSongRowsGen = int.MinValue;
    private readonly MsCap _msSongCap = new();

    private bool MsHasSongs => _msSongs.Count > 0;

    // ── song combo ────────────────────────────────────────────────────────────────────────────────────────────────
    private IReadOnlyList<ComboRow> MsSongComboRows()
    {
        if (_msSongRowsGen == _msListGen) return _msSongRows;
        _msSongRowsGen = _msListGen;
        _msSongRows.Clear(); _msSongRowSongs.Clear();
        MsSong? loose = null;
        foreach (var s in _msSongs)
        {
            if (s.IsLoose) { loose = s; continue; }
            MsAddSongRow(s, MsEsc(s.Name), s.Name);
        }
        if (loose != null)
        {
            if (_msSongRows.Count > 0)
            {
                _msSongRows.Add(new ComboRow(MsMutedHex() + "<b>" + L("ms.song.looseGroup").ToUpperInvariant() + "</b></color>")
                    { SearchKey = MsNeverMatches });
                _msSongRowSongs.Add(null);
            }
            MsAddSongRow(loose, L("ms.song.looseRow"), L("ms.song.loose") + " " + L("ms.song.looseRow"));
        }
        return _msSongRows;
    }

    private void MsAddSongRow(MsSong s, string label, string search)
    {
        _msSongRows.Add(new ComboRow(label)
            { SearchKey = search, RightText = MsSongRight(MsSummary(s)), Dot = s.HasSetup ? StatusOn : null });
        _msSongRowSongs.Add(s);
    }

    // "3 dances" / "1 dance" / "camera" / "music" — the most telling thing the song holds.
    private string? MsSongRight(MsSongSummary m) =>
        m.Dances > 0 ? MsCountText("ms.tag.dance", "ms.tag.dances", m.Dances)
        : m.Faces > 0 ? LF("ms.tag.face", Inv(m.Faces))
        : m.Cameras > 0 ? L("ms.tag.camera") : m.Music > 0 ? L("ms.tag.music") : null;

    private string MsCountText(string oneKey, string manyKey, int n) => n == 1 ? LF(oneKey, Inv(n)) : LF(manyKey, Inv(n));

    private int MsSongSelected()
    {
        MsSongComboRows();
        return _msSong == null ? -1 : _msSongRowSongs.IndexOf(_msSong);
    }

    private void MsSongPick(int i)
    {
        if (i < 0 || i >= _msSongRowSongs.Count || _msSongRowSongs[i] is not { } s) return;   // header row: nothing
        MsSelectSong(s);
    }

    private string MsSongCaption() =>
        _msSong == null ? "" : MsCaption(_msSongCap, null, _msSong.IsLoose ? L("ms.song.loose") : _msSong.Name);

    // ── Use this song / Save setup ────────────────────────────────────────────────────────────────────────────────
    private void MsUseClicked()
    {
        var r = MsUseSong(_msSong);
        MsFlash(r.Error == MsUseError.None ? MsFlashKind.Loaded : MsFlashKind.UseProblem, use: r);
    }

    private void MsSaveClicked()
    {
        var s = _msSong;
        if (s == null) return;
        if (!MsSaveSetup()) { MsFlash(MsFlashKind.SaveFail); return; }
        MsFlash(MsFlashKind.Saved, s.IsLoose ? L("ms.song.loose") : s.Name, 1 + _mpCopyCount);
        _msSongRowsGen = int.MinValue;   // the combo's green "saved" dot
    }

    private bool MsSavedFlash => _msSong != null && MpNow - _msSavedAt < MsFlashSec && _msSavedAt > 0f;

    // "Loaded AiScream · You, Copy 1 and Copy 2 got a dance · face / lip added to all 3" — or the problem.
    private string MsUseSentence(MsUseResult r)
    {
        switch (r.Error)
        {
            case MsUseError.NoSong: return L("ms.use.err.noSong");
            case MsUseError.Scanning: return L("ms.use.err.scanning");
            case MsUseError.NothingToUse: return L("ms.use.err.nothing");
        }
        string song = r.IsLoose ? L("ms.song.loose") : r.Song;
        var sb = new System.Text.StringBuilder(LF("ms.use.loaded", song));
        int n = r.DanceSlots.Count;
        if (n == 0) sb.Append(" · ").Append(L("ms.use.noDance"));
        else if (n <= 3)
        {
            var names = new List<string>(n);
            foreach (int k in r.DanceSlots) names.Add(MpRowName(k));
            sb.Append(" · ").Append(LF("ms.use.gotDance", MsJoinNames(names)));
        }
        else sb.Append(" · ").Append(LF("ms.use.gotDanceN", Inv(n)));
        if (r.LayerOnAll && r.Positions > 1) sb.Append(" · ").Append(LF("ms.use.layerAll", Inv(r.Positions)));
        else if (r.LayeredSlots > 0) sb.Append(" · ").Append(LF("ms.use.layerSome", MsDancers(r.LayeredSlots)));
        if (r.CopiesShort > 0) sb.Append(" · ").Append(LF("ms.use.short", Inv(r.CopiesShort)));
        if (r.Missing.Count > 0) sb.Append(" · ").Append(LF("ms.use.missing", Inv(r.Missing.Count)));
        return sb.ToString();
    }

    // ── kind tags (row 2) ─────────────────────────────────────────────────────────────────────────────────────────
    // Cached per (song, list gen): the summary walks the song's files — cold, not per refresh.
    private MsSong? _msTagFor;
    private int _msTagGen = int.MinValue;
    private MsSongSummary _msTag;
    private string _msTagDances = "", _msTagFaces = "", _msTagSetup = "";

    private MsSongSummary MsTag()
    {
        if (ReferenceEquals(_msTagFor, _msSong) && _msTagGen == _msListGen) return _msTag;
        _msTagFor = _msSong; _msTagGen = _msListGen;
        _msTag = _msSong == null ? default : MsSummary(_msSong);
        _msTagDances = MsCountText("ms.tag.dance", "ms.tag.dances", _msTag.Dances);
        _msTagFaces = LF("ms.tag.face", Inv(_msTag.Faces));
        _msTagSetup = LF("ms.tag.setup", MsDancers(_msTag.SetupDancers));
        return _msTag;
    }

    // A small coloured tag (prototype .kind: bold 10, r7, 22 % wash of its colour). MaxWidth caps it; it hugs its label.
    private HudElement MsKindTag(Func<string> text, Func<ColorRgba> color, Func<bool> show, float maxW = 150f) =>
        new ConditionalElement(show, new BubbleElement(new RowElement(new HudElement[]
            {
                new SpacerElement(0f, MsTagH),
                new TextElement(text, Color: () => EnsureContrast(color(), Over(color() with { A = 0.2f }, PanelColor()), 3f),
                    NoWrap: true, FontSize: 10) { Bold = true, CenterCaps = true, Ellipsize = true },
            }, Gap: 0.01f, Justify: RowJustify.Center))
        {
            FillColorFn = () => Over(color() with { A = 0.2f }, PanelColor()), CornerRadius = RoundRadius(MsTagH),
            PaddingX = 6f, PaddingY = 0f, MaxWidth = maxW,
        });

    private HudElement MsTagsRow() => new RowElement(new HudElement[]
    {
        MsKindTag(() => L("ms.tag.reading"), MutedColor, () => MsTag().Scanning > 0),
        // The text Funcs refresh the cache too (a Conditional's When and its content may be polled in either order).
        MsKindTag(() => { MsTag(); return _msTagSetup; }, () => StatusOn, () => MsTag().HasSetup, 200f),
        MsKindTag(() => { MsTag(); return _msTagDances; }, () => Menu.MenuAccent, () => !MsTag().HasSetup && MsTag().Dances > 0),
        MsKindTag(() => { MsTag(); return _msTagFaces; }, () => MsTagPink, () => !MsTag().HasSetup && MsTag().Faces > 0),
        MsKindTag(() => L("ms.tag.camera"), () => MsTagBlue, () => MsTag().Cameras > 0),
        MsKindTag(() => L("ms.tag.music"), () => StatusOn, () => MsTag().Music > 0),
        new SpacerElement(0f, PillHeight),   // a 28 px control row like the others (fixed panel height); last, so no lead gap
    }, Gap: 6f);

    // ── layout ────────────────────────────────────────────────────────────────────────────────────────────────────
    private HudElement MsSongPanel()
    {
        const float useL = MsUseW - MpPillInset, saveL = MsSaveW - MpPillInset, openL = MsOpenW - MpPillInset;
        return SectionPanel(() => L("ms.song.cap"), () => L("ms.song.hint"),
            new RowElement(new HudElement[]
            {
                new CellElement(new ConditionalElement(() => MsHasSongs,
                    MsPicker(MsSongComboRows, MsSongCaption, MsSongSelected, MsSongPick, 160f, maxRows: 10),
                    MsEmptyPicker("ms.song.none", MsLeftInner - MsUseW - MpfHelpSize - 2f * 6f)), Weight: 1f),
                MpPillCell(PillOrRecessed(() => _msSong != null,
                    PrimaryButton(() => L("ms.song.use"), MsUseClicked, useL), () => L("ms.song.use"), PanelColor, useL), MsUseW),
                MpfHelpButton(MsHelpSongId, "ms.song.help.title", "ms.song.help.sub", "ms.song.help.body"),
            }, Gap: 6f),
            new ConditionalElement(() => MsHasSongs, MsTagsRow(),
                new RowElement(new HudElement[]
                {
                    new CellElement(new TextElement(() => L("ms.song.empty"), Color: () => MutedColor(), NoWrap: true)
                        { Ellipsize = true }, Weight: 1f),
                    MpPillCell(NeutralButton(() => L("ms.song.open"), () => MpOpenFolder(), openL), MsOpenW),
                }, Gap: 6f)),
            new ConditionalElement(() => MsHasSongs,
                new RowElement(new HudElement[]
                {
                    new SpacerElement(0f),   // flexible: the pills sit at the right edge
                    MpPillCell(new ConditionalElement(() => MsSavedFlash, MsSavedPill(saveL),
                        PillOrRecessed(() => _msSong is { Doc.ReadOnly: false },
                            NeutralButton(() => L("ms.song.save"), MsSaveClicked, saveL), () => L("ms.song.save"), PanelColor, saveL)),
                        MsSaveW),
                    MpPillCell(NeutralButton(() => L("ms.song.open"), () => MpOpenFolder(), openL), MsOpenW),
                }, Gap: 6f),
                new SpacerElement(0f, PillHeight)));
    }

    // §8b: green pill "[check] Saved" for ~3 s after Save setup (no click; same 96 px as Save setup).
    private HudElement MsSavedPill(float labelW) => new BubbleElement(new RowElement(new HudElement[]
        {
            new SpacerElement(PillPadX, PillStrutHeight),
            new CellElement(new RowElement(new HudElement[]
            {
                MsCheck(() => true),
                new TextElement(() => L("ms.song.saved"), Color: () => StatusOn, NoWrap: true, FontSize: 13)
                    { Bold = true, CenterCaps = true, Ellipsize = true },
            }, Gap: 2f, Justify: RowJustify.Center), Width: labelW),
            new SpacerElement(PillPadX, PillStrutHeight),
        }, Gap: 0.01f, Justify: RowJustify.Center))
    {
        FillColorFn = () => Over(StatusOn with { A = 0.22f }, PanelColor()),
        PaddingX = SelectablePadX, PaddingY = SelectablePadY, CornerRadius = RoundRadius(PillHeight),
    };
}
