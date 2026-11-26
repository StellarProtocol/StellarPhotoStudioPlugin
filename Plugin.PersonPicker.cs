using System;
using Stellar.Abstractions.Domain;
using Stellar.Abstractions.Services;
using Stellar.PhotoStudio.Posing;

namespace Stellar.PhotoStudio;

// The Person bar ‹ [pill dropdown] › (approved prototype "person picker", option A) — shared by Pose and Lights › Person
// light. Both sections get the same list from their own PersonPicker (Posing/PersonPicker.cs, which owns the ordering,
// the refresh rate and the trigger-vs-row trick); only the marker differs: a pose (Pose) or a key light / rim on
// (Lights). A pick goes through the controller, so the two sections always show the same person.
public sealed partial class Plugin
{
    private const int PersonListRows = 8;   // the rest scroll (prototype A)
    private PersonPicker? _posePicker, _lightsPicker;
    private PersonPickerText? _pickerText;

    private PersonPicker PosePicker => _posePicker ??= NewPersonPicker(id => _posingCtl.IsPosed(id));
    private PersonPicker LightsPicker => _lightsPicker ??= NewPersonPicker(id => _lights.StateOf(id) is { } s && (s.KeyOn || s.RimOn));

    /// <summary>‹ [pill dropdown: name · kind] › in a raised tile.</summary>
    private HudElement PersonBar(PersonPicker picker) => new BubbleElement(new RowElement(new HudElement[]
        {
            IconButton("‹", () => picker.Step(-1), surface: TileColor),
            new CellElement(PillDropdown(picker.Selected, picker.Options, picker.Pick) with { MaxVisibleRows = PersonListRows },
                Weight: 1f),
            IconButton("›", () => picker.Step(1), surface: TileColor),
        }, Gap: 8f))
    {
        FillColorFn = () => Fade(TileColor()), CornerRadius = TileRadius, PaddingX = 4f, PaddingY = 4f,
    };

    // Both the trigger caption and the list rows are TMP rich text, so a name such as "<b>x" would be read as a tag (or
    // break our own colour spans). Each "<" goes in its own <noparse> (the ChatTools ChatMarkup.EscapeForRich way), so even
    // a name containing "</noparse>" cannot close it early. Runs once per row text, never per refresh.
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
            _pickerText));
    }

    // The same controller path as ‹ › and click-select (the free camera then orbits them too).
    private void SelectPickedPerson(PickerRow row)
    {
        if (row.Info is { } info) _posingCtl.Select(info);
        else _posingCtl.Select(row.Id);
        _panelWin.MarkDirty();
    }

    /// <summary>The picker's strings: bold name, then a muted rich-text span "· kind · 12 m", then an accent "●" for a
    /// marked person. Kind words reuse pz.kind.*, the distance fc.unit.metres. Built per row on first read and cached
    /// by PersonPicker; <see cref="Style"/> changes on a language or theme switch.</summary>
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
                    loading = p.T("pz.loading"), metres = p.T("fc.unit.metres");
                ColorRgba muted = p.MutedColor(), accent = p.AccentColor();
                var t = _tokens;
                // Catalog strings compare by instance (a language switch swaps them) — no string compare per read.
                if (t is null || !ReferenceEquals(t.You, you) || !ReferenceEquals(t.Player, player) || !ReferenceEquals(t.Npc, npc)
                    || !ReferenceEquals(t.Loading, loading) || !ReferenceEquals(t.MetresFormat, metres) || t.Muted != muted
                    || t.Accent != accent)
                    _tokens = t = new Tokens(you, player, npc, loading, metres, muted, accent);
                return t;
            }
        }

        private Tokens Current => _tokens ?? (Tokens)Style;

        public string Caption(PickerRow row, bool loading)
        {
            var t = Current;
            if (row.Self) return loading ? t.You + " " + t.MutedOpen + "· " + t.Loading + "</color>" : t.You;
            return Name(row) + " " + t.MutedOpen + "· " + Kind(t, row) + (loading ? " · " + t.Loading : "") + "</color>";
        }

        public string Row(PickerRow row, bool marked)
        {
            var t = Current;
            var dot = marked ? " " + t.AccentOpen + "●</color>" : "";
            if (row.Self) return t.You + dot;
            var metres = row.Metres >= 0 ? " · " + _plugin._loc.TFormat("fc.unit.metres", row.Metres) : "";
            return Name(row) + " " + t.MutedOpen + "· " + Kind(t, row) + metres + "</color>" + dot;
        }

        private static string Name(PickerRow row) => row.Name.Length > 0 ? EscapePickerName(row.Name) : "—";

        private static string Kind(Tokens t, PickerRow row) => row.Kind == PersonKind.Npc ? t.Npc : t.Player;

        private sealed class Tokens
        {
            public readonly string You, Player, Npc, Loading, MetresFormat, MutedOpen, AccentOpen;
            public readonly ColorRgba Muted, Accent;

            public Tokens(string you, string player, string npc, string loading, string metres, ColorRgba muted, ColorRgba accent)
            {
                You = you; Player = player; Npc = npc; Loading = loading; MetresFormat = metres; Muted = muted; Accent = accent;
                MutedOpen = ColorTag(muted);
                AccentOpen = ColorTag(accent);
            }

            private static string ColorTag(ColorRgba c) => "<color=#" + Byte(c.R) + Byte(c.G) + Byte(c.B) + ">";

            private static string Byte(float v) =>
                ((int)MathF.Round(Math.Clamp(v, 0f, 1f) * 255f)).ToString("X2", System.Globalization.CultureInfo.InvariantCulture);
        }
    }
}
