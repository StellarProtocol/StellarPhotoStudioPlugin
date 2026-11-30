using System;
using System.Collections.Generic;
using Stellar.Abstractions.Domain;
using Stellar.Abstractions.Services;
using Stellar.PhotoStudio.Posing;

namespace Stellar.PhotoStudio;

// Hide › SPECIFIC PEOPLE (2.1.0, approved prototype "photostudio-hide-person"), right under PEOPLE:
//   [Hide these | Show only these]
//   [Pick someone to hide / keep ▾]   ← framework ComboBoxElement (Pick), muted prompt caption (fw 2.37 CaptionIsPlaceholder)
//   [name · kind      4 m  ✕] …        ← away = all grey, "away"; ✕ = the house remove-hover
//   "Nobody hidden." / "Everyone else is hidden: {n} people now."
// The framework's IPersonVisibility does the hiding (local only, cleared when the scene ends, a posed person shown again);
// SpecificPeople holds the two lists and follows the framework's own changes (Reconcile). The picker reuses the Lights /
// Pose person list (IPosing.NearbyPeople: you, then players and NPCs by distance) and its row texts. Distances refresh at
// 1 Hz, only while the Hide section is on screen and someone is listed. Nothing persists; closing Photo Studio clears it.
public sealed partial class Plugin
{
    private const float SpecificInnerW = 475f;          // the panel's inner width (see HideLabelW): the pill spans it
    private const float SpecificRowH = 28f;              // prototype .hrow
    private static readonly float[] SpecificSegW = { 216f, 216f };   // two equal halves of the 475 px track
    private static readonly VisibilityLayers ShowOnlyOverrides = VisibilityLayers.SelfCharacter |
        VisibilityLayerSets.PlayerGroups | VisibilityLayers.NonPlayers;   // the PEOPLE rows the list wins over

    private readonly SpecificPeople _specific = new();
    private readonly Dictionary<long, PersonInfo> _specificNearby = new();
    private readonly Dictionary<long, PickerRow> _specificPool = new();
    private readonly List<PickerRow> _specificPickRows = new();
    private readonly List<ComboRow> _specificPickCombo = new();
    private Action? _onPeopleChanged;
    private bool _specificSyncing;
    private long _specificRefreshedAt;
    private object? _specificStyle;
    private Cached<(int, string)>? _othersHiddenText;

    private bool SpecificShowOnly => _specific.Mode == SpecificMode.ShowOnly;

    private void StartSpecificPeople()
    {
        _onPeopleChanged = OnPeopleVisibilityChanged;
        _services.PersonVisibility.Changed += _onPeopleChanged;
    }

    private void StopSpecificPeople()
    {
        if (_onPeopleChanged is { } h) _services.PersonVisibility.Changed -= h;
        _onPeopleChanged = null;
        ClearSpecificPeople();
    }

    private HudElement SpecificPeoplePanel()
    {
        var rows = new HudElement[SpecificPeople.MaxListed + 4];
        rows[0] = Segmented(new[] { "ps.hide.mode.hide", "ps.hide.mode.only" }, SpecificSegW, () => (int)_specific.Mode,
            i => SetSpecificMode((SpecificMode)i));
        rows[1] = new ComboBoxElement(ComboBoxMode.Pick, SpecificPickRows, SpecificInnerW)
        {
            Caption = () => T(SpecificShowOnly ? "ps.hide.pickKeep" : "ps.hide.pickHide"), CaptionIsPlaceholder = true,
            Selected = static () => -1, OnPick = PickSpecific,
            Placeholder = Loc("pz.search"), EmptyText = Loc("pz.noMatch"), MaxVisibleRows = PersonListRows,
        };
        for (var i = 0; i < SpecificPeople.MaxListed; i++) rows[2 + i] = SpecificRow(i);
        rows[^2] = new ConditionalElement(() => !SpecificShowOnly && _specific.Current.Count == 0, NoteLine(Loc("ps.hide.nobody")));
        rows[^1] = new ConditionalElement(() => SpecificShowOnly, NoteLine(OthersHiddenText));
        var help = new HelpKeys("ps.hide.specific", "ps.help.hide.specific", SecHide);
        return SectionPanelWithTrailing("ps.hide.specific", null, new HudElement[] { HelpButton(help) }, rows);
    }

    // [name · kind (grey when away)] … [4 m / away] [✕]: a raised tile, the ✕ red on hover (house remove-hover).
    private HudElement SpecificRow(int i) => new ConditionalElement(() => i < _specific.Current.Count, ListTile(new RowElement(new HudElement[]
    {
        new SpacerElement(0f, SpecificRowH),
        new SpacerElement(4f, 1f),
        new CellElement(new TextElement(() => SpecificLabel(i), Color: () => SpecificAway(i) ? MutedColor() : TextColor(),
            NoWrap: true) { Ellipsize = true }, Weight: 1f),
        new TextElement(() => SpecificDistance(i), Color: () => MutedColor(), Align: TextAlign.Right, NoWrap: true, FontSize: CaptionFont),
        IconButton("✕", () => RemoveSpecific(i), IconButtonKind.Remove, surface: TileColor, size: ChipH),
        new SpacerElement(2f, 1f),
    }, Gap: 6f)));

    private SpecificPerson? SpecificAt(int i) => i < _specific.Current.Count ? _specific.Current[i] : null;

    private bool SpecificAway(int i) => SpecificAt(i) is { Self: false } p && !_specificNearby.ContainsKey(p.Id.Value);

    // Cached per person: rebuilt only on a language / theme change (the picker text style) — never per refresh.
    private string SpecificLabel(int i)
    {
        if (SpecificAt(i) is not { } p) return string.Empty;
        SyncSpecificStyle();
        if (p.Self) return p.Label ??= T("pz.you");
        var kind = T(p.Kind == PersonKind.Npc ? "pz.kind.npc" : "pz.kind.player");
        var name = p.Name.Length > 0 ? EscapePickerName(p.Name) : "—";
        if (SpecificAway(i)) return p.AwayLabel ??= name + " · " + kind;
        return p.Label ??= name + " " + MutedTag() + "· " + kind + "</color>";
    }

    private string SpecificDistance(int i)
    {
        if (SpecificAt(i) is not { Self: false } p) return string.Empty;
        if (!_specificNearby.TryGetValue(p.Id.Value, out var info)) return T("ps.hide.away");
        var m = info.Distance >= 0f ? (int)MathF.Round(info.Distance) : -1;
        if (m != p.MetresShown) { p.MetresShown = m; p.MetresText = m >= 0 ? _loc.TFormat("fc.unit.metres", m) : string.Empty; }
        return p.MetresText ?? string.Empty;
    }

    private string MutedTag()
    {
        var c = MutedColor();
        return "<color=#" + Hex(c.R) + Hex(c.G) + Hex(c.B) + ">";
        static string Hex(float v) => ((int)MathF.Round(Math.Clamp(v, 0f, 1f) * 255f)).ToString("X2", System.Globalization.CultureInfo.InvariantCulture);
    }

    private void SyncSpecificStyle()
    {
        _pickerText ??= new PersonPickerText(this);
        var style = _pickerText.Style;   // a new instance on a language / theme change
        if (ReferenceEquals(style, _specificStyle)) return;
        _specificStyle = style;
        foreach (var p in _specific.HideList) p.ClearTexts();
        foreach (var p in _specific.KeepList) p.ClearTexts();
        foreach (var r in _specificPool.Values) r.ClearTexts();
    }

    private string OthersHiddenText()
    {
        _othersHiddenText ??= new Cached<(int, string)>(k => _loc.TFormat("ps.hide.othersHidden", k.Item1));
        return _othersHiddenText.Get((_services.PersonVisibility.HiddenNow, T("ps.hide.othersHidden")));
    }

    // ── picker ────────────────────────────────────────────────────────────────────────────────────────────────────
    // Read once when the list opens: the same nearby list as Lights / Pose, minus who is already listed (and minus you in
    // Hide these — the Me switch covers you).
    private IReadOnlyList<ComboRow> SpecificPickRows()
    {
        SyncSpecificStyle();
        RefreshSpecificNearby();
        _specificPickRows.Clear();
        _specificPickCombo.Clear();
        var local = _services.CombatSnapshot.LocalEntityId;
        var selfSeen = false;
        foreach (var q in _specificNearby.Values) selfSeen |= q.Kind == PersonKind.Self || q.Id == local;
        if (SpecificShowOnly && !selfSeen) AddPickRow(local, "", PersonKind.Self, true, -1);
        foreach (var q in _specificOrder)
        {
            var self = q.Kind == PersonKind.Self || q.Id == local;
            AddPickRow(q.Id, q.Name, self ? PersonKind.Self : q.Kind, self, self ? -1 : (int)MathF.Round(q.Distance));
        }
        return _specificPickCombo;
    }

    private readonly List<PersonInfo> _specificOrder = new();

    private void AddPickRow(EntityId id, string name, PersonKind kind, bool self, int metres)
    {
        if (id.IsNone || !_specific.Offers(id, self)) return;
        if (!_specificPool.TryGetValue(id.Value, out var row)) _specificPool[id.Value] = row = new PickerRow();
        row.Set(id, name, kind, self, metres, null);
        _specificPickRows.Add(row);
        _specificPickCombo.Add(row.Combo ??= _pickerText!.Row(row, false));
    }

    private void PickSpecific(int index)
    {
        if (index < 0 || index >= _specificPickRows.Count) return;
        var row = _specificPickRows[index];
        if (_specific.Add(new SpecificPerson(row.Id, row.Name, row.Kind, row.Self))) SyncSpecificPeople();
    }

    private void RemoveSpecific(int i)
    {
        if (SpecificAt(i) is { } p && _specific.Remove(p.Id)) SyncSpecificPeople();
    }

    private void SetSpecificMode(SpecificMode mode)
    {
        var self = new SpecificPerson(_services.CombatSnapshot.LocalEntityId, "", PersonKind.Self, true);
        if (_specific.SetMode(mode, self)) SyncSpecificPeople();
    }

    // ── framework sync ───────────────────────────────────────────────────────────────────────────────────────────
    // Our lists → IPersonVisibility (a change only). Its Changed events during the push are ours: ignored, then the panel
    // redraws once.
    private void SyncSpecificPeople()
    {
        var pv = _services.PersonVisibility;
        _specificSyncing = true;
        try
        {
            foreach (var p in _specific.HideList) pv.SetHidden(p.Id, true);   // false (no event) when already hidden
            foreach (var id in pv.Hidden)                                     // a snapshot: replaced, never mutated
                if (!Listed(_specific.HideList, id)) pv.SetHidden(id, false);
            pv.SetShowOnly(SpecificShowOnly ? SpecificPeople.Ids(_specific.KeepList) : null);
        }
        finally { _specificSyncing = false; }
        _panelWin.MarkDirty();
    }

    // The framework changed it (someone posed, the scene ended, a count moved): follow it.
    private void OnPeopleVisibilityChanged()
    {
        if (_specificSyncing) return;
        var pv = _services.PersonVisibility;
        _specific.Reconcile(pv.Hidden, pv.ShowOnly, LookupSpecific);
        _panelWin.MarkDirty();
    }

    private SpecificPerson? LookupSpecific(EntityId id)
    {
        if (id == _services.CombatSnapshot.LocalEntityId) return new SpecificPerson(id, "", PersonKind.Self, true);
        return _specificNearby.TryGetValue(id.Value, out var q) ? new SpecificPerson(id, q.Name, q.Kind, false) : null;
    }

    /// <summary>Closing Photo Studio / Show all / unload: both lists cleared, everyone shown, Show only off.</summary>
    private void ClearSpecificPeople()
    {
        var pv = _services.PersonVisibility;
        if (!_specific.HoldsAny && pv.Hidden.Count == 0 && pv.ShowOnly is null) return;
        _specific.Clear();
        _specificSyncing = true;
        try { pv.ShowAll(); }
        finally { _specificSyncing = false; }
        _panelWin.MarkDirty();
    }

    /// <summary>1 Hz while the Hide section is on screen and someone is listed: the rows' distances and "away".</summary>
    private void TickSpecificPeople()
    {
        if (!_panelShown || _settings.Section != StudioSections.Hide || _specific.Current.Count == 0) return;
        if (Environment.TickCount64 - _specificRefreshedAt < PersonPicker.RefreshMs) return;
        RefreshSpecificNearby();
    }

    private void RefreshSpecificNearby()
    {
        _specificRefreshedAt = Environment.TickCount64;
        var people = _services.Posing.NearbyPeople(PosingController.PeopleRadius);   // allocates: ≤ 1 Hz, or a list open
        var before = _specificNearby.Count;
        _specificNearby.Clear();
        _specificOrder.Clear();
        foreach (var q in people)
        {
            _specificNearby[q.Id.Value] = q;
            _specificOrder.Add(q);
        }
        if (_specificNearby.Count != before) _panelWin.MarkDirty();
    }

    private bool PeopleRowDimmed(VisibilityLayers layer) => SpecificShowOnly && (layer & ShowOnlyOverrides) != 0;

    private static bool Listed(IReadOnlyList<SpecificPerson> list, EntityId id)
    {
        foreach (var p in list)
            if (p.Id == id) return true;
        return false;
    }
}
