using CinemaGuard.Core.Intervals;
using CinemaGuard.Core.Media;
using CinemaGuard.Core.Phonon;
using CinemaGuard.Core.Pipeline;
using CinemaGuard.Core.Subtitles;

namespace CinemaGuard.Core.Tests;

public class GuidedSpeechTests
{
    private static HitCollectorOptions Options() => new(["JESUS"], ["FUCK", "SHIT"], 500, 500, 150, 250);

    private static Cue Cue(double start, double end, string text) => new() { StartSeconds = start, EndSeconds = end, Text = text };

    [Fact]
    public void WindowsCoverOnlyTheLinesWithFilteredWordsPadded()
    {
        var cues = new List<Cue>
        {
            Cue(10, 12, "Good morning."),
            Cue(100, 102, "What the fuck?"),
            Cue(200, 201, "Jesus."),
            Cue(300, 302, "Oh f***, run!"),
            Cue(400, 402, "Nice weather."),
        };

        var windows = GuidedSpeech.ForSubtitles(cues, Options(), 3600);

        Assert.Equal([new AudioWindow(98, 104), new AudioWindow(198, 203), new AudioWindow(298, 304)], windows);
    }

    [Fact]
    public void ThePaddingIsTheSettings()
    {
        var cues = new List<Cue> { Cue(100, 102, "What the fuck?") };

        Assert.Equal([new AudioWindow(95, 107)], GuidedSpeech.ForSubtitles(cues, Options(), 3600, 5));
        Assert.Equal(5, GuidedSpeech.PadSeconds(new Settings.AppSettings { SubtitleGuidedPadMs = 5000 }));
    }

    [Fact]
    public void NearbyWindowsJoinAndStayInsideTheAudio()
    {
        var windows = GuidedSpeech.Merge(
            [new AudioWindow(-1, 3), new AudioWindow(3.5, 6), new AudioWindow(20, 25), new AudioWindow(98, 105)], 100);

        Assert.Equal([new AudioWindow(0, 6), new AudioWindow(20, 25), new AudioWindow(98, 100)], windows);
    }

    [Fact]
    public void WordsComeBackOnTheFilmsTimelineAndGuessesInTheSilenceAreDropped()
    {
        var path = Path.Combine(Path.GetTempPath(), $"cg-guided-{Guid.NewGuid():N}.wav");
        var joined = path + ".joined.wav";

        try
        {
            WriteWav(path, 16000, 60);

            WindowMap map;
            using (var reader = new MonoWavReader(path))
                map = GuidedSpeech.WriteJoined(reader, [new AudioWindow(10, 14), new AudioWindow(40, 43)], joined);

            // 4 s, 1 s of silence, 3 s.
            Assert.Equal(8, map.JoinedSeconds, 3);
            Assert.Equal(0, map.Pieces[0].JoinedStart, 3);
            Assert.Equal(5, map.Pieces[1].JoinedStart, 3);

            using (var reader = new MonoWavReader(joined))
            {
                Assert.Equal(16000, reader.SampleRate);

                // The joined wav holds the source's own samples: 10 s into the source is its first sample.
                using var source = new MonoWavReader(path);
                Assert.Equal(source.Read(10, 10.01), reader.Read(0, 0.01));
                Assert.Equal(source.Read(40, 40.01), reader.Read(5, 5.01));
                Assert.All(reader.Read(4.1, 4.9), sample => Assert.Equal(0f, sample));
            }

            var transcript = new PhononResult
            {
                Segments =
                [
                    new PhononSegment { Start = 0.5, End = 6.5, Text = "what the fuck thank you go" },
                ],
                Words =
                [
                    new PhononWord { Start = 1.0, End = 1.3, Text = "what" },
                    new PhononWord { Start = 2.0, End = 2.4, Text = "fuck" },
                    new PhononWord { Start = 4.3, End = 4.7, Text = "thank" },
                    new PhononWord { Start = 6.0, End = 6.4, Text = "go" },
                ],
            };

            var mapped = map.MapBack(transcript);

            Assert.Equal(["what", "fuck", "go"], mapped.Words.Select(word => word.Text));
            Assert.Equal(12.0, mapped.Words[1].Start, 3);
            Assert.Equal(12.4, mapped.Words[1].End, 3);
            Assert.Equal(41.0, mapped.Words[2].Start, 3);

            // The sentence that ran over the silence is split at it.
            Assert.Equal(2, mapped.Segments.Count);
            Assert.Equal(10.5, mapped.Segments[0].Start, 3);
            Assert.Equal(14.0, mapped.Segments[0].End, 3);
            Assert.Equal(40.0, mapped.Segments[1].Start, 3);
            Assert.Equal(41.5, mapped.Segments[1].End, 3);
            Assert.Equal("go", mapped.Segments[1].Text);
        }
        finally
        {
            File.Delete(path);
            File.Delete(joined);
        }
    }

    [Fact]
    public void SeveralChannelsShareOneCallAndEachGetsBackOnlyItsOwnWords()
    {
        var left = Path.Combine(Path.GetTempPath(), $"cg-guided-{Guid.NewGuid():N}-FL.wav");
        var right = Path.Combine(Path.GetTempPath(), $"cg-guided-{Guid.NewGuid():N}-FR.wav");
        var joined = left + ".joined.wav";

        try
        {
            WriteWav(left, 16000, 60);
            WriteWav(right, 16000, 60);

            WindowMap map;
            using (var fl = new MonoWavReader(left))
            using (var fr = new MonoWavReader(right))
            {
                IReadOnlyList<AudioWindow> windows = [new AudioWindow(10, 14)];
                map = GuidedSpeech.WriteJoined([("FL", fl, windows), ("FR", fr, windows)], joined);
            }

            // FL 0-4 s, silence, FR 5-9 s.
            Assert.Equal(9, map.JoinedSeconds, 3);

            var transcript = new PhononResult
            {
                Segments = [new PhononSegment { Start = 1, End = 2, Text = "fuck" }, new PhononSegment { Start = 6, End = 7, Text = "shit" }],
                Words = [new PhononWord { Start = 1, End = 2, Text = "fuck" }, new PhononWord { Start = 6, End = 7, Text = "shit" }],
            };

            var fromLeft = map.MapBack(transcript, "FL");
            var fromRight = map.MapBack(transcript, "FR");

            Assert.Equal("fuck", Assert.Single(fromLeft.Words).Text);
            Assert.Equal(11, fromLeft.Words[0].Start, 3);
            Assert.Equal("shit", Assert.Single(fromRight.Words).Text);
            Assert.Equal(11, fromRight.Words[0].Start, 3);
            Assert.Equal("shit", Assert.Single(fromRight.Segments).Text);
        }
        finally
        {
            File.Delete(left);
            File.Delete(right);
            File.Delete(joined);
        }
    }

    [Fact]
    public void AWordTheGuidedPassHeardIsTimedByItAndOneItMissedFallsBackToTheSubtitle()
    {
        var cues = new List<Cue> { Cue(100, 102, "What the fuck?"), Cue(200, 202, "Oh shit.") };
        var heard = new PhononResult
        {
            Segments = [new PhononSegment { Start = 100.1, End = 101.6, Text = "What the fuck?" }],
            Words =
            [
                new PhononWord { Start = 100.1, End = 100.4, Text = "What" },
                new PhononWord { Start = 100.5, End = 100.7, Text = "the" },
                new PhononWord { Start = 101.2, End = 101.6, Text = "fuck?" },
            ],
        };

        var hits = HitCollector.Collect(Options(), 3600, 0, heard, null, cues, null, alignSubtitles: true, partialTranscript: true);

        Assert.Null(hits.Alignment);
        Assert.False(hits.Fit.Accepted);
        Assert.Contains(hits.Hits, hit => hit.Label == "FUCK" && hit.Source == HitSource.English);
        Assert.DoesNotContain(hits.Hits, hit => hit.Label == "FUCK" && hit.Source == HitSource.Subtitle);
        Assert.Contains(hits.Hits, hit => hit.Label == "SHIT" && hit.Source == HitSource.Subtitle);

        Assert.Equal((1, 2), GuidedSpeech.Coverage(hits, cues, Options()));
    }

    [Theory]
    [InlineData(1, 2, false)] // too few words to judge
    [InlineData(2, 4, false)]
    [InlineData(1, 4, true)]
    [InlineData(10, 30, true)]
    [InlineData(20, 30, false)]
    public void SubtitlesLookOutOfStepWhenFewerThanHalfTheirWordsAreHeard(int heard, int total, bool outOfSync) =>
        Assert.Equal(outOfSync, GuidedSpeech.LooksOutOfSync(heard, total));

    [Fact]
    public void ForcedSubtitlesAreTooFewToGuideBy()
    {
        var forced = Enumerable.Range(0, 4).Select(i => Cue(i * 60, i * 60 + 2, "[in German] Hello.")).ToList();
        var full = Enumerable.Range(0, 1200).Select(i => Cue(i * 5, i * 5 + 2, "Hello.")).ToList();

        Assert.True(GuidedSpeech.LooksPartial(forced, 6300));
        Assert.False(GuidedSpeech.LooksPartial(full, 6300));
        Assert.False(GuidedSpeech.LooksPartial(forced, 300)); // a short clip says nothing
    }

    [Fact]
    public void PeekSaysHowMuchWasHeard()
    {
        Assert.Equal("Whisper, only around the subtitles' words: 12 stretches, 0:03:20 of 1:40:00",
            CensorPipeline.DescribeGuidedText("Whisper", 12, 200, 6000));
        Assert.Equal("Whisper, not run: the subtitles have no filtered words (subtitle-guided)",
            CensorPipeline.DescribeGuidedText("Whisper", 0, 0, 6000));
    }

    private static void WriteWav(string path, int rate, int seconds)
    {
        var count = rate * seconds;
        using var writer = new BinaryWriter(File.Create(path));
        writer.Write("RIFF"u8);
        writer.Write(36 + count * 2);
        writer.Write("WAVE"u8);
        writer.Write("fmt "u8);
        writer.Write(16);
        writer.Write((short)1);
        writer.Write((short)1);
        writer.Write(rate);
        writer.Write(rate * 2);
        writer.Write((short)2);
        writer.Write((short)16);
        writer.Write("data"u8);
        writer.Write(count * 2);

        // Never silent, so a silence in the joined wav can only be the gap.
        for (var i = 0; i < count; i++) writer.Write((short)(1 + i % 2000));
    }
}
