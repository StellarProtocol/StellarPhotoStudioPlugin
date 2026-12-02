using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;

namespace Stellar.PhotoStudio.Vmd;

// Reference MMD skeleton (rest positions, parent, 付与/append, IK) — the data side of tools\vmd2clip\pmx.py.
// Default source = the EMBEDDED compact JSON (Vmd/Data\mmd_ref_skeleton.json, written by
// tools\vmd2clip\export_skeleton.py from the TDA standard-bone model the Python converter was validated with), so a player
// needs no PMX. Only the bones that can influence a mapped bone are in it (parent / append closure + the IKs that touch
// them), with original order kept → FK/IK results are identical to the full model. A user PMX/PMD can override it
// (PmxReader). Model space = MMD: left-handed, Y-up, faces −Z, ~0.08 m per unit; every rest orientation is identity.
internal sealed class MmdIkLink
{
    public int Bone;
    public bool Limit;
    public V3 Lower, Upper;
}

internal sealed class MmdIk
{
    public int Target, Loops;
    public double LimitAngle;
    public MmdIkLink[] Links = Array.Empty<MmdIkLink>();
}

internal sealed class MmdBone
{
    public int Index, Parent = -1, Layer;
    public string Name = "";
    public V3 Pos;
    public bool AfterPhysics;
    public int AppendParent = -1;
    public double AppendRatio;
    public bool AppendRot, AppendMove, AppendLocal;
    public MmdIk? Ik;
}

internal sealed class MmdSkeleton
{
    public string Name = "", Format = "";
    public MmdBone[] Bones = Array.Empty<MmdBone>();

    public bool IsDescendant(int i, int anc)
    {
        for (int p = Bones[i].Parent; p >= 0; p = Bones[p].Parent) if (p == anc) return true;
        return false;
    }

    /// <summary>Exact-name lookup (first match), -1 if absent.</summary>
    public int Find(string name)
    {
        foreach (var b in Bones) if (b.Name == name) return b.Index;
        return -1;
    }

    /// <summary>norm-name → first bone index with that key (Python `setdefault` / reversed-dict semantics).</summary>
    public Dictionary<string, int> ByNormName()
    {
        var d = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var b in Bones) d.TryAdd(MmdNames.Norm(b.Name), b.Index);
        return d;
    }

    public const string EmbeddedName = "Stellar.PhotoStudio.Vmd.mmd_ref_skeleton.json";

    public static MmdSkeleton LoadEmbedded()
    {
        using var s = typeof(MmdSkeleton).Assembly.GetManifestResourceStream(EmbeddedName)
                      ?? throw new FileNotFoundException("embedded resource missing: " + EmbeddedName);
        using var ms = new MemoryStream();
        s.CopyTo(ms);
        return FromJson(ms.ToArray());
    }

    public static MmdSkeleton FromJson(byte[] utf8)
    {
        using var doc = JsonDocument.Parse(utf8);
        var root = doc.RootElement;
        var list = new List<MmdBone>();
        foreach (var e in root.GetProperty("bones").EnumerateArray())
        {
            var b = new MmdBone
            {
                Index = list.Count, Name = e.GetProperty("name").GetString() ?? "", Parent = e.GetProperty("parent").GetInt32(),
                Pos = V(e.GetProperty("pos")), Layer = e.TryGetProperty("layer", out var l) ? l.GetInt32() : 0,
                AfterPhysics = e.TryGetProperty("afterPhysics", out var ap) && ap.GetBoolean(),
            };
            if (e.TryGetProperty("append", out var a))
            {
                b.AppendParent = a.GetProperty("parent").GetInt32();
                b.AppendRatio = a.GetProperty("ratio").GetDouble();
                b.AppendRot = a.GetProperty("rot").GetBoolean();
                b.AppendMove = a.GetProperty("move").GetBoolean();
                b.AppendLocal = a.GetProperty("local").GetBoolean();
            }
            if (e.TryGetProperty("ik", out var ik))
            {
                var links = new List<MmdIkLink>();
                foreach (var le in ik.GetProperty("links").EnumerateArray())
                    links.Add(new MmdIkLink
                    {
                        Bone = le.GetProperty("bone").GetInt32(), Limit = le.GetProperty("limit").GetBoolean(),
                        Lower = V(le.GetProperty("lower")), Upper = V(le.GetProperty("upper")),
                    });
                b.Ik = new MmdIk
                {
                    Target = ik.GetProperty("target").GetInt32(), Loops = ik.GetProperty("loops").GetInt32(),
                    LimitAngle = ik.GetProperty("limitAngle").GetDouble(), Links = links.ToArray(),
                };
            }
            list.Add(b);
        }
        return new MmdSkeleton
        {
            Name = root.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "",
            Format = (root.TryGetProperty("format", out var f) ? f.GetString() : "") + " (embedded subset)",
            Bones = list.ToArray(),
        };
    }

    private static V3 V(JsonElement a) => new(a[0].GetDouble(), a[1].GetDouble(), a[2].GetDouble());
}

// VMD ↔ model bone-name matching (mmdpose.norm_name): VMD names are cp932 truncated to 15 bytes, and motions mix full /
// half-width forms (上半身２ vs 上半身2, ＩＫ vs IK), so both sides go cp932[:15] → decode (dropping a cut-off lead byte)
// → NFKC. cp932 comes from CodePagesEncodingProvider (part of the .NET 6 shared framework; not registered globally).
internal static class MmdNames
{
    private static Encoding? _enc;

    private static Encoding Enc => _enc ??= CodePagesEncodingProvider.Instance.GetEncoding(
        932, new EncoderReplacementFallback("?"), new DecoderReplacementFallback(""))
        ?? throw new NotSupportedException("cp932 (Shift-JIS) encoding unavailable");

    public static string Decode(byte[] raw) => Enc.GetString(raw);

    public static byte[] Encode15(string s) => Encode(s, 15);

    /// <summary>cp932 bytes cut to <paramref name="max"/> (VMD name fields: 15 for bones / morphs, 20 for the model and
    /// show/IK names). A cut through a double-byte character is dropped again by <see cref="Decode"/>.</summary>
    public static byte[] Encode(string s, int max)
    {
        var b = Enc.GetBytes(s);
        if (b.Length <= max) return b;
        Array.Resize(ref b, max);
        return b;
    }

    public static string Norm(string name) => NormRaw(Encode15(name));

    public static string NormRaw(byte[] raw) => Nfkc(Decode(raw));

    // NFKC through the runtime; a globalization-invariant runtime may refuse it → fall back to the width folding that
    // actually occurs in bone names (full-width ASCII FF01–FF5E and the ideographic space).
    private static bool _nfkcBroken;

    private static string Nfkc(string s)
    {
        if (!_nfkcBroken)
        {
            try { return s.Normalize(NormalizationForm.FormKC); }
            catch (PlatformNotSupportedException) { _nfkcBroken = true; }
        }
        var sb = new StringBuilder(s.Length);
        foreach (var c in s)
            sb.Append(c >= '！' && c <= '～' ? (char)(c - 0xFEE0) : c == '　' ? ' ' : c);
        return sb.ToString();
    }
}
