using System;
using System.Collections.Generic;
using Stellar.Abstractions.Domain;
using Stellar.Abstractions.Services;
using Stellar.PhotoStudio.Posing;

namespace Stellar.PhotoStudio;

// The Person bar ‹ [search list] › (approved prototypes "person picker" option A + "fw-combobox" mode 1) — shared by Pose
// and Lights › Person light. Both sections get the same list from their own PersonPicker (Posing/PersonPicker.cs, which
// owns the ordering, the refresh rate and the open-list snapshot); only the dot differs: a pose (Pose) or a key light /
// rim on (Lights). A pick goes through the controller, so the two sections always show the same person.
public sealed partial class Plugin
{
    private const int PersonListRows = 8;   // the rest scroll (prototype A)
    // The combo's minimum width: the Weight cell stretches it over the whole space between ‹ › (fw 2.36 combo.2+, like
    // the Pill dropdown), and its list follows the rendered pill width (no ListWidth).
    private const float PersonComboMinW = 160f;
    private PersonPicker? _posePicker, _lightsPicker;
    private PersonPickerText? _pickerText;

    private PersonPicker PosePicker => _posePicker ??= NewPersonPicker(id => _posingCtl.IsPosed(id));
    private PersonPicker LightsPicker => _lightsPicker ??= NewPersonPicker(id => _lights.StateOf(id) is { } s && (s.KeyOn || s.RimOn));

    /// <summary>‹ [combo box: name · kind] › (+ <paramref name="trailing"/>, the Pose section's "+ Summon" pill) in a raised
    /// tile.</summary>
    private HudElement PersonBar(PersonPicker picker, HudElement? trailing = null)
    {
        var items = new List<HudElement>(4)
        {
            IconButton("‹", () => picker.Step(-1), surface: TileColor),
            new CellElement(new ComboBoxElement(ComboBoxMode.Pick, picker.Rows, PersonComboMinW)
            {
                Caption = picker.Caption, Selected = picker.Selected, OnPick = picker.Pick,
                Placeholder = Loc("pz.search"), EmptyText = Loc("pz.noMatch"), MaxVisibleRows = PersonListRows,
            }, Weight: 1f),
            IconButton("›", () => picker.Step(1), surface: TileColor),
        };
        if (trailing != null) items.Add(trailing);
        return new BubbleElement(new RowElement(items.ToArray(), Gap: 8f))
        {
            FillColorFn = () => Fade(TileColor()), CornerRadius = TileRadius, PaddingX = 4f, PaddingY = 4f,
        };
    }

    // The caption and the row labels are TMP rich text, so a name such as "<b>x" would be read as a tag (or break our own
    // colour spans). Each "<" goes in its own <noparse> (the ChatTools ChatMarkup.EscapeForRich way), so even a name
    // containing "</noparse>" cannot close it early. Runs once per row text, never per refresh. The search key is the
    // plain name, so the escape never shows up in what the user types against.
    internal static string EscapePickerName(string name) =>
        name.IndexOf('<') < 0 ? name : name.Replace("<", "<noparse><</noparse>");

    private PersonPicker NewPersonPicker(Func<EntityId, bool> marked)
    {
        _pickerText ??= new PersonPickerText(this);
        return new PersonPicker(new PersonPickerPorts(
            _services.Posing.NearbyPeople,
            () => _services.CombatSnapshot.LocalEntityId,
            () => _posingCtl.Subject,
            () => _posingCtl.Person,
            SubjectName,
            () => _posingCtl.Loading,
            SelectPickedPerson,
            marked,
            static () => Environment.TickCount64,
            _pickerText,
            () => _services.Summons.Summoned,     // fw 2.38 — the people summoned here (Plugin.Summon.cs)
            SummonName));                         // "Qeno #2" while a player is summoned twice (cached per summon)
    }

    // The same controller path as ‹ › and click-select (the free camera then orbits them too).
    private void SelectPickedPerson(PickerRow row)
    {
        if (row.Info is { } info) _posingCtl.Select(info);
        else _posingCtl.Select(row.Id);
        _panelWin.MarkDirty();
    }

    /// <summary>The picker's texts: the name, then a muted rich-text span "· kind"; a list row adds "12 m" on the right
    /// and the accent dot for a marked person. Kind words reuse pz.kind.*, the distance fc.unit.metres. Built per row on
    /// first read and cached by PersonPicker; <see cref="Style"/> changes on a language or theme switch.</summary>
    private sealed class PersonPickerText : IPersonPickerText
    {
        private readonly Plugin _plugin;
        private Tokens? _tokens;

        public PersonPickerText(Plugin plugin) => _plugin = plugin;

        public object Style
        {
            get
            {
                var p = _plugin;
                string you = p.T("pz.you"), player = p.T("pz.kind.player"), npc = p.T("pz.kind.npc"),
                    loading = p.T("pz.loading"), metres = p.T("fc.unit.metres"), summoned = p.T("pz.kind.summoned");
                ColorRgba muted = p.MutedColor(), accent = p.AccentColor();
                var t = _tokens;
                // Catalog strings compare by instance (a language switch swaps them) — no string compare per read.
                if (t is null || !ReferenceEquals(t.You, you) || !ReferenceEquals(t.Player, player) || !ReferenceEquals(t.Npc, npc)
                    || !ReferenceEquals(t.Loading, loading) || !ReferenceEquals(t.MetresFormat, metres)
                    || !ReferenceEquals(t.SummonedWord, summoned) || t.Muted != muted || t.Accent != accent)
                    _tokens = t = new Tokens(you, player, npc, loading, metres, summoned, muted, accent);
                return t;
            }
        }

        private Tokens Current => _tokens ?? (Tokens)Style;

        public string Caption(PickerRow row, bool loading)
        {
            var t = Current;
            if (row.Self) return loading ? t.You + " " + t.MutedOpen + "· " + t.Loading + "</color>" : t.You;
            return Label(t, row, loading ? " · " + t.Loading : "");
        }

        public ComboRow Row(PickerRow row, bool marked)
        {
            var t = Current;
            // A summoned row (approved prototype ps-summon-player.html, fw 2.38 ComboRow extras): 20 px portrait, the name
            // and a SUMMONED chip. No ✕ (user decision 2026-12-02 "same rule"): a summon is removed like a nearby copy, by
            // the Pose section's Remove copy — one way to remove. Built once per row and cached by PersonPicker, so the
            // picture delegate is allocated once per summon, not per list open. The picture wins over the dot in the
            // framework, so a posed summon shows no dot (the selected-row wash still marks the pick).
            if (row.Kind == PersonKind.Summoned && row.Summon is ISummoned s)
                return new ComboRow(Name(row))
                {
                    SearchKey = row.Name,
                    Picture = s.Portrait,
                    // Listed only once Ready, but the portrait may still be downloading then: pulse while it reads null.
                    PictureLoading = true,
                    PictureSize = 20,
                    Tag = t.SummonedTag, TagColor = SummonTagColor,
                };
            return new ComboRow(row.Self ? t.You : Label(t, row, ""))
            {
                SearchKey = row.Self ? t.You : row.Name,
                RightText = row.Metres >= 0 ? _plugin._loc.TFormat("fc.unit.metres", row.Metres) : null,
                Dot = marked ? t.Accent : null,
            };
        }

        // The prototype's info-blue chip (#9CC8FF — Motion Studio's info tag); the plugin has no theme token for it.
        private static readonly ColorRgba SummonTagColor = new(0x9c / 255f, 0xc8 / 255f, 1f);

        private static string Name(PickerRow row) => row.Name.Length > 0 ? EscapePickerName(row.Name) : "—";

        // name + a muted "· kind" (a summon in the closed pill: "· summoned" — the chip is a list-row element only).
        private static string Label(Tokens t, PickerRow row, string tail) =>
            Name(row) + " " + t.MutedOpen + "· "
            + (row.Kind switch { PersonKind.Summoned => t.SummonedWord, PersonKind.Npc => t.Npc, _ => t.Player })
            + tail + "</color>";

        private sealed class Tokens
        {
            public readonly string You, Player, Npc, Loading, MetresFormat, SummonedWord, SummonedTag, MutedOpen;
            public readonly ColorRgba Muted, Accent;

            public Tokens(string you, string player, string npc, string loading, string metres, string summoned, ColorRgba muted,
                ColorRgba accent)
            {
                You = you; Player = player; Npc = npc; Loading = loading; MetresFormat = metres; Muted = muted; Accent = accent;
                SummonedWord = summoned;
                // The ComboRow chip text (plain — the framework draws it bold in the tag colour). Upper-cased once per
                // language (a no-op for th / ja / ko).
                SummonedTag = summoned.ToUpperInvariant();
                MutedOpen = ColorTag(muted);
            }

            private static string ColorTag(ColorRgba c) => "<color=#" + Byte(c.R) + Byte(c.G) + Byte(c.B) + ">";

            private static string Byte(float v) =>
                ((int)MathF.Round(Math.Clamp(v, 0f, 1f) * 255f)).ToString("X2", System.Globalization.CultureInfo.InvariantCulture);
        }
    }
}
