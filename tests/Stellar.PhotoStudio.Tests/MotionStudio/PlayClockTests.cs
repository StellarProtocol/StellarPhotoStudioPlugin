using Stellar.PhotoStudio.Songs;
using Xunit;

namespace Stellar.PhotoStudio.Tests.MotionStudio;

public sealed class PlayClockTests
{
    [Fact]
    public void Shared_time_wraps_with_loop_and_holds_the_end_without()
    {
        Assert.Equal(2f, PlayClock.SharedT(12f, 10f, loop: true), 3);
        Assert.Equal(10f, PlayClock.SharedT(12f, 10f, loop: false), 3);
        Assert.Equal(0f, PlayClock.SharedT(5f, 0f, loop: true));
    }

    [Fact]
    public void A_swapped_clip_joins_at_the_current_absolute_time()
    {
        // Part starts at frame 300 (10 s at 30 fps); 4 s in → absolute 14 s. The new clip covers frames 300..900 (20 s).
        float abs = 300 / 30f + 4f;
        float norm = PlayClock.Norm(abs, clipStart: 300, clipFps: 30f, clipLength: 20f);
        Assert.Equal(0.2f, norm, 4);
        // A 60 fps file of the same part: frames 600..1800, same seconds → same normTime.
        Assert.Equal(norm, PlayClock.Norm(abs, clipStart: 600, clipFps: 60f, clipLength: 20f), 4);
    }

    [Fact]
    public void A_shorter_clip_holds_its_last_pose()
    {
        // Clip of 3 s from frame 300; shared time already 14 s absolute → past its end.
        Assert.Equal(1f, PlayClock.Norm(14f, clipStart: 300, clipFps: 30f, clipLength: 3f));
    }

    [Fact]
    public void Group_part_maps_to_the_file_rate_and_is_cut_to_its_length()
    {
        PlayClock.FilePart(groupStart: 300, groupEnd: 900, groupFps: 30, fileFps: 60, fileLast: 5000, out int s, out int e);
        Assert.Equal((600, 1800), (s, e));
        PlayClock.FilePart(300, 900, 30, 30, fileLast: 450, out s, out e);
        Assert.Equal((300, 450), (s, e));
        PlayClock.FilePart(300, 900, 30, 30, fileLast: 100, out s, out e);   // file ends before the part starts
        Assert.Equal((99, 100), (s, e));
    }

    [Fact]
    public void A_seek_re_anchors_the_clock_to_the_dropped_time_and_keeps_loop()
    {
        float now = 100f;
        float t0 = PlayClock.AnchorFor(now, 7.5f);
        Assert.Equal(7.5f, PlayClock.SharedT(now - t0, 10f, loop: true), 3);
        Assert.Equal(1.5f, PlayClock.SharedT(now + 4f - t0, 10f, loop: true), 3);    // plays on and wraps
        Assert.Equal(10f, PlayClock.SharedT(now + 4f - t0, 10f, loop: false), 3);    // plays on and holds the end
    }
}
