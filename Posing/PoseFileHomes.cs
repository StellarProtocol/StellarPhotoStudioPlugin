using System.Collections.Generic;

namespace Stellar.PhotoStudio.Posing;

/// <summary>POSE panel "MMD files": which worn pose files sit on a LIVE person (you, posed on your own model) rather than on a
/// copy. The first move on you (fw 2.38 <c>IPoseTarget.SetPlacement</c>) swaps in a copy of you and hides the real you, and
/// replays only the framework's own intent into the copy — so a file worn on the live you has to move onto the copy, once
/// (Plugin.MmdPose.cs <c>MmdFollowCopyOfYou</c>). Also tells the release paths whether the body that wears it stays (the
/// live you → hand back to idle). Main thread; no allocation after the first add.</summary>
internal sealed class PoseFileHomes
{
    private readonly HashSet<long> _live = new();

    /// <summary>The file was handed to the engine on <paramref name="key"/>'s live model (true) or on a copy (false).</summary>
    public void Worn(long key, bool live)
    {
        if (live) _live.Add(key);
        else _live.Remove(key);
    }

    /// <summary>The file came off (any reason).</summary>
    public void Off(long key) => _live.Remove(key);

    public void Clear() => _live.Clear();

    /// <summary>The file on <paramref name="key"/> is laid on the live model (it stays when the file comes off).</summary>
    public bool OnLive(long key) => _live.Contains(key);

    /// <summary>True exactly once when the file sits on the live model and a copy now stands in for that person — the caller
    /// moves it; from then on the key counts as "on the copy" (a second move / Reset place keeps the copy: false).</summary>
    public bool TakeMoveToCopy(long key, bool targetIsCopy) => targetIsCopy && _live.Remove(key);
}
