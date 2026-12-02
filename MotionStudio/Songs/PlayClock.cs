using System;

namespace Stellar.PhotoStudio.Songs;

/// <summary>
/// Motion Studio's shared-clock math, pure so it can be unit-tested (MotionStudio.Play.cs / .HotSwap.cs use it).
/// Time t = seconds into the group's part; absolute time = part start (seconds) + t, the same for every dancer, the music
/// and the camera. A dancer joining late (a copy that turns ready, a file swapped while playing) is posed at the CURRENT
/// absolute time, so it lands in step with everyone else.
/// </summary>
internal static class PlayClock
{
    /// <summary>Seconds into the part after <paramref name="elapsed"/> seconds of playing: Loop wraps, otherwise the
    /// part's end holds.</summary>
    public static float SharedT(float elapsed, float partLen, bool loop)
    {
        if (partLen <= 0f) return 0f;
        if (elapsed < 0f) elapsed = 0f;
        return loop ? elapsed % partLen : MathF.Min(elapsed, partLen);
    }

    /// <summary>A clip's normTime at absolute time <paramref name="absSec"/>: its first frame is
    /// <paramref name="clipStart"/> (in its own frames at <paramref name="clipFps"/>). Clamped 0..1, so a shorter clip
    /// holds its last pose (and a later one its first) while the others play on.</summary>
    public static float Norm(float absSec, int clipStart, float clipFps, float clipLength) =>
        clipLength <= 0f ? 0f : Math.Clamp((absSec - clipStart / clipFps) / clipLength, 0f, 1f);

    /// <summary>The group's part [groupStart, groupEnd] (frames at <paramref name="groupFps"/>) in one file's own frames,
    /// cut to its length (<paramref name="fileLast"/>); never empty.</summary>
    public static void FilePart(int groupStart, int groupEnd, int groupFps, int fileFps, int fileLast, out int start, out int end)
    {
        end = Math.Min(FromRef(groupEnd, fileFps, groupFps), fileLast);
        start = Math.Max(0, Math.Min(FromRef(groupStart, fileFps, groupFps), end - 1));
        if (end <= start) end = start + 1;
    }

    /// <summary>Reference frames → a file's frames (a 60 fps file against a 30 fps part: ×2).</summary>
    public static int FromRef(int frames, int fileFps, int refFps) =>
        fileFps == refFps ? frames : (int)MathF.Round(frames * (float)fileFps / refFps);

    /// <summary>Clock anchor so that <see cref="SharedT"/> reads <paramref name="t"/> right now (a seek while playing:
    /// t0 = now − t).</summary>
    public static float AnchorFor(float now, float t) => now - t;
}
