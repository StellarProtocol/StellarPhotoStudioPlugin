using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using Stellar.Abstractions.Domain;
using Xunit;

namespace Stellar.PhotoStudio.Tests;

// 2.1.0 Hide › SPECIFIC PEOPLE: the two lists, the modes, the picker filter and following the framework's own changes.
public sealed class SpecificPeopleTests
{
    private static readonly EntityId Me = new(0x10280), A = new(0x20280), B = new(0x30280), Npc = new(0x40002);
    private static SpecificPerson P(EntityId id, bool self = false) => new(id, self ? "" : "P" + id.Value, PersonKind.Player, self);
    private static readonly SpecificPerson Self = P(Me, self: true);

    [Fact]
    public void Starts_in_hide_mode_with_nothing_listed()
    {
        var s = new SpecificPeople();
        Assert.Equal(SpecificMode.Hide, s.Mode);
        Assert.Empty(s.Current);
        Assert.False(s.HoldsAny);
    }

    [Fact]
    public void Hide_mode_never_offers_you_nor_someone_already_listed()
    {
        var s = new SpecificPeople();
        Assert.False(s.Offers(Me, self: true));
        Assert.True(s.Add(P(A)));
        Assert.False(s.Offers(A, self: false));
        Assert.False(s.Add(P(A)));
        Assert.True(s.Offers(B, self: false));
    }

    [Fact]
    public void Show_only_starts_with_just_you_and_offers_you_once_removed()
    {
        var s = new SpecificPeople();
        Assert.True(s.SetMode(SpecificMode.ShowOnly, Self));
        Assert.Equal(new[] { Me }, s.Current.Select(p => p.Id));
        Assert.False(s.Offers(Me, self: true));
        s.Remove(Me);
        Assert.True(s.Offers(Me, self: true));
        Assert.True(s.HoldsAny);   // show-only with an empty list still hides everyone
    }

    [Fact]
    public void Each_mode_keeps_its_own_list_while_flipping()
    {
        var s = new SpecificPeople();
        s.Add(P(A));
        s.SetMode(SpecificMode.ShowOnly, Self);
        s.Add(P(B));
        s.SetMode(SpecificMode.Hide, Self);
        Assert.Equal(new[] { A }, s.Current.Select(p => p.Id));
        s.Remove(Me);   // not on this list: nothing
        s.SetMode(SpecificMode.ShowOnly, Self);
        Assert.Equal(new[] { Me, B }, s.Current.Select(p => p.Id));
    }

    [Fact]
    public void An_emptied_keep_list_is_not_reseeded_until_cleared()
    {
        var s = new SpecificPeople();
        s.SetMode(SpecificMode.ShowOnly, Self);
        s.Remove(Me);
        s.SetMode(SpecificMode.Hide, Self);
        s.SetMode(SpecificMode.ShowOnly, Self);
        Assert.Empty(s.Current);
        s.Clear();
        s.SetMode(SpecificMode.ShowOnly, Self);
        Assert.Single(s.Current);
    }

    [Fact]
    public void Clear_empties_both_lists_and_goes_back_to_hide()
    {
        var s = new SpecificPeople();
        s.Add(P(A));
        s.SetMode(SpecificMode.ShowOnly, Self);
        s.Clear();
        Assert.Equal(SpecificMode.Hide, s.Mode);
        Assert.Empty(s.HideList);
        Assert.Empty(s.KeepList);
        Assert.False(s.HoldsAny);
    }

    [Fact]
    public void A_full_list_offers_nobody()
    {
        var s = new SpecificPeople();
        for (var i = 0; i < SpecificPeople.MaxListed; i++) Assert.True(s.Add(P(new EntityId(0x100000 + i))));
        Assert.False(s.Offers(A, self: false));
    }

    [Fact]
    public void Reconcile_drops_a_posed_person_from_the_hide_list()
    {
        var s = new SpecificPeople();
        s.Add(P(A));
        s.Add(P(B));
        Assert.True(s.Reconcile(new[] { B }, null, _ => null));
        Assert.Equal(new[] { B }, s.Current.Select(p => p.Id));
        Assert.False(s.Reconcile(new[] { B }, null, _ => null));
    }

    [Fact]
    public void Reconcile_adds_a_posed_person_to_the_keep_list_with_their_name()
    {
        var s = new SpecificPeople();
        s.SetMode(SpecificMode.ShowOnly, Self);
        Assert.True(s.Reconcile(Array.Empty<EntityId>(), new[] { Me, Npc },
            id => new SpecificPerson(id, "Guide", PersonKind.Npc, false)));
        Assert.Equal("Guide", s.Current[1].Name);
    }

    [Fact]
    public void Reconcile_after_the_scene_ended_clears_everything()
    {
        var s = new SpecificPeople();
        s.Add(P(A));
        s.SetMode(SpecificMode.ShowOnly, Self);
        Assert.True(s.Reconcile(Array.Empty<EntityId>(), null, _ => null));
        Assert.Equal(SpecificMode.Hide, s.Mode);
        Assert.False(s.HoldsAny);
    }

    [Fact]
    public void Ids_follow_the_list_order()
    {
        var s = new SpecificPeople();
        s.Add(P(B));
        s.Add(P(A));
        Assert.Equal(new[] { B, A }, SpecificPeople.Ids(s.HideList));
    }

    // ── catalogue ──────────────────────────────────────────────────────────────────────────────────────────────────

    private static readonly string Root = Path.Combine(AppContext.BaseDirectory, "../../../../../Lang");
    private static readonly string[] Keys =
    {
        "ps.hide.specific", "ps.hide.mode.hide", "ps.hide.mode.only", "ps.hide.pickHide", "ps.hide.pickKeep",
        "ps.hide.nobody", "ps.hide.showingOnly", "ps.hide.othersHidden", "ps.hide.away", "ps.help.hide.specific",
    };

    [Theory]
    [InlineData("en")] [InlineData("ja")] [InlineData("th")] [InlineData("id")] [InlineData("fil")] [InlineData("ko")]
    public void Every_specific_people_key_is_translated_with_its_placeholder(string code)
    {
        using var en = JsonDocument.Parse(File.ReadAllText(Path.Combine(Root, "en.json")));
        using var cat = JsonDocument.Parse(File.ReadAllText(Path.Combine(Root, code + ".json")));
        foreach (var key in Keys)
        {
            Assert.True(cat.RootElement.TryGetProperty(key, out var v), $"{code} lacks {key}");
            var text = v.GetString()!;
            Assert.False(string.IsNullOrWhiteSpace(text), $"{code}.{key} is empty");
            Assert.Equal(en.RootElement.GetProperty(key).GetString()!.Contains("{0}"), text.Contains("{0}"));
            if (code != "en" && key != "ps.hide.away") Assert.NotEqual(en.RootElement.GetProperty(key).GetString(), text);
        }
    }

    [Fact]
    public void English_wording_matches_the_prototype()
    {
        using var en = JsonDocument.Parse(File.ReadAllText(Path.Combine(Root, "en.json")));
        string Get(string k) => en.RootElement.GetProperty(k).GetString()!;
        Assert.Equal("Specific people", Get("ps.hide.specific"));
        Assert.Equal("Hide these", Get("ps.hide.mode.hide"));
        Assert.Equal("Show only these", Get("ps.hide.mode.only"));
        Assert.Equal("Pick someone to hide", Get("ps.hide.pickHide"));
        Assert.Equal("Pick someone to keep", Get("ps.hide.pickKeep"));
        Assert.Equal("Nobody hidden.", Get("ps.hide.nobody"));
        Assert.Equal("Showing {0} people only", Get("ps.hide.showingOnly"));
        Assert.Equal("Everyone else is hidden: {0} people now.", Get("ps.hide.othersHidden"));
        Assert.Equal("away", Get("ps.hide.away"));
    }
}
