using System;
using System.Collections.Generic;
using Stellar.Abstractions.Domain;
using Stellar.Abstractions.Services;
using Stellar.PhotoStudio.Posing;

namespace Stellar.PhotoStudio;

// Pose section (NEW in 2.0.0 — the 1.x Camera › Person fold; posing spec 2026-10-02 § 3, approved prototype "Pose"):
// PERSON ‹ [person list] ›, POSE (picker + pause/play + restart, the search / ★ favourites list, Moment), EXPRESSION (‹ [search
// list] › + Hold), HEAD AND EYES (Default | Lens | Free + Lock; the aim pad in Free) and ROTATE + [Reset this person | Remove copy]. Posing works
// with the free camera off (scene-stays spec § 5); only being out of the world turns it off. The pose list is
// Plugin.Emotes.cs. Every control is a lambda read when it fires.
public sealed partial class Plugin
{
    private const string SecPose = "ps.sec.pose";
    private const float AimGridSize = 112f;
    private static readonly ChipStyle HoldChip = new("pz.hold", "pz.hold", 72f);
    private static readonly ChipStyle LockChip = new("ps.kit.locked", "pz.lock", 72f);
    private static readonly LookMode[] LookModes = { LookMode.Default, LookMode.Lens, LookMode.Free };
    private static readonly float[] LookSegW = { 72f, 44f, 44f };
    private static readonly float[] AimStepSegW = { 48f, 56f, 56f };
    // Narrower than the person combo's minimum: this row also holds Hold and ?. The cell still stretches it.
    private const float ExpressionComboMinW = 100f;
    // Reset this person | Remove copy: one label box for both halves (equal split, KB "fused pills"), wide enough for the
    // longest locale (fil "I-reset ang taong ito" ≈ 150 px bold 13); 2 × 184 + 8 fits the section column.
    private const float PersonResetLabelW = 160f;
    // The Moment readout also shows "frame 1234" for a pose file ("フレーム 1234" is the widest locale).
    private const float MomentValueW = 92f;
    private readonly ExpressionRows _expressionRows = new();
    private bool _poseListOpen;

    private HudElement BuildPoseSection() => new ConditionalElement(() => _services.Posing.IsAvailable,
        SectionColumn(PersonPanel(), PosePanel(), ExpressionPanel(), HeadEyesPanel(), RotatePanel()),
        SectionPanel("pz.group.person", null, new HudElement[] { NoteLine(Loc("pz.off")) }));

    private HudElement PersonPanel() => SectionPanel("pz.group.person", null, new HudElement[]
    {
        // + Summon (fw 2.38, approved prototype ps-summon-player.html): a player who is not nearby → Plugin.Summon.cs.
        PersonBar(PosePicker, Pill(PillKind.Neutral, "pz.sum.open", OpenSummonWindow, surface: TileColor)),   // Plugin.PersonPicker.cs
        // Click-to-select needs the free camera's picker; off the camera the hint points at ‹ › instead.
        NoteLine(() => T(_freeCam.Active ? "pz.hint.select" : "pz.hint.selectOff")),
        new ConditionalElement(() => _posingCtl.IsCopy, NoteLine(Loc("pz.note.copy"), AccentColor)),
        // A summon gets the same kind of note: only you see them, Remove copy sends them away (the one way to remove — the
        // person list has no ✕).
        new ConditionalElement(() => SummonIds.IsSummon(_posingCtl.Subject), NoteLine(Loc("pz.note.summon"), AccentColor)),
        new ConditionalElement(() => _posingCtl.Failed, NoteLine(Loc("pz.failed"))),
        new ConditionalElement(() => _posingCtl.Full, NoteLine(Loc("pz.full"))),   // controller Q8
    });

    private bool PoseEnabled() => _posingCtl.Available && !_posingCtl.Loading && !_posingCtl.Failed && !_posingCtl.Full;
    private bool HasPose() => (_posingCtl.State.Action is not null || _posingCtl.State.Mmd is not null) && PoseEnabled();

    // [Game | MMD files] [?] (approved prototype ps-mmd-pose.html) · picker pill + ❚❚/▶ + ↺ · the list of the chosen source ·
    // Moment · (MMD files) Open folder / Refresh. The shared controls follow what the person wears: a game pose or a pose
    // file (Plugin.MmdPoseList.cs routes them; a held pose file has no Moment / play).
    private HudElement PosePanel() => SectionPanel("fc.group.pose", null, new HudElement[]
    {
        PoseSourceRow(),   // Plugin.MmdPoseList.cs
        new RowElement(new HudElement[]
        {
            new CellElement(PickerPill(PoseLabel, () => _poseListOpen && PoseEnabled(), TogglePoseList, PoseEnabled), Weight: 1f),
            new ConditionalElement(() => _posingCtl.State.Playing,
                IconImageButton("pause", PoseTogglePlay, enabled: PoseCanPlay),
                IconImageButton("play", PoseTogglePlay, enabled: PoseCanPlay)),
            // Off for a detected pose you have not unlocked, and for a held pose file.
            IconImageButton("reset", PoseRestart, enabled: PoseCanRestart),
        }, Gap: RowGap),
        new ConditionalElement(() => _mmdSettings.MmdSource && MmdBlockWhy().Length > 0, NoteLine(MmdBlockWhy)),
        new ConditionalElement(() => _poseListOpen && PoseEnabled(),
            new ConditionalElement(() => _mmdSettings.MmdSource, MmdPoseList(), PoseList())),   // Plugin.MmdPoseList.cs / Plugin.Emotes.cs
        SettingSlider("pz.moment", KitSlider(PoseMomentGet, PoseMomentSet, 0f, 1f, PoseCanPlay), PoseMomentText(),
            () => PoseMomentSet(0f), new SliderOpts(new HelpKeys("pz.moment", "pz.help.moment", SecPose, "fc.group.pose"),
                ValueW: MomentValueW)),
        new ConditionalElement(() => _mmdSettings.MmdSource, MmdFolderRow()),
        // "Press Space…" names the free camera's key; off the camera the Scene panel's Freeze button is the way.
        new ConditionalElement(() => _posingCtl.ShowClothHint && !SceneFrozen && _freeCam.Active, NoteLine(Loc("pz.hint.cloth"))),
    });

    private string PoseLabel() => _posingCtl.State.Mmd?.Name ?? _posingCtl.State.Action?.Name ?? T("pz.pose.pick");

    private HudElement ExpressionPanel() => SectionPanel("pz.sub.expression", null, new HudElement[]
    {
        new RowElement(new HudElement[]
        {
            IconButton("‹", () => _posingCtl.CycleExpression(-1), enabled: PoseEnabled),
            // The searchable list (approved prototype "photostudio-expression-picker"; the person picker's Pick-mode combo,
            // Plugin.PersonPicker.cs): row 0 = None, row i = expression i − 1, so a pick goes the ‹ › way.
            new CellElement(new ComboBoxElement(ComboBoxMode.Pick, ExpressionComboRows, ExpressionComboMinW)
            {
                // Rich text like the rows; the escape allocates nothing unless a name holds "<".
                Caption = () => EscapePickerName(ExpressionLabel()), Selected = () => _posingCtl.State.ExpressionIndex + 1,
                OnPick = i => _posingCtl.SelectExpression(i - 1), Enabled = PoseEnabled,
                Placeholder = Loc("pz.searchExpr"), EmptyText = Loc("pz.noMatch"), MaxVisibleRows = PersonListRows,
            }, Weight: 1f),
            IconButton("›", () => _posingCtl.CycleExpression(1), enabled: PoseEnabled),
            Chip(() => _posingCtl.State.Hold, _ => _posingCtl.ToggleHold(), HoldChip, PoseEnabled),
            HelpButton(new HelpKeys("pz.sub.expression", "pz.help.expression", SecPose)),
        }, Gap: RowGap),
    });

    // Read once per open; cached anyway (Posing/ExpressionRows.cs) so an open allocates nothing while nothing changed.
    private IReadOnlyList<ComboRow> ExpressionComboRows() => _expressionRows.Get(_posingCtl.Expressions, T("pz.expression.none"));

    private string ExpressionLabel() =>_posingCtl.ExpressionName is { Length: > 0 } name ? name : T("pz.expression.none");

    private HudElement HeadEyesPanel() => SectionPanel("ps.pose.headEyes", null, new HudElement[]
    {
        LookRow(LookPart.Head, "pz.sub.head", "pz.help.head"),
        new ConditionalElement(() => _posingCtl.State.Mode(LookPart.Head) == LookMode.Free, AimPad(LookPart.Head)),
        LookRow(LookPart.Eyes, "pz.sub.eyes", "pz.help.eyes"),
        new ConditionalElement(() => _posingCtl.State.Mode(LookPart.Eyes) == LookMode.Free, AimPad(LookPart.Eyes)),
    });

    /// <summary>[Head] [Default | Lens | Free] … [Lock] [?].</summary>
    private HudElement LookRow(LookPart part, string labelKey, string helpKey) => new RowElement(new HudElement[]
    {
        new SpacerElement(0f, PillH),
        RowLabel(labelKey, PoseEnabled, RowLabelW),
        Segmented(new[] { "pz.look.default", "pz.look.lens", "pz.look.free" }, LookSegW,
            () => Array.IndexOf(LookModes, _posingCtl.State.Mode(part)), i => _posingCtl.SetLook(part, LookModes[i]), PoseEnabled),
        new CellElement(new SpacerElement(0f, 1f), Weight: 1f),
        Chip(() => _posingCtl.State.Locked(part), _ => _posingCtl.ToggleLock(part), LockChip, PoseEnabled),
        HelpButton(new HelpKeys(labelKey, helpKey, SecPose, "ps.pose.headEyes")),
    }, Gap: RowGap);

    // Drag the dot on the grid (player request 2026-10-05: "rect area … drag and drop point"), or nudge with the arrows by
    // the chosen step; both write the same aim (PosingController.SetAim), so the dot follows the arrows and the readout.
    private HudElement AimPad(LookPart part) => new ColumnElement(new HudElement[]
    {
        new RowElement(new HudElement[]
        {
            new XYPadElement(() => (_posingCtl.State.AimX(part), _posingCtl.State.AimY(part)),
                (x, y) => _posingCtl.SetAim(part, x, y), Enabled: PoseEnabled) { Size = AimGridSize },
            new ColumnElement(new HudElement[]
            {
                PadRow(AimButton(part, "▲", 0, 1)),
                PadRow(AimButton(part, "◀", -1, 0), AimButton(part, "●", 0, 0), AimButton(part, "▶", 1, 0)),
                PadRow(AimButton(part, "▼", 0, -1)),
                new RowElement(new HudElement[] { new TextElement(AimReadout(part), Color: () => MutedColor(), NoWrap: true) },
                    Gap: 0.01f, Justify: RowJustify.Center),
            }, Gap: 2f),
        }, Gap: 12f, Justify: RowJustify.Center),
        // Step: Fine · Normal · Coarse (shared by Head and Eyes, remembered as pose.aimStep).
        SettingRow("pz.aim.step", Segmented(new[] { "pz.aim.fine", "pz.aim.normal", "pz.aim.coarse" }, AimStepSegW,
            () => _settings.AimStepIndex, i => _settings.SetAimStepIndex(i), PoseEnabled), enabled: PoseEnabled),
    }, Gap: 6f);

    private Func<string> AimReadout(LookPart part)
    {
        var cache = new Cached<(float, float, string)>(k => _loc.TFormat("pz.aim.readout", AimSigned(k.Item1), AimSigned(k.Item2)));
        return () => cache.Get((_posingCtl.State.AimX(part), _posingCtl.State.AimY(part), T("pz.aim.readout")));
    }

    private static string AimSigned(float v) => (v >= 0.005f ? "+" : v <= -0.005f ? "−" : "") + F(Math.Abs(v), "0.00");

    private static HudElement PadRow(params HudElement[] buttons) => new RowElement(buttons, Gap: 2f, Justify: RowJustify.Center);

    private HudElement AimButton(LookPart part, string glyph, int dx, int dy) => IconButton(glyph,
        () => _posingCtl.Aim(part, dx, dy, PosingController.AimSteps[_settings.AimStepIndex]), enabled: PoseEnabled);

    private HudElement RotatePanel() => SectionPanel("pz.rotate", null, new HudElement[]
    {
        SettingSlider("pz.rotate",
            KitSlider(() => _posingCtl.State.Yaw, v => _posingCtl.SetYaw(v), -PosingController.MaxYaw, PosingController.MaxYaw, PoseEnabled),
            ValueText(() => _posingCtl.State.Yaw, v => _loc.TFormat("pz.unit.degrees", (v >= 0.5f ? "+" : "") + F(v, "0")), "pz.unit.degrees"),
            () => _posingCtl.SetYaw(0f), new SliderOpts(new HelpKeys("pz.rotate", "pz.help.rotate", SecPose), 1f)),
        // User decision 2026-12-02 — the same rule for a nearby copy and a summon: Reset this person = the pose only (the
        // person stays; also the way out of Failed / Loading); Remove copy = the copy / summon goes (Caution: it stops only
        // our part — the real player shows again). Recessed when the person has no copy (you, someone not posed yet).
        PillPair(
            Pill(PillKind.Neutral, "pz.reset", ResetPoseSubject, PersonResetLabelW, enabled: () => _posingCtl.Available),
            Pill(PillKind.Caution, "pz.removeCopy", RemovePoseCopy, PersonResetLabelW, enabled: CanRemovePoseCopy)),
    });

    /// <summary>Remove copy is live for someone who HAS one: a nearby player / NPC posed now (copy made or loading) or a
    /// ready summon. Never you (posed live, no copy).</summary>
    private bool CanRemovePoseCopy()
    {
        if (!_posingCtl.Available || _posingCtl.SubjectIsSelf) return false;
        var id = _posingCtl.Subject;
        return SummonIds.IsSummon(id) ? SummonReady(id) : _posingCtl.IsPosed(id);
    }

    /// <summary>Remove copy: a summon is sent away (Plugin.Summon.cs SendAwaySummon — falls back to you); a nearby player /
    /// NPC: their pose file off (no hand-back on a model about to go), then the framework's IPoseTarget.Reset() removes the
    /// copy and shows the real person (what "Reset this person" did before 2026-12-02).</summary>
    private void RemovePoseCopy()
    {
        if (!CanRemovePoseCopy()) return;
        var id = _posingCtl.Subject;
        if (SummonIds.IsSummon(id))
        {
            if (_services.Summons.Find(id) is { } summon) SendAwaySummon(summon);
            return;
        }
        MmdTakeOff(id.Value, reset: false);
        _posingCtl.ResetPerson();
        _panelWin.MarkDirty();
    }
}
