using Xunit;

namespace Stellar.PhotoStudio.Tests.MotionStudio;

public sealed class PlayEpochTests
{
    [Fact]
    public void A_token_taken_before_a_stop_is_stale_after_it()
    {
        var e = new PlayEpoch();
        int queued = e.Value;          // a conversion / count-in queued while playing
        Assert.True(e.IsCurrent(queued));
        e.Bump();                      // Stop
        Assert.False(e.IsCurrent(queued));
    }

    [Fact]
    public void A_token_taken_after_the_stop_is_current()
    {
        var e = new PlayEpoch();
        e.Bump();                      // Stop
        int next = e.Value;            // the next Play all queues its work after the stop
        Assert.True(e.IsCurrent(next));
        e.Bump();                      // and the next Stop drops it again
        Assert.False(e.IsCurrent(next));
    }

    [Fact]
    public void Every_bump_returns_the_new_value()
    {
        var e = new PlayEpoch();
        for (int i = 0; i < 3; i++) e.Bump();
        int t = e.Value;
        int after = e.Bump();
        Assert.NotEqual(t, after);
        Assert.Equal(after, e.Value);
        Assert.True(e.IsCurrent(after));
    }
}
