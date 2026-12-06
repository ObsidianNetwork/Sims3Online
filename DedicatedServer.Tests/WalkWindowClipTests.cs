using SimsOnline.Presentation;

namespace SimsOnline.DedicatedServer.Tests;

// The walk window plays the record to its end unless a clip moves or turns the copy (WalkTrack.WindowYieldsToClip,
// docs/design/copy-walk-end-facing.md). Suite 13 two-chairs: the replayed standing idle closed the window before the
// server's turn to the chair was shown, and the sit left the copy 0.70 m off.
internal static partial class Program
{
    [Test("WalkTrack.WindowYieldsOnlyToAClipThatMovesOrTurnsTheCopy")]
    private static void WalkTrackWindowYieldsOnlyToAClipThatMovesOrTurnsTheCopy()
    {
        const double hold = 3000.0;
        Assert(!WalkTrack.WindowYieldsToClip(100.0, hold, 0f, 0f),
            "two-chairs: the idle replayed (stream animating) but the copy is where the window left it: the record goes on");
        Assert(!WalkTrack.WindowYieldsToClip(100.0, hold, 0.001f, 0.1f), "float rounding of the window's own writes is not a clip");
        Assert(WalkTrack.WindowYieldsToClip(100.0, hold, 0f, 0.4f),
            "two-families-home: the chair clip turned the root 0.4 deg past the record's facing: the clip owns the copy");
        Assert(WalkTrack.WindowYieldsToClip(100.0, hold, 0.02f, 0f), "a clip's root motion moved the copy 2 cm: the clip owns it");
        Assert(!WalkTrack.WindowYieldsToClip(5000.0, hold, 0.5f, 30f), "no clip for longer than the hold: nothing to yield to");
        Assert(!WalkTrack.WindowYieldsToClip(-1.0, hold, 0.5f, 30f), "never animated: nothing to yield to");
        Assert(WalkTrack.RecordYieldsToClip(100.0, hold), "the standing facing keeps the plain rule");
    }
}
