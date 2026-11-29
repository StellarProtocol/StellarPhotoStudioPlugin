using System.Collections.Generic;
using System.Linq;
using Stellar.Abstractions.Domain;
using Stellar.PhotoStudio.FreeCam;
using Xunit;

namespace Stellar.PhotoStudio.Tests.FreeCam;

// Spec § 4: Pose list = unlocked emotes, search, ★ favourites on top (wheel order otherwise).
public sealed class EmoteFilterTests
{
    private static readonly EmoteInfo[] All =
    {
        new(9001, "Sit", "", true), new(9011, "Wave", "", false), new(9020, "Victory", "", false), new(9030, "Bow", "", false),
    };

    [Fact]
    public void Favourites_come_first_and_both_groups_keep_wheel_order()
    {
        var v = EmoteFilter.Apply(All, "", new[] { 9030, 9011 });
        Assert.Equal(new[] { 9011, 9030, 9001, 9020 }, v.Select(e => e.Id));
    }

    [Fact]
    public void Search_is_case_insensitive_and_keeps_favourites_first()
    {
        var v = EmoteFilter.Apply(All, "  WA ", new int[0]);
        Assert.Equal(new[] { 9011 }, v.Select(e => e.Id));
        Assert.Equal(new[] { 9030, 9020 }, EmoteFilter.Apply(All, "o", new[] { 9030 }).Select(e => e.Id));
    }

    [Fact]
    public void Empty_query_returns_everything() => Assert.Equal(4, EmoteFilter.Apply(All, "", new int[0]).Count);
}

// Approved prototype "photostudio-all-poses" A: [All | Mine | NPC] over IEmotes.All / .Unlocked, "not owned" in All only.
public sealed class EmoteFilterSourceTests
{
    private static readonly EmoteInfo[] Catalog =
    {
        new(9001, "Sit", "", true), new(9011, "Wave", "", false), new(9040, "Idol Dance", "", true),
        new(10001, "Partner Idle", "", true) { Kind = EmoteKind.Npc }, new(10002, "Partner Wave", "", false) { Kind = EmoteKind.Npc },
    };
    private static readonly EmoteInfo[] Unlocked = { new(9011, "Wave", "", false), new(9001, "Sit", "", true) };

    private static int[] Ids(PoseSource s, string q = "", params int[] favs) =>
        EmoteFilter.Apply(s, Catalog, Unlocked, q, favs).Select(e => e.Id).ToArray();

    [Fact]
    public void All_is_every_player_pose_in_id_order() => Assert.Equal(new[] { 9001, 9011, 9040 }, Ids(PoseSource.All));

    [Fact]
    public void Mine_is_the_unlocked_list_in_wheel_order() => Assert.Equal(new[] { 9011, 9001 }, Ids(PoseSource.Mine));

    [Fact]
    public void Npc_is_only_the_partner_poses() => Assert.Equal(new[] { 10001, 10002 }, Ids(PoseSource.Npc));

    [Fact]
    public void Favourites_and_search_apply_in_every_filter()
    {
        Assert.Equal(new[] { 9040, 9001, 9011 }, Ids(PoseSource.All, "", 9040));
        Assert.Equal(new[] { 9001, 9011 }, Ids(PoseSource.Mine, "", 9001));
        Assert.Equal(new[] { 10002 }, Ids(PoseSource.Npc, "wave"));
        Assert.Equal(new[] { 9011 }, Ids(PoseSource.All, "WAVE"));
    }

    [Fact]
    public void Not_owned_shows_only_in_All_for_ids_outside_the_unlocked_set()
    {
        var owned = new HashSet<int> { 123 };
        EmoteFilter.FillOwned(owned, Unlocked);
        Assert.Equal(new HashSet<int> { 9001, 9011 }, owned);   // refilled, the stale id is gone
        Assert.True(EmoteFilter.ShowsNotOwned(PoseSource.All, Catalog[2], owned));
        Assert.False(EmoteFilter.ShowsNotOwned(PoseSource.All, Catalog[0], owned));
        Assert.False(EmoteFilter.ShowsNotOwned(PoseSource.Npc, Catalog[3], owned));
        Assert.False(EmoteFilter.ShowsNotOwned(PoseSource.Mine, Catalog[2], owned));
    }

    [Fact]
    public void An_empty_source_is_told_apart_from_no_matches()
    {
        Assert.False(EmoteFilter.SourceEmpty(PoseSource.All, Catalog, Unlocked));
        Assert.True(EmoteFilter.SourceEmpty(PoseSource.Mine, Catalog, new EmoteInfo[0]));
        Assert.True(EmoteFilter.SourceEmpty(PoseSource.Npc, new[] { Catalog[0] }, Unlocked));
        Assert.True(EmoteFilter.SourceEmpty(PoseSource.All, new EmoteInfo[0], Unlocked));
    }

    [Fact]
    public void The_filter_defaults_to_All_is_remembered_and_ignores_unknown_values()
    {
        var cfg = new MemConfigSection();
        Assert.Equal(PoseSource.All, new FreeCamSettings(cfg).PoseFilter);
        new FreeCamSettings(cfg).SetPoseFilter(PoseSource.Mine);
        Assert.Equal(PoseSource.Mine, new FreeCamSettings(cfg).PoseFilter);
        cfg.Values["freecam.poseFilter"] = 7;
        Assert.Equal(PoseSource.All, new FreeCamSettings(cfg).PoseFilter);
    }
}
