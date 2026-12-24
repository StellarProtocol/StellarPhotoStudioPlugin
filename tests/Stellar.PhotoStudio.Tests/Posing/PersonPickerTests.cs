using System.Collections.Generic;
using Stellar.Abstractions.Domain;
using Stellar.Abstractions.Services;
using Stellar.PhotoStudio.Posing;
using Xunit;

namespace Stellar.PhotoStudio.Tests.Posing;

// Person picker (approved prototypes "person picker" option A + "fw-combobox" mode 1): order, caption vs row texts,
// the open-list snapshot.
public sealed class PersonPickerTests
{
    private sealed class Text : IPersonPickerText
    {
        public object Style { get; set; } = new();
        public string Caption(PickerRow r, bool loading) => (r.Self ? "You" : r.Name) + (loading ? " ~" : "");
        public ComboRow Row(PickerRow r, bool marked) => new(r.Self ? "You" : r.Name + " " + r.Metres + "m")
        {
            SearchKey = r.Self ? "You" : r.Name, Dot = marked ? new ColorRgba(0f, 1f, 0f, 1f) : null,
            Tag = r.Summon?.Name,
        };
    }

    private sealed class Rig
    {
        public List<PersonInfo> People = new()
        {
            new(new EntityId(1), "Me", PersonKind.Self, 0f),
            new(new EntityId(2), "Celia", PersonKind.Player, 3.4f),
            new(new EntityId(3), "Mira", PersonKind.Npc, 6f),
        };
        public EntityId Subject = EntityId.None;
        public PersonInfo? Known;
        public long Now = 10_000;
        public int Reads;
        public readonly HashSet<long> Marked = new();
        public readonly PersonPicker Picker;

        public Rig(System.Func<ISummonedInfo, string>? summonName = null) => Picker = new PersonPicker(new PersonPickerPorts(
            _ => { Reads++; return new List<PersonInfo>(People); }, () => new EntityId(1), () => Subject, () => Known,
            () => "Far?", () => false, r => Subject = r.Id, id => Marked.Contains(id.Value), () => Now, new Text(),
            () => Summons, summonName));

        public readonly List<ISummonedInfo> Summons = new();

        public string Caption() => Picker.Caption();

        // What the framework does when the list opens: Rows() once, then Selected(). A dotted row reads "label *".
        public List<string> Open()
        {
            var o = Picker.Rows();
            var rows = new List<string>();
            for (var i = 0; i < o.Count; i++) rows.Add(o[i].Label + (o[i].Dot != null ? " *" : ""));
            return rows;
        }
    }

    [Fact]
    public void You_first_then_by_distance_and_the_caption_has_no_distance()
    {
        var r = new Rig { Subject = new EntityId(2) };
        Assert.Equal(new[] { "You", "Celia 3m", "Mira 6m" }, r.Open());
        Assert.Equal("Celia", r.Caption());
        Assert.Equal(1, r.Picker.Selected());
    }

    [Fact]
    public void Only_you_nearby_lists_just_you()
    {
        var r = new Rig();
        r.People.RemoveRange(1, 2);
        Assert.Equal(new[] { "You" }, r.Open());
        Assert.Equal("You", r.Caption());
    }

    [Fact]
    public void A_far_pick_stays_listed_right_after_you()
    {
        var r = new Rig { Subject = new EntityId(9), Known = new PersonInfo(new EntityId(9), "Dax", PersonKind.Player, 58f) };
        Assert.Equal(new[] { "You", "Dax 58m", "Celia 3m", "Mira 6m" }, r.Open());
        Assert.Equal("Dax", r.Caption());
    }

    [Fact]
    public void The_dot_shows_in_rows_only()
    {
        var r = new Rig { Subject = new EntityId(2) };
        r.Marked.Add(2);
        r.Marked.Add(1);
        Assert.Equal(new[] { "You *", "Celia 3m *", "Mira 6m" }, r.Open());
        Assert.Equal("Celia", r.Caption());
    }

    [Fact]
    public void Rows_are_built_once_and_reused_on_the_next_open()
    {
        var r = new Rig { Subject = new EntityId(2) };
        var first = r.Picker.Rows()[1];
        Assert.Equal("Celia", first.SearchKey);
        Assert.Same(first, r.Picker.Rows()[1]);
    }

    [Fact]
    public void A_pick_maps_to_the_list_the_open_list_was_built_from()
    {
        var r = new Rig();
        r.Open();                       // You, Celia, Mira — the snapshot
        r.People.Insert(1, new PersonInfo(new EntityId(4), "Zed", PersonKind.Player, 1f));
        r.Now += PersonPicker.RefreshMs;
        r.Caption();                    // a later refresh while the list is open (reorders the live list)
        r.Picker.Pick(2);               // the user clicked "Mira"
        Assert.Equal(new EntityId(3), r.Subject);
    }

    [Fact]
    public void Refresh_is_rate_limited_and_follows_a_new_selection()
    {
        var r = new Rig();
        r.Caption(); r.Caption(); r.Caption();
        Assert.Equal(1, r.Reads);
        r.Subject = new EntityId(3);
        Assert.Equal("Mira", r.Caption());
        Assert.Equal(2, r.Reads);
        r.Now += PersonPicker.RefreshMs;
        r.Caption();
        Assert.Equal(3, r.Reads);
    }

    [Fact]
    public void Steps_follow_the_list_order_and_wrap()
    {
        var r = new Rig();
        r.Picker.Step(1);
        Assert.Equal(new EntityId(2), r.Subject);
        r.Picker.Step(1);
        Assert.Equal(new EntityId(3), r.Subject);
        r.Picker.Step(1);
        Assert.Equal(new EntityId(1), r.Subject);
        r.Picker.Step(-1);
        Assert.Equal(new EntityId(3), r.Subject);
    }

    [Theory]
    [InlineData("Celia", "Celia")]
    [InlineData("<b>Zed", "<noparse><</noparse>b>Zed")]
    [InlineData("a</noparse><color=red>", "a<noparse><</noparse>/noparse><noparse><</noparse>color=red>")]
    public void Names_cannot_open_rich_text_tags(string name, string expected) =>
        Assert.Equal(expected, Plugin.EscapePickerName(name));

    [Fact]
    public void A_plain_name_is_not_copied()
    {
        const string name = "Celia";
        Assert.Same(name, Plugin.EscapePickerName(name));
    }

    [Fact]
    public void An_idle_caption_reuses_the_same_string()
    {
        var r = new Rig { Subject = new EntityId(2) };
        Assert.Same(r.Caption(), r.Caption());
    }

    private sealed record Summon(EntityId Id, long CharId, string Name, SummonState State, string? FailReason = null) : ISummonedInfo;

    private static Summon Ready(int serial, string name) => new(SummonIds.FromSerial(serial), 76 + serial, name, SummonState.Ready);

    // Summoned people (fw 2.38, approved prototype ps-summon-player.html): right after you (user request 2026-12-24), ready
    // ones only, no distance; a selected summon is never re-listed as a "far pick".
    [Fact]
    public void Ready_summons_come_right_after_you_and_can_be_selected()
    {
        var qeno = new Summon(SummonIds.FromSerial(1), 77, "Qeno", SummonState.Ready);
        var r = new Rig { Subject = qeno.Id };
        r.Summons.Add(qeno);
        r.Summons.Add(new Summon(SummonIds.FromSerial(2), 78, "Aonnml", SummonState.Loading));
        Assert.Equal(new[] { "You", "Qeno -1m", "Celia 3m", "Mira 6m" }, r.Open());
        Assert.Equal(1, r.Picker.Selected());
        Assert.Equal("Qeno", r.Caption());
    }

    [Fact]
    public void Several_summons_keep_their_order_oldest_first_and_the_selection_follows()
    {
        var r = new Rig { Subject = SummonIds.FromSerial(2) };
        r.Summons.Add(Ready(1, "Qeno"));
        r.Summons.Add(Ready(2, "Aonnml"));
        Assert.Equal(new[] { "You", "Qeno -1m", "Aonnml -1m", "Celia 3m", "Mira 6m" }, r.Open());
        Assert.Equal(2, r.Picker.Selected());
        r.Subject = new EntityId(2);   // a nearby person, now below the summons
        r.Open();
        Assert.Equal(3, r.Picker.Selected());
        r.Picker.Pick(4);
        Assert.Equal(new EntityId(3), r.Subject);
        r.Subject = EntityId.None;
        r.Open();
        Assert.Equal(0, r.Picker.Selected());
    }

    [Fact]
    public void A_far_pick_comes_after_the_summons()
    {
        var r = new Rig { Subject = new EntityId(9), Known = new PersonInfo(new EntityId(9), "Dax", PersonKind.Player, 58f) };
        r.Summons.Add(Ready(1, "Qeno"));
        r.Summons.Add(Ready(2, "Aonnml"));
        Assert.Equal(new[] { "You", "Qeno -1m", "Aonnml -1m", "Dax 58m", "Celia 3m", "Mira 6m" }, r.Open());
        Assert.Equal(3, r.Picker.Selected());
        Assert.Equal("Dax", r.Caption());
    }

    [Fact]
    public void Steps_go_you_then_summons_then_nearby()
    {
        var r = new Rig();
        r.Summons.Add(Ready(1, "Qeno"));
        r.Summons.Add(Ready(2, "Aonnml"));
        var seen = new List<EntityId>();
        for (var i = 0; i < 5; i++) { r.Picker.Step(1); seen.Add(r.Subject); }
        Assert.Equal(new[] { SummonIds.FromSerial(1), SummonIds.FromSerial(2), new EntityId(2), new EntityId(3), new EntityId(1) }, seen);
        r.Subject = new EntityId(2);
        r.Picker.Step(-1);
        Assert.Equal(SummonIds.FromSerial(2), r.Subject);
    }

    [Fact]
    public void A_released_summon_leaves_the_list_once_invalidated()
    {
        var qeno = new Summon(SummonIds.FromSerial(1), 77, "Qeno", SummonState.Ready);
        var r = new Rig { Subject = qeno.Id };
        r.Summons.Add(qeno);
        Assert.Equal(4, r.Open().Count);
        r.Summons.Clear();
        r.Picker.Invalidate();
        Assert.Equal(new[] { "You", "Celia 3m", "Mira 6m" }, r.Open());
        Assert.Equal(0, r.Picker.Selected());
    }

    // The summoned row hands its summon to the text (portrait + ✕ send-away); nearby rows never carry one.
    [Fact]
    public void Only_the_summoned_row_carries_its_summon()
    {
        var qeno = new Summon(SummonIds.FromSerial(1), 77, "Qeno", SummonState.Ready);
        var r = new Rig();
        r.Summons.Add(qeno);
        var tagged = new List<string>();
        foreach (var row in r.Picker.Rows()) tagged.Add(row.Tag ?? "-");
        Assert.Equal(new[] { "-", "Qeno", "-", "-" }, tagged);
    }

    // The same player summoned twice (2026-12-15): rows and the closed pill use the plugin's display name ("Qeno #2").
    [Fact]
    public void Summoned_rows_show_the_display_name_from_the_port()
    {
        var a = new Summon(SummonIds.FromSerial(1), 77, "Qeno", SummonState.Ready);
        var b = new Summon(SummonIds.FromSerial(2), 77, "Qeno", SummonState.Ready);
        var r = new Rig(s => s.Name + " #" + (s.Id == a.Id ? 1 : 2)) { Subject = b.Id };
        r.Summons.Add(a);
        r.Summons.Add(b);
        Assert.Equal(new[] { "You", "Qeno #1 -1m", "Qeno #2 -1m", "Celia 3m", "Mira 6m" }, r.Open());
        Assert.Equal("Qeno #2", r.Caption());
    }
}
