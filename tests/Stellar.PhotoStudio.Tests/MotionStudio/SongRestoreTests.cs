using System.Collections.Generic;
using Stellar.PhotoStudio.Songs;
using Stellar.PhotoStudio.Vmd;
using Xunit;

namespace Stellar.PhotoStudio.Tests.MotionStudio;

// Saved line-up (12-02): song.json "source" / "place" round trip + backward compatibility, and the pure restore plan
// (which positions become which adds, "stage already matches", charId validation, place ⇄ offsets).
public sealed class SongRestoreTests
{
    private static SongSetupDancer D(SongSource? src = null, SongPlace? place = null) => new() { Source = src, Place = place };

    [Fact]
    public void Old_setup_without_sources_still_loads_and_has_no_sources()
    {
        const string json = @"{ ""version"": 1, ""setup"": { ""dancers"": [ { ""dance"": { ""name"": ""a.vmd"", ""size"": 1, ""sha1"": """" }, ""layers"": [] },
                                                                  { ""dance"": null, ""layers"": [] } ] } }";
        var d = SongDoc.Parse(json);
        Assert.Equal(2, d.Setup!.Dancers.Count);
        Assert.All(d.Setup.Dancers, x => { Assert.Null(x.Source); Assert.Null(x.Place); });
        Assert.False(d.Setup.HasSources);
    }

    [Fact]
    public void Sources_and_places_round_trip_and_defaults_are_omitted()
    {
        var doc = new SongDoc
        {
            Setup = new SongSetup
            {
                Dancers =
                {
                    D(SongRestore.Source(RestoreKind.You)),
                    D(SongRestore.Source(RestoreKind.Copy), new SongPlace { Side = 1.5, Turn = 90 }),
                    D(SongRestore.Source(RestoreKind.Player, "1239090", name: "Qeno"), new SongPlace { Forward = -2, Height = 0.25 }),
                    D(SongRestore.Source(RestoreKind.Monster, modelId: 80046, name: "Dancing Goblin")),
                },
            },
        };
        string json = doc.ToJson();
        Assert.DoesNotContain("\"place\": null", json);
        Assert.DoesNotContain("charId\": null", json);   // a copy / you writes only "kind"
        var back = SongDoc.Parse(json);
        Assert.Equal(SongDoc.CurrentVersion, back.Version);
        Assert.True(back.Setup!.HasSources);
        var ds = back.Setup.Dancers;
        Assert.Equal("you", ds[0].Source!.Kind);
        Assert.Null(ds[0].Place);
        Assert.Equal("copy", ds[1].Source!.Kind);
        Assert.Equal(1.5, ds[1].Place!.Side);
        Assert.Equal(90, ds[1].Place!.Turn);
        Assert.Equal("player", ds[2].Source!.Kind);
        Assert.Equal("1239090", ds[2].Source!.CharId);
        Assert.Equal("Qeno", ds[2].Source!.Name);
        Assert.Equal(-2, ds[2].Place!.Forward);
        Assert.Equal(0.25, ds[2].Place!.Height);
        Assert.Equal("monster", ds[3].Source!.Kind);
        Assert.Equal(80046, ds[3].Source!.ModelId);
        Assert.Null(ds[3].Source!.CharId);
    }

    [Fact]
    public void Steps_skip_you_and_keep_the_saved_order()
    {
        var setup = new SongSetup
        {
            Dancers =
            {
                D(SongRestore.Source(RestoreKind.You)),
                D(SongRestore.Source(RestoreKind.Player, "1239090", name: "Qeno")),
                D(SongRestore.Source(RestoreKind.Copy)),
                D(null),   // no source inside a sourced setup → a copy
                D(SongRestore.Source(RestoreKind.Monster, modelId: 80046, name: "Goblin")),
            },
        };
        var s = SongRestore.Steps(setup, 21);
        Assert.Equal(4, s.Count);
        Assert.Equal(new[] { 1, 2, 3, 4 }, new[] { s[0].Pos, s[1].Pos, s[2].Pos, s[3].Pos });
        Assert.Equal(new[] { RestoreKind.Player, RestoreKind.Copy, RestoreKind.Copy, RestoreKind.Monster },
                     new[] { s[0].Kind, s[1].Kind, s[2].Kind, s[3].Kind });
        Assert.All(s, x => Assert.True(x.Valid));
        Assert.Equal("1239090", s[0].CharId);
        Assert.Equal(80046, s[3].ModelId);
        Assert.Equal(2, SongRestore.Steps(setup, 3).Count);   // capped like the plan (You + 2)
    }

    [Fact]
    public void Unrestorable_saved_dancers_are_invalid_never_a_copy()
    {
        var setup = new SongSetup
        {
            Dancers =
            {
                D(SongRestore.Source(RestoreKind.You)),
                D(new SongSource { Kind = "player", CharId = "1.2e+15", Name = "Bad" }),
                D(new SongSource { Kind = "player", Name = "NoId" }),
                D(new SongSource { Kind = "monster", Name = "NoBody" }),
                D(new SongSource { Kind = "dragon" }),   // a kind from a newer version
            },
        };
        var s = SongRestore.Steps(setup, 21);
        Assert.All(s, x => Assert.False(x.Valid));
        Assert.Equal(RestoreKind.Player, s[0].Kind);
        Assert.Equal("Bad", s[0].Name);
        Assert.Equal(RestoreKind.Unknown, s[3].Kind);
        Assert.Equal("?", s[3].Name);
    }

    [Theory]
    [InlineData("1239090", true)]
    [InlineData("223542", true)]
    [InlineData("123456789012345", true)]
    [InlineData("1234567890123456", false)]   // 16 digits: not exact as a Lua number
    [InlineData("", false)]
    [InlineData("0", false)]
    [InlineData("12a4", false)]
    [InlineData("-5", false)]
    [InlineData("1239090); os.exit(", false)]   // never reaches Lua as code
    public void CharId_must_be_plain_digits(string id, bool ok) => Assert.Equal(ok, SongRestore.ValidCharId(id));

    [Fact]
    public void Stage_matches_only_the_same_kinds_and_ids_in_order()
    {
        var setup = new SongSetup
        {
            Dancers =
            {
                D(SongRestore.Source(RestoreKind.You)),
                D(SongRestore.Source(RestoreKind.Copy)),
                D(SongRestore.Source(RestoreKind.Player, "1239090", name: "Qeno")),
                D(SongRestore.Source(RestoreKind.Monster, modelId: 80046)),
            },
        };
        var steps = SongRestore.Steps(setup, 21);
        var same = new List<StageSource> { new(RestoreKind.Copy), new(RestoreKind.Player, "1239090"), new(RestoreKind.Monster, ModelId: 80046) };
        Assert.True(SongRestore.StageMatches(same, steps));
        Assert.False(SongRestore.StageMatches(same.GetRange(0, 2), steps));                                   // one missing
        Assert.False(SongRestore.StageMatches(new List<StageSource> { same[1], same[0], same[2] }, steps));    // order
        Assert.False(SongRestore.StageMatches(new List<StageSource> { same[0], new(RestoreKind.Player, "999"), same[2] }, steps));
        Assert.False(SongRestore.StageMatches(new List<StageSource> { same[0], same[1], new(RestoreKind.Monster, ModelId: 1001) }, steps));
        Assert.True(SongRestore.StageMatches(new List<StageSource>(), SongRestore.Steps(new SongSetup { Dancers = { D(SongRestore.Source(RestoreKind.You)) } }, 21)));
    }

    [Fact]
    public void Place_round_trips_through_your_spot_at_another_place_and_facing()
    {
        // Saved: you at (10, 2, 5) facing 30°; a copy 1.5 m to your right, 2 m ahead, 0.25 m up, turned +90°.
        var you = new V3(10, 2, 5);
        double yaw = 30;
        var pos = PlaceMath.World(you, yaw, 1.5, 2, 0.25);
        var p = SongRestore.ToPlace(you, yaw, pos, yaw + 90)!;
        Assert.Equal(1.5, p.Side, 3);
        Assert.Equal(2, p.Forward, 3);
        Assert.Equal(0.25, p.Height, 3);
        Assert.Equal(90, p.Turn, 1);

        // Loaded: you now at (-4, 0, 7) facing −120° → the copy is in the same place relative to you.
        SongRestore.ToOffsets(p, out double side, out double fwd, out double up, out double turn);
        var at = new V3(-4, 0, 7);
        var world = PlaceMath.World(at, -120, side, fwd, up);
        var expect = at + PlaceMath.Right(-120) * 1.5 + PlaceMath.Forward(-120) * 2 + new V3(0, 0.25, 0);
        Assert.Equal(expect.X, world.X, 3);
        Assert.Equal(expect.Y, world.Y, 3);
        Assert.Equal(expect.Z, world.Z, 3);
        Assert.Equal(-30, PlaceMath.WorldYaw(-120, turn), 1);
    }

    [Fact]
    public void Place_on_your_spot_is_not_saved_and_wild_values_are_clamped()
    {
        Assert.Null(SongRestore.ToPlace(new V3(1, 2, 3), 45, new V3(1, 2, 3), 45 + 360));
        SongRestore.ToOffsets(new SongPlace { Side = 99, Forward = double.NaN, Height = -80, Turn = 270 },
                              out double side, out double fwd, out double up, out double turn);
        Assert.Equal(PlaceMath.SideMax, side);
        Assert.Equal(0, fwd);
        Assert.Equal(-PlaceMath.UpMax, up);
        Assert.Equal(-90, turn, 9);
    }

    // Clone player on fw ISummons (12-02): a saved player is re-summoned by its charId as a number, right at its place.
    [Theory]
    [InlineData("123456789012345", 123456789012345L)]
    [InlineData("42", 42L)]
    [InlineData("0", 0L)]
    [InlineData("", 0L)]
    [InlineData(null, 0L)]
    [InlineData("12a", 0L)]
    [InlineData("-5", 0L)]
    [InlineData("1234567890123456", 0L)]   // 16 digits: never saved (not exact as a Lua number) → not summoned
    public void CharIdOf_takes_only_valid_saved_charIds(string? s, long want) => Assert.Equal(want, SongRestore.CharIdOf(s));

    [Fact]
    public void WorldAt_is_the_place_mode_world_of_the_saved_offsets()
    {
        var anchor = new V3(10, 5, -3);
        var p = new SongPlace { Side = 1.5, Forward = 2, Height = 0.25, Turn = 90 };
        SongRestore.WorldAt(anchor, -120, p, out var pos, out double yaw);
        SongRestore.ToOffsets(p, out double side, out double fwd, out double up, out double turn);
        var expect = PlaceMath.World(anchor, -120, side, fwd, up);
        Assert.Equal(expect.X, pos.X, 9);
        Assert.Equal(expect.Y, pos.Y, 9);
        Assert.Equal(expect.Z, pos.Z, 9);
        Assert.Equal(-30, yaw, 9);
        // and saving it back from there gives the same offsets (round trip with ToPlace)
        var back = SongRestore.ToPlace(anchor, -120, pos, yaw)!;
        Assert.Equal(1.5, back.Side, 3);
        Assert.Equal(2, back.Forward, 3);
        Assert.Equal(0.25, back.Height, 3);
        Assert.Equal(90, back.Turn, 1);
    }

    [Fact]
    public void WorldAt_without_a_saved_place_is_the_anchor_facing_its_way_and_wild_offsets_are_clamped()
    {
        var anchor = new V3(1, 2, 3);
        SongRestore.WorldAt(anchor, 370, null, out var pos, out double yaw);
        Assert.Equal(1, pos.X); Assert.Equal(2, pos.Y); Assert.Equal(3, pos.Z);
        Assert.Equal(10, yaw, 9);
        SongRestore.WorldAt(anchor, 0, new SongPlace { Side = 999, Forward = double.NaN }, out pos, out _);
        Assert.Equal(1 + PlaceMath.SideMax, pos.X, 9);   // yaw 0: side = +X, clamped to the copy range
        Assert.Equal(3, pos.Z, 9);                        // NaN forward → 0
    }
}
