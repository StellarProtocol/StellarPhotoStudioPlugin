using System;
using System.Threading.Tasks;
using Stellar.PhotoStudio.Songs;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;

namespace Stellar.PhotoStudio;

// Motion Studio — AUTO REFRESH of the motions folder (user-approved "auto", 2026-12-02; no UI change). While the window is
// shown in the world, FolderPoller (FolderWatch.cs) walks the whole motions tree every 2 s on a worker and hands back only a
// "changed" flag. A change runs the SAME refresh as opening the window (MpRefresh: re-list, keep the song + every dancer's
// picks by path, worker-scan only new / changed files — known files come from the path + mtime + size scan cache).
//
// The apply waits while it would disrupt the user: a picker list is open (its OnPick indexes the snapshot of MpFile
// objects it read at open — a refresh would swap those objects under it), a group is loading (MpRefresh refuses then),
// the worker is still scanning, or a saved line-up is being rebuilt. "List open" has no framework API (ComboBoxElement,
// fw 2.37): every MsPicker stamps the time its Rows are read (= the list opening, the only read) and clears it on a pick;
// after that, the open list is detected by its search field holding keyboard focus (a Pick combo is a legacy uGUI
// InputField while open). The field can lose focus for a frame while the list is open (WindowBuilder-Patterns
// §ComboBoxElement), so the first second after opening always counts as open and two misses in a row are needed to clear.
// Cost: one walk per 2 s off-thread; on the main thread a few field checks per 10 Hz tick (the focus read only while an
// apply waits after a list was opened).
internal sealed partial class MotionStudio
{
    private const float MsComboOpenGrace = 1f;   // s after a list opened that it always counts as open

    private FolderPoller? _msWatch;
    private float _msComboAt = -1f;   // TimeNow when a picker list last opened; -1 = none open
    private int _msComboMiss;
    private int _msScanLeft;          // files the worker still has to scan (MotionStudio.Scan.cs)

    // From MpTickFn (10 Hz), shown or not: hidden / out of the world stops the walks.
    private void MsWatchTick(bool shown)
    {
        if (_msWatch == null)
        {
            if (!shown) return;   // built on the first show
            _msWatch = new FolderPoller(new FolderWatch(MpDir, SongLibrary.IsListed, dirs: true),
                a => Task.Run(a), _services.Framework.Post);
        }
        float now = _services.Framework.TimeNow;
        _msWatch.Tick(shown && MpInWorld(), now);
        if (!_msWatch.Pending || MsAutoRefreshBlocked(now) || !_msWatch.Take(out var d)) return;
        _services.Log.Info($"[MsScan] folder changed: +{d.Added} new, -{d.Removed} removed, ~{d.Changed} changed → refresh");
        MpRefresh();
    }

    private bool MsAutoRefreshBlocked(float now) =>
        _mpState == MpState.Loading || _msScanLeft > 0 || _msRestore != null || MsComboOpen(now);

    // Every MsPicker list: Rows read = the list opens (MotionStudio.Combos.cs).
    private void MsComboOpened() { _msComboAt = _services.Framework.TimeNow; _msComboMiss = 0; }
    private void MsComboClosed() => _msComboAt = -1f;

    private bool MsComboOpen(float now)
    {
        if (_msComboAt < 0f) return false;
        if (now - _msComboAt < MsComboOpenGrace || MsTextFieldFocused()) { _msComboMiss = 0; return true; }
        if (++_msComboMiss < 2) return true;
        _msComboAt = -1f;
        return false;
    }

    // The EventSystem's selected object is a focused legacy InputField (an open Pick combo's search field). Unity objects
    // compared with == (an IL2CPP-wrapped destroyed object is not C# null).
    private static bool MsTextFieldFocused()
    {
        try
        {
            var es = EventSystem.current;
            if (es == null) return false;
            var go = es.currentSelectedGameObject;
            if (go == null || !go.activeInHierarchy) return false;
            var field = go.GetComponent<InputField>();
            return field != null && field.isFocused;
        }
        catch (Exception) { return false; }
    }

    private void MsWatchStop() => _msWatch?.Stop();
    private void MsWatchDispose() => _msWatch?.Dispose();
}
