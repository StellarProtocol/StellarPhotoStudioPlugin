using System;
using System.IO;
using System.Text.Json;
using Xunit;

namespace Stellar.PhotoStudio.Tests.Posing;

// POSE panel "MMD files": every new string in every shipped locale (CLAUDE.md Rule 10), placeholders kept.
public sealed class MmdPoseLangTests
{
    private static readonly string Root = Path.Combine(AppContext.BaseDirectory, "../../../../../Lang");

    private static readonly string[] Keys =
    {
        "pz.src.game", "pz.src.mmd", "pz.help.mmd", "pz.mmd.search", "pz.mmd.empty", "pz.mmd.refresh", "pz.mmd.tag.vpd",
        "pz.mmd.tag.frame", "pz.mmd.tag.frames", "pz.mmd.tag.bad", "pz.mmd.frame", "pz.mmd.busy", "pz.mmd.npc", "pz.mmd.failed",
        "ps.cap.openFolder",
    };

    [Theory]
    [InlineData("en")] [InlineData("ja")] [InlineData("th")] [InlineData("id")] [InlineData("fil")] [InlineData("ko")]
    public void Every_mmd_pose_key_exists_with_the_english_placeholders(string code)
    {
        var en = Load("en");
        var cat = Load(code);
        foreach (var key in Keys)
        {
            Assert.True(cat.TryGetProperty(key, out var v), $"{code} lacks {key}");
            Assert.False(string.IsNullOrWhiteSpace(v.GetString()), $"{code}.{key} is empty");
            Assert.Equal(en.GetProperty(key).GetString()!.Contains("{0}"), v.GetString()!.Contains("{0}"));
        }
    }

    [Fact]
    public void The_prototype_lines_stay_verbatim_in_english()
    {
        var en = Load("en");
        Assert.Equal("MMD files", en.GetProperty("pz.src.mmd").GetString());
        Assert.Equal("No pose files · Open folder", en.GetProperty("pz.mmd.empty").GetString());
        Assert.Equal("VMD · {0} frames", en.GetProperty("pz.mmd.tag.frames").GetString());
        Assert.Equal("frame {0}", en.GetProperty("pz.mmd.frame").GetString());
    }

    private static JsonElement Load(string code) =>
        JsonDocument.Parse(File.ReadAllText(Path.Combine(Root, code + ".json"))).RootElement;
}
