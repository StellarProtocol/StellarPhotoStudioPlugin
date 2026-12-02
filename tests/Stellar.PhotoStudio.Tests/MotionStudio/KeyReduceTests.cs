using System;
using Stellar.PhotoStudio.Vmd;
using Xunit;

namespace Stellar.PhotoStudio.Tests.MotionStudio;

public sealed class KeyReduceTests
{
    private const double Tol = 1e-5;

    [Fact]
    public void Constant_and_straight_lines_keep_only_the_ends()
    {
        var c = new double[500];
        Array.Fill(c, 0.25);
        Assert.Equal(new[] { 0, 499 }, KeyReduce.Linear(c, c.Length, Tol));
        var l = new double[500];
        for (int i = 0; i < l.Length; i++) l[i] = 0.1 + 0.003 * i;
        Assert.Equal(new[] { 0, 499 }, KeyReduce.Linear(l, l.Length, Tol));
    }

    [Fact]
    public void A_kink_is_kept()
    {
        var v = new double[100];
        for (int i = 0; i < v.Length; i++) v[i] = i < 40 ? i * 0.01 : 0.4;
        Assert.Equal(new[] { 0, 40, 99 }, KeyReduce.Linear(v, v.Length, Tol));
    }

    [Fact]
    public void Short_inputs()
    {
        Assert.Empty(KeyReduce.Linear(Array.Empty<double>(), 0, Tol));
        Assert.Equal(new[] { 0 }, KeyReduce.Linear(new[] { 1.0 }, 1, Tol));
        Assert.Equal(new[] { 0, 1 }, KeyReduce.Linear(new[] { 1.0, 2.0 }, 2, Tol));
    }

    [Fact]
    public void Every_sample_is_reproduced_within_the_tolerance()
    {
        var rnd = new Random(3);
        var v = new double[3000];
        for (int i = 1; i < v.Length; i++) v[i] = v[i - 1] + (rnd.NextDouble() < 0.1 ? (rnd.NextDouble() - 0.5) * 0.01 : 0) + (rnd.NextDouble() - 0.5) * 2e-6;
        var keep = KeyReduce.Linear(v, v.Length, Tol);
        Assert.Equal(0, keep[0]);
        Assert.Equal(v.Length - 1, keep[^1]);
        Assert.True(keep.Length < v.Length / 3, $"kept {keep.Length}");
        for (int k = 0; k + 1 < keep.Length; k++)
        {
            int a = keep[k], b = keep[k + 1];
            for (int i = a; i <= b; i++)
            {
                double lin = v[a] + (v[b] - v[a]) * (i - a) / (double)(b - a);
                Assert.True(Math.Abs(lin - v[i]) <= Tol + 1e-12, $"sample {i} off by {Math.Abs(lin - v[i])}");
            }
        }
    }
}
