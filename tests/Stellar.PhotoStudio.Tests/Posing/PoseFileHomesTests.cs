using Stellar.PhotoStudio.Posing;
using Xunit;

namespace Stellar.PhotoStudio.Tests.Posing;

// A pose file worn on the live you moves onto the copy of you once (Posing/PoseFileHomes.cs, Plugin.MmdPose.cs).
public sealed class PoseFileHomesTests
{
    private const long You = 42, Other = 7;

    [Fact]
    public void A_file_on_the_live_you_moves_once_when_a_copy_stands_in()
    {
        var h = new PoseFileHomes();
        h.Worn(You, live: true);
        Assert.False(h.TakeMoveToCopy(You, targetIsCopy: false));   // still posed live: nothing to move
        Assert.True(h.OnLive(You));
        Assert.True(h.TakeMoveToCopy(You, targetIsCopy: true));
        Assert.False(h.OnLive(You));
        Assert.False(h.TakeMoveToCopy(You, targetIsCopy: true));    // a second move / Reset place: already on the copy
    }

    [Fact]
    public void A_file_laid_on_a_copy_never_moves()
    {
        var h = new PoseFileHomes();
        h.Worn(Other, live: false);
        Assert.False(h.OnLive(Other));
        Assert.False(h.TakeMoveToCopy(Other, targetIsCopy: true));
    }

    [Fact]
    public void Taking_the_file_off_forgets_it()
    {
        var h = new PoseFileHomes();
        h.Worn(You, live: true);
        h.Off(You);
        Assert.False(h.TakeMoveToCopy(You, targetIsCopy: true));
        h.Worn(You, live: true);
        h.Clear();
        Assert.False(h.OnLive(You));
    }

    [Fact]
    public void Re_wearing_on_the_copy_clears_the_live_mark()
    {
        var h = new PoseFileHomes();
        h.Worn(You, live: true);
        h.Worn(You, live: false);   // picked again while the copy of you exists
        Assert.False(h.OnLive(You));
        Assert.False(h.TakeMoveToCopy(You, targetIsCopy: true));
    }
}
