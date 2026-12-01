using System;

namespace Stellar.PhotoStudio.Vmd;

/// <summary>
/// Motion fixes MOUTH "Open wider" (100–300 %): the curve applied to each sung-vowel weight (あいうえお) before it reaches
/// the face. PURE (unit-tested); called per face sample with no allocation.
/// <para>A vowel weight w ≥ <see cref="Gate"/> is remapped linearly from [Gate, top] onto [floor, 1] (clamped), so a quiet
/// in-between frame is lifted to at least <c>floor</c> and anything from <c>top</c> up is fully open; w &lt; Gate (closed)
/// is left as it is. floor / top move with the setting: 100 % → floor = Gate, top = 1 = the identity; 200 % → floor
/// 0.45, top 0.70 (the 2026-11-30 offline fix: open p50 0.35 → ≈ 0.70); 300 % → floor 0.60, top 0.55. Monotonic in w and
/// in the setting, never above 1.</para>
/// </summary>
internal static class MouthCurve
{
    public const float Gate = 0.05f;
    public const int MinPercent = 100, MaxPercent = 300, StepPercent = 10;

    public static float Open(float w, int percent)
    {
        if (percent <= MinPercent || w < Gate) return w;
        float s = Math.Clamp((percent - 100) / 100f, 0f, 2f);   // 0 at 100 %, 1 at 200 %, 2 at 300 %
        float floor = s <= 1f ? Gate + (0.45f - Gate) * s : 0.45f + 0.15f * (s - 1f);
        float top = s <= 1f ? 1f - 0.30f * s : 0.70f - 0.15f * (s - 1f);
        float t = Math.Clamp((w - Gate) / (top - Gate), 0f, 1f);
        return MathF.Min(1f, floor + (1f - floor) * t);
    }
}
