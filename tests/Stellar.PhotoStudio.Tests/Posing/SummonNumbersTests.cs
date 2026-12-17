using System;
using System.IO;
using System.Text.Json;
using Stellar.PhotoStudio.Posing;
using Xunit;

namespace Stellar.PhotoStudio.Tests.Posing;

// "Qeno #1", "Qeno #2" (2026-12-15): Pose › + Summon may summon a player again. Numbers are stable per summon — lowest
// free for the player on first sight, kept while it lives, freed on release — and a lone summon shows no number.
public sealed class SummonNumbersTests
{
    private const long Qeno = 77, Aonn = 78;

    private static bool Sync(SummonNumbers n, params (long Id, long CharId)[] live)
    {
        n.Begin();
        foreach (var (id, c) in live) n.See(id, c);
        return n.End();
    }

    [Fact]
    public void A_lone_summon_shows_no_number()
    {
        var n = new SummonNumbers();
        Assert.True(Sync(n, (1, Qeno), (2, Aonn)));
        Assert.Equal(0, n.NumberOf(1));
        Assert.Equal(0, n.NumberOf(2));
        Assert.Equal(0, n.NumberOf(99));   // unknown id
    }

    [Fact]
    public void Two_of_one_player_are_numbered_oldest_first_and_others_stay_plain()
    {
        var n = new SummonNumbers();
        Sync(n, (1, Qeno), (2, Aonn), (3, Qeno));
        Assert.Equal(1, n.NumberOf(1));
        Assert.Equal(2, n.NumberOf(3));
        Assert.Equal(0, n.NumberOf(2));
        Assert.Equal(2, n.CountOf(Qeno));
    }

    [Fact]
    public void Removing_one_does_not_renumber_the_others_and_the_lowest_free_is_reused()
    {
        var n = new SummonNumbers();
        Sync(n, (1, Qeno), (2, Qeno), (3, Qeno));
        Assert.True(Sync(n, (2, Qeno), (3, Qeno)));   // #1 sent away
        Assert.Equal(2, n.NumberOf(2));
        Assert.Equal(3, n.NumberOf(3));
        Sync(n, (2, Qeno), (3, Qeno), (4, Qeno));      // the next one takes the free #1
        Assert.Equal(1, n.NumberOf(4));
    }

    [Fact]
    public void The_last_one_left_shows_plain_and_keeps_its_number_for_later()
    {
        var n = new SummonNumbers();
        Sync(n, (1, Qeno), (2, Qeno));
        Sync(n, (2, Qeno));
        Assert.Equal(0, n.NumberOf(2));                // alone → plain name
        Sync(n, (2, Qeno), (5, Qeno));
        Assert.Equal(2, n.NumberOf(2));                // still #2
        Assert.Equal(1, n.NumberOf(5));
    }

    [Fact]
    public void A_summon_replacing_another_in_the_same_change_takes_its_number()
    {
        var n = new SummonNumbers();
        Sync(n, (1, Qeno), (2, Qeno));
        Sync(n, (2, Qeno), (3, Qeno));                 // #1 left and a new one came in one Changed
        Assert.Equal(1, n.NumberOf(3));
        Assert.Equal(2, n.NumberOf(2));
    }

    [Fact]
    public void A_pass_with_nothing_new_or_gone_reports_no_change()
    {
        var n = new SummonNumbers();
        Sync(n, (1, Qeno), (2, Qeno));
        Assert.False(Sync(n, (1, Qeno), (2, Qeno)));
        Assert.True(Sync(n));                          // all gone
        Assert.Equal(0, n.CountOf(Qeno));
    }

    private static readonly string Root = Path.Combine(AppContext.BaseDirectory, "../../../../../Lang");

    // House Rule 10: the format is a catalog key in every locale the plugin ships, with both placeholders.
    [Theory]
    [InlineData("en")] [InlineData("ja")] [InlineData("th")] [InlineData("id")] [InlineData("fil")] [InlineData("ko")]
    public void The_numbered_format_exists_in_every_locale(string code)
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(Root, code + ".json")));
        Assert.True(doc.RootElement.TryGetProperty("pz.sum.numbered", out var v), $"{code} lacks pz.sum.numbered");
        var s = v.GetString()!;
        Assert.Contains("{0}", s);
        Assert.Contains("{1}", s);
    }
}
