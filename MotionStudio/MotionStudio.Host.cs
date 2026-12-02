using System;
using System.Collections.Generic;
using System.IO;
using Stellar.Abstractions.Diagnostics;
using Stellar.Abstractions.Domain;
using Stellar.Abstractions.Services;

namespace Stellar.PhotoStudio;

// Motion Studio host — the VMD dance player ported from the Experiment plugin's "Motion Player" (phase 1 of the move
// into Photo Studio, _scratch\prototypes\motion-player-APPROVED.md "REDESIGN APPROVED 2026-12-01 — MOTION STUDIO").
// Its own class (not a Plugin partial) so its house-style helpers and ~300 private members never collide with Photo
// Studio's; Plugin.cs only constructs and disposes it. It owns: a SECOND launcher tile ("Motion Studio", fixed pin
// identity, localized display), its windows, its unbound hotkeys, its config keys (motionstudio_* in the "photostudio"
// section) and its motions folder (<game>\stellar\plugindata\stellar.photostudio.data\motions, DataFolders.cs).
//
// Coexists with the Experiment plugin's copy: statics are per assembly; every Lua global is __stPsMs*, the Harmony id is
// photostudio.motionstudio.cam, every window id is photostudio.motionstudio.*, nothing touches Experiment's folder/config.
internal sealed partial class MotionStudio : IDisposable
{
    private readonly IPluginServices _services;
    private readonly ILocalization _loc;
    private readonly IConfigSection _cfg;
    private readonly DataFolders _data;   // the motions folder (framework data folder) + its one-time move
    private readonly List<IWindowControl> _windows = new();
    private IDisposable? _launcher;

    public MotionStudio(IPluginServices services, DataFolders data)
    {
        _services = services;
        _data = data;
        _loc = services.Localization;
        _cfg = services.Config.GetSection("photostudio");
        InitEngine();         // clip loads / conversion / clone / monster poll (Engine\MotionStudio.Engine.cs)
        InitMotionPlayer();   // windows, hotkeys, 10 Hz tick (MotionStudio.cs)
        // Title stays the fixed literal "Motion Studio" — the stable pin-identity key — so a pinned tile survives a
        // language change; TitleProvider carries the live-localized display (same pattern as the Photo Studio tile).
        _launcher = services.Launcher.Register(new LauncherEntry(
            "Motion Studio", LoadIconPng(), IconKey: null, OnOpen: OpenMotionPlayer)
        {
            TitleProvider = () => _loc.T("ms.title"),
            Group = LauncherGroup.Plugin,
            // Dancing needs your character in the world; the tile hides at the title / character screens.
            ShouldShow = () => _services.ClientState.Phase == GamePhase.World,
        });
    }

    public void Dispose()
    {
        try { _launcher?.Dispose(); } catch { }
        _launcher = null;
        DisposeMotionPlayer();   // before the engine: stops our layer; the engine then leaks clips + recycles the copy
        DisposeEngine();
        foreach (var w in _windows) { try { w.Remove(); } catch { } }
        _windows.Clear();
    }

    // A hidden, draggable Tools window (no launcher tile of its own). DefaultRect is a fixed literal on the 2560×1440
    // reference canvas, never ScreenWidth-derived ("reset all HUD" restores it from a path where ScreenWidth reads 0;
    // WindowBuilder-Patterns.md §"DefaultRect must be a CONSTANT"); a wider window is shifted left so it stays on canvas.
    // `prebuild` = WindowSpec.Prebuild (Plugin-Performance-Rules.md §5): every value Func must be safe with no game state.
    private IWindowControl RegisterWindow(string id, string title, int index, HudElement root, float width = 440f,
        Func<bool>? shouldRender = null, bool prebuild = false)
    {
        IWindowControl w = null!;
        w = _services.Windows.Register(new WindowRegistration(
            Spec: new WindowSpec(
                Id:          id,
                Title:       title,
                DefaultRect: new WindowRect(MathF.Min(2100f, 2540f - width), 20f + index * 40f, width, 0f),
                Category:    WindowCategory.Tools,
                Style:       WindowPanelStyle.GlassMenu)
            { Draggable = true, Closable = true, StartVisible = false,
              Prebuild = prebuild,
              ShouldRender = shouldRender ?? (() => (_services.ClientState.UiState & GameUIState.Loading) == 0) },
            Root: root,
            OnClose: () => w!.SetVisible(false)));
        _windows.Add(w);
        return w;
    }

    // Info lines (engine reports, [Mp…] stage / camera / drive / cull logs, 10 s perf windows) only with Stellar
    // diagnostics on — the Experiment copy always logged them (Plugin-Performance-Rules.md: diagnostics-gated timing).
    // Warnings stay ungated (_services.Log.Warning directly).
    private static bool MsDiag => StellarDiagnostics.IsEnabled;

    private void MsInfo(string s)
    {
        if (MsDiag) _services.Log.Info(s);
    }

    // Launcher-tile icon (128 px, the Motion Player dancing figure on the accent tile; tools\gen-motion-tile-icon).
    private static byte[]? LoadIconPng()
    {
        try
        {
            using var s = typeof(MotionStudio).Assembly.GetManifestResourceStream("Stellar.PhotoStudio.motionstudio-icon.png");
            if (s is null) return null;
            using var ms = new MemoryStream();
            s.CopyTo(ms);
            return ms.ToArray();
        }
        catch { return null; }
    }
}
