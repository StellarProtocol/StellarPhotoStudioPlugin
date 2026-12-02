using System;
using System.Collections.Generic;

namespace Stellar.PhotoStudio.Vmd;

/// <summary>
/// Key reduction for the baked mouth clip (Vmd/MouthBake.cs): which samples of a uniformly sampled curve must stay keys so
/// that straight lines between the kept samples reproduce EVERY sample within <c>tol</c>. PURE (unit-tested).
/// <para>Why it compresses so well: MMD morph keys interpolate linearly, the mouth pose is linear in the morph weights and
/// "Open wider" (MouthCurve) is piecewise linear — so the baked curve is piecewise linear and the kept keys land on the VMD
/// morph keys (+ the curve's kinks). A constant curve keeps 2 keys (first + last).</para>
/// <para>Method (O(n) per segment): from anchor a, walk i forward keeping the "cone" of line slopes that pass within ±tol of
/// every sample a+1..i−1; i is a valid segment end while the chord a→i lies inside that cone; the walk stops when the cone is
/// empty and the LAST valid end becomes the next anchor. The kept values are the samples themselves (no fitting), so the
/// first and last sample are always exact.</para>
/// </summary>
internal static class KeyReduce
{
    public static int[] Linear(double[] v, int n, double tol)
    {
        if (n <= 0) return Array.Empty<int>();
        if (n == 1) return new[] { 0 };
        var keep = new List<int> { 0 };
        int a = 0;
        while (a < n - 1)
        {
            double lo = double.NegativeInfinity, hi = double.PositiveInfinity, va = v[a];
            int best = a + 1;
            for (int i = a + 1; i < n; i++)
            {
                double dx = i - a, s = (v[i] - va) / dx;
                if (s >= lo && s <= hi) best = i;   // every sample a+1..i−1 is within tol of the chord a→i
                lo = Math.Max(lo, (v[i] - tol - va) / dx);
                hi = Math.Min(hi, (v[i] + tol - va) / dx);
                if (lo > hi) break;                 // no line from a passes every sample up to i any more
            }
            keep.Add(best);
            a = best;
        }
        return keep.ToArray();
    }
}
