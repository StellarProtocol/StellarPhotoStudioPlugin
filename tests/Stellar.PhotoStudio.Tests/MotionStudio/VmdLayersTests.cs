using System.Collections.Generic;
using System.Linq;
using Stellar.PhotoStudio.Vmd;
using Xunit;

namespace Stellar.PhotoStudio.Tests.MotionStudio;

public sealed class VmdLayersTests
{
    private static VmdMotionData Dance() => new VmdBytes()
        .Bone("センター", 0).Bone("センター", 100).Bone("頭", 0, VmdBytes.RotZ(5)).Bone("左腕", 0)
        .Morph("あ", 0, 0.2f).Morph("あ", 50, 0.4f).Morph("まばたき", 10, 1f).Read();

    [Fact]
    public void No_layers_returns_the_dance()
    {
        var d = Dance();
        Assert.Same(d, VmdLayers.Merge(d, new List<VmdMotionData>()));
    }

    [Fact]
    public void Layer_replaces_only_the_bones_and_morphs_it_contains()
    {
        var d = Dance();
        var lip = new VmdBytes().Bone("頭", 0, VmdBytes.RotZ(30)).Bone("頭", 60, VmdBytes.RotZ(20)).Morph("あ", 7, 1f).Read();
        var m = VmdLayers.Merge(d, new[] { lip });

        Assert.Equal(new[] { "センター", "頭", "左腕" }, m.Tracks.Select(t => t.Name).ToArray());   // order kept
        var head = m.Tracks.Single(t => t.Name == "頭");
        Assert.Equal(new[] { 0, 60 }, head.Frames);                                               // the layer's track
        Assert.Same(d.Tracks[0], m.Tracks[0]);                                                     // センター untouched
        var a = m.Morphs.Where(k => MmdNames.Decode(k.RawName) == "あ").ToList();
        Assert.Single(a);
        Assert.Equal(7, a[0].Frame);                                                               // dance あ keys gone
        Assert.Single(m.Morphs, k => MmdNames.Decode(k.RawName) == "まばたき");                    // other morph kept
        Assert.Same(d.IkKeys, m.IkKeys);
        Assert.Equal(3, d.Tracks.Count);                                                           // input not modified
        Assert.Equal(3, d.Morphs.Count);
    }

    [Fact]
    public void New_bones_are_appended_and_later_layers_win()
    {
        var hands = new VmdBytes().Bone("左親指１", 0).Bone("頭", 0, VmdBytes.RotZ(1)).Read();
        var lip = new VmdBytes().Bone("頭", 5, VmdBytes.RotZ(2)).Read();
        var m = VmdLayers.Merge(Dance(), new[] { hands, lip });
        Assert.Equal(new[] { "センター", "頭", "左腕", "左親指１" }, m.Tracks.Select(t => t.Name).ToArray());
        Assert.Equal(new[] { 5 }, m.Tracks.Single(t => t.Name == "頭").Frames);
    }

    [Fact]
    public void Merged_face_bake_uses_the_layer_morphs()
    {
        var lip = new VmdBytes().Morph("あ", 0, 1f).Read();
        var face = VmdFace.Bake(VmdLayers.Merge(Dance(), new[] { lip }), 0, 10)!;
        Assert.Equal(1f, face.Ch[VmdFace.A]![10], 3);
        Assert.Equal(1f, face.Ch[VmdFace.Blink]![10], 3);
    }
}
