using CinemaGuard.Core.Intervals;
using CinemaGuard.Core.Phonon;
using CinemaGuard.Core.Subtitles;

namespace CinemaGuard.Core.Tests;

/// <summary>The places the owner listened to on 2026-11-22: the subtitles were right each time the model disagreed.</summary>
public class SubtitleConfirmationTests
{
    private static HitCollectorOptions Options() => new(["JESUS"], ["GOD", "FUCK"], 500, 500, 150, 250);

    private static readonly SyncFit InStep = new(true, 1, 0, 50, 0.1);

    private static Cue Cue(double start, double end, string text) => new() { StartSeconds = start, EndSeconds = end, Text = text };

    /// <summary>A word the model heard, padded as FromTranscript pads it.</summary>
    private static Hit Heard(double start, double end, string label = "GOD", HitSource source = HitSource.English) =>
        new(start - 0.15, end + 0.25, label, source, WholeCue: false);

    [Fact]
    public void AWordTheLineOnScreenDoesNotHaveIsNotMuted()
    {
        var cues = new List<Cue>
        {
            Cue(169.958, 171.625, "- Go!\n- Move!"),          // Guarding Stars 0:02:50
            Cue(3877.541, 3880.290, "<i>Godzilla breathed fire,</i>"), // 1:04:37
            Cue(4366.797, 4369.800, "No, no, no, no.\nOh, shit."),
            Cue(4379.244, 4380.549, "We've lost the feed,"),
            Cue(3079.500, 3080.375, "Oh, God."),
        };

        var dropped = new List<SubtitleConfirmation.Dropped>();
        var kept = SubtitleConfirmation.OnScreen(
            [Heard(170.14, 170.94), Heard(3877.14, 3877.70, source: HitSource.Multilingual), Heard(4371.28, 4376.24), Heard(3079.82, 3081.02)],
            cues, InStep, Options(), dropped);

        // The scream between two lines stays, and so does the line's own "God".
        Assert.Equal([4371.28, 3079.82], kept.Select(hit => Math.Round(hit.Start + 0.15, 2)));
        Assert.Equal(2, dropped.Count);
        Assert.Contains("Go!", dropped[0].Reason);
    }

    [Fact]
    public void AFormOfTheWordOnScreenConfirmsIt()
    {
        var options = new HitCollectorOptions(["JESUS"], ["GOD", "GODDAMN", "GODDAM", "FUCK", "FUCKING", "FUCKWITS"], 500, 500, 150, 250);
        var cues = new List<Cue>
        {
            Cue(4764.803, 4767.763, "fuckwits wasted decades of\nyour lives on."), // Becky 1:19:24, heard as "fuck wits"
            Cue(1122.0, 1125.0, "that stretches over half a goddamn century?"), // heard as "god damn"
            Cue(1913.0, 1914.0, "Fuck."),                                         // heard as "fucking"
            Cue(3877.541, 3880.290, "Godzilla breathed fire,"),                   // not a filtered word: no confirmation
        };

        var kept = SubtitleConfirmation.OnScreen(
            [Heard(4764.9, 4765.2, "FUCK"), Heard(1123.5, 1123.8, "GOD"), Heard(1913.1, 1913.5, "FUCKING"), Heard(3877.6, 3877.9, "GOD")],
            cues, InStep, options, []);

        Assert.Equal(["FUCK", "GOD", "FUCKING"], kept.Select(hit => hit.Label));
    }

    [Fact]
    public void GuidedMatchesALineToTheWordWhereItSitsInTheLine()
    {
        // Switzerland 0:19:07: both GODs the model heard touch the line "Oh, God."; the word sits at its end.
        var cues = new List<Cue> { Cue(1148.189, 1150.567, "Oh, God.") };
        var dropped = new List<SubtitleConfirmation.Dropped>();

        var kept = SubtitleConfirmation.MatchLineCounts([Heard(1147.29, 1148.57), Heard(1149.42, 1150.94)], cues, Options(), 2.0, dropped);

        Assert.Equal(1149.42, Math.Round(Assert.Single(kept).Start + 0.15, 2));
    }

    [Fact]
    public void AFullTranscriptKeepsOnlyAsManyOfAWordAsTheLineHasButKeepsScreamsAwayFromIt()
    {
        // Switzerland 0:19:07, full run: both models heard GOD twice around one "Oh, God."; a scream 5 s later has no line.
        var cues = new List<Cue> { Cue(1148.189, 1150.567, "Oh, God.") };
        var dropped = new List<SubtitleConfirmation.Dropped>();

        var kept = SubtitleConfirmation.MatchLineCounts(
            [
                Heard(1147.29, 1148.57), Heard(1149.42, 1150.94),
                Heard(1147.19, 1148.55, source: HitSource.Multilingual), Heard(1149.39, 1150.83, source: HitSource.Multilingual),
                Heard(1155.0, 1156.0),
            ],
            cues, Options(), SubtitleConfirmation.FullReachSeconds, dropped, InStep, keepWithoutLine: true);

        // One per model at the line (each model counted on its own), and the scream.
        Assert.Equal([1149.42, 1149.39, 1155.0], kept.Select(hit => Math.Round(hit.Start + 0.15, 2)));
        Assert.Equal(2, dropped.Count);
    }

    [Fact]
    public void AFullTranscriptIsNotCountedAgainstSubtitlesThatDoNotLineUp()
    {
        var kept = SubtitleConfirmation.MatchLineCounts(
            [Heard(1147.29, 1148.57), Heard(1149.42, 1150.94)], [Cue(1148.189, 1150.567, "Oh, God.")], Options(),
            SubtitleConfirmation.FullReachSeconds, [], SyncFit.Identity, keepWithoutLine: true);

        Assert.Equal(2, kept.Count);
    }

    [Fact]
    public void GuidedTakesAFormOfTheWordAsTheLinesWord()
    {
        var options = new HitCollectorOptions([], ["FUCK", "FUCKING"], 500, 500, 150, 250);

        // Becky 0:08:37: "Ah, fuck." heard as "fucking".
        var kept = SubtitleConfirmation.MatchLineCounts([Heard(517.2, 517.6, "FUCKING")], [Cue(516.603, 517.603, "Ah, fuck.")], options, 2.0, []);

        Assert.Single(kept);
    }

    [Fact]
    public void AMaskedWordOnScreenCountsAsAnyWord()
    {
        var kept = SubtitleConfirmation.OnScreen([Heard(10.5, 10.9, "FUCK")], [Cue(10, 12, "What the f***?")], InStep, Options(), []);
        Assert.Single(kept);
    }

    [Fact]
    public void SubtitlesThatDoNotLineUpWithTheSpeechAreNotTrusted()
    {
        var kept = SubtitleConfirmation.OnScreen([Heard(170.14, 170.94)], [Cue(169.958, 171.625, "- Go!")], SyncFit.Identity, Options(), []);
        Assert.Single(kept);
    }

    [Fact]
    public void GuidedKeepsAsManyOfAWordAsTheLineHasTheNearestOnes()
    {
        // A Talent for Murder 0:19:07: one "Oh, God." on screen, the model heard GOD twice.
        var cues = new List<Cue> { Cue(1148.189, 1150.567, "Oh, God.") };
        var dropped = new List<SubtitleConfirmation.Dropped>();

        var kept = SubtitleConfirmation.MatchLineCounts([Heard(1147.29, 1148.17), Heard(1149.42, 1150.86)], cues, Options(), 2.0, dropped);

        Assert.Equal(1149.42, Math.Round(Assert.Single(kept).Start + 0.15, 2));
        Assert.Equal(1147.29, Math.Round(Assert.Single(dropped).Hit.Start + 0.15, 2));
    }

    [Fact]
    public void GuidedKeepsEveryWordTheLinesHave()
    {
        var cues = new List<Cue> { Cue(10, 12, "God, oh God."), Cue(20, 21, "What the f***?") };

        var kept = SubtitleConfirmation.MatchLineCounts(
            [Heard(10.1, 10.4), Heard(11.2, 11.5), Heard(20.4, 20.7, "FUCK")], cues, Options(), 2.0, []);

        Assert.Equal(3, kept.Count);
    }

    [Fact]
    public void ADroppedWordStillLetsTheSubtitlesWordBeMutedWhereTheLinePutsIt()
    {
        // Guarding Stars 0:51:17: "This is not good" heard as GOD before the line's real "Oh, God."
        var cues = new List<Cue> { Cue(3076.416, 3078.166, "- What are you doing?\n- This is not good."), Cue(3079.5, 3080.375, "Oh, God.") };
        var heard = new PhononResult
        {
            Segments = [new PhononSegment { Start = 3077.0, End = 3081.0, Text = "this is not God oh God" }],
            Words = [new PhononWord { Start = 3077.59, End = 3079.0, Text = "God" }, new PhononWord { Start = 3079.75, End = 3080.2, Text = "God." }],
        };

        var hits = HitCollector.Collect(Options(), 7000, 0, heard, null, cues, null, alignSubtitles: false, partialTranscript: true);

        var god = Assert.Single(hits.Hits, hit => hit.Label == "GOD");
        Assert.Equal(3079.75, god.Start + 0.15, 2);
        Assert.Single(hits.Dropped!);
    }
}
