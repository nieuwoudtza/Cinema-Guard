using CinemaGuard.Core.Intervals;
using CinemaGuard.Core.Phonon;
using CinemaGuard.Core.Pipeline;
using CinemaGuard.Core.Subtitles;

namespace CinemaGuard.Core.Tests;

public class SubtitleSyncTests
{
    /// <summary>A film's subtitles: a line every 18 seconds for an hour and a half, each with its own words.</summary>
    private static List<Cue> Film(int lines = 300) =>
        Enumerable.Range(0, lines)
            .Select(i => new Cue { StartSeconds = 30 + i * 18.0, EndSeconds = 33 + i * 18.0, Text = $"<i>Alpha{i} bravo{i} charlie{i} delta</i>" })
            .ToList();

    /// <summary>What the speech model hears when each line's speech starts at <paramref name="spoken"/>(the line's time).</summary>
    private static PhononResult Heard(IEnumerable<Cue> cues, Func<double, double> spoken) => new()
    {
        Words = cues.SelectMany(cue =>
        {
            var start = spoken(cue.StartSeconds);
            return SubtitleFormatter.FormatCue(cue.Text).Split(' ')
                .Select((word, index) => new PhononWord { Start = start + index * 0.35, End = start + index * 0.35 + 0.3, Text = word.ToLowerInvariant() + (index == 3 ? "." : string.Empty) });
        }).OrderBy(word => word.Start).ToList(),
    };

    [Fact]
    public void LinesComeUpAsTheirSpeechStarts()
    {
        var cues = Film();
        var fit = SubtitleAligner.FitForSync(cues, Heard(cues, s => s + 1.01));

        Assert.True(fit.Accepted);
        Assert.Equal(1, fit.Slope, 6);
        Assert.Equal(1.01, fit.Intercept, 2);
        Assert.Equal(cues[10].StartSeconds + 1.01, SubtitleSync.Retime(cues, fit)[10].StartSeconds, 2);
    }

    [Fact]
    public void FindsAGapOfMoreThanAMinute()
    {
        var cues = Film();
        var fit = SubtitleAligner.FitForSync(cues, Heard(cues, s => s - 75));

        var (start, end) = SubtitleSync.Shifts(cues, fit);
        Assert.Equal(-75, start, 1);
        Assert.Equal(-75, end, 1);
    }

    [Theory]
    [InlineData(25 / 23.976, 0)]     // made for a 23.976 fps release, the film runs at 25
    [InlineData(23.976 / 25, 40)]
    [InlineData(1.001, -2)]          // 24 against 23.976: 5 s by the end
    public void FindsSubtitlesMadeForAnotherFrameRate(double speed, double offset)
    {
        var cues = Film();
        var fit = SubtitleAligner.FitForSync(cues, Heard(cues, s => s * speed + offset));

        Assert.True(fit.Accepted);
        Assert.Equal(speed, fit.Slope, 4);
        Assert.Equal(3000 * speed + offset, fit.Map(3000), 1);
    }

    [Fact]
    public void FitsFromStretchesOfTheFilmToo()
    {
        var cues = Film();
        var heard = Heard(cues, s => s + 0.8);
        var windows = SubtitleSync.Stretches(cues, 5600);
        heard.Words = heard.Words.Where(word => windows.Any(w => word.Start >= w.Start && word.End <= w.End)).ToList();

        var fit = SubtitleAligner.FitForSync(cues, heard);

        Assert.True(fit.Accepted);
        Assert.Equal(0.8, fit.Intercept, 2);
    }

    [Fact]
    public void RefusesSubtitlesOfAnotherFilm()
    {
        var other = Enumerable.Range(0, 300)
            .Select(i => new Cue { StartSeconds = 30 + i * 18.0, EndSeconds = 33 + i * 18.0, Text = $"Echo{i} foxtrot{i} golf{i} hotel" })
            .ToList();

        var fit = SubtitleAligner.FitForSync(Film(), Heard(other, s => s));

        Assert.False(fit.Accepted);
    }

    [Fact]
    public void AFileInStepIsLeftAlone()
    {
        var cues = Film();
        var fit = SubtitleAligner.FitForSync(cues, Heard(cues, s => s + 0.05));

        Assert.True(SubtitleSync.InStep(SubtitleSync.Shifts(cues, fit)));
        Assert.False(SubtitleSync.InStep((0.3, 0.3)));
        Assert.False(SubtitleSync.InStep((0.0, -4.9)));
    }

    [Fact]
    public void StretchesAreSpreadOverTheFilmWhereTheSpeechIs()
    {
        // Lines every 18 s, and a busy minute (a line every 2 s) in the middle of each tenth of the film.
        var cues = Film();
        for (var part = 0; part < 10; part++)
        {
            var busy = 30 + part * 540 + 240;
            for (var i = 0; i < 30; i++)
                cues.Add(new Cue { StartSeconds = busy + i * 2, EndSeconds = busy + i * 2 + 1.5, Text = $"Busy{part} line{i} here" });
        }

        cues.Sort((a, b) => a.Start.CompareTo(b.Start));
        var windows = SubtitleSync.Stretches(cues, 5600);

        Assert.Equal(SubtitleSync.StretchCount, windows.Count);
        Assert.All(windows, window => Assert.Equal(SubtitleSync.StretchSeconds, window.Duration, 3));
        for (var part = 0; part < 10; part++)
            Assert.InRange(windows[part].Start, 30 + part * 540 + 240 - 18, 30 + part * 540 + 240);
    }

    [Fact]
    public void AShortFileIsHeardWhole()
    {
        var cues = Film(20);
        var window = Assert.Single(SubtitleSync.Stretches(cues, 600));

        Assert.Equal(20, window.Start, 3);
        Assert.Equal(cues[^1].EndSeconds + 10, window.End, 3);
    }

    [Fact]
    public void LinesNeverMoveBeforeTheStart()
    {
        var cues = new List<Cue> { new() { StartSeconds = 1, EndSeconds = 2.5, Text = "Hello" } };
        var moved = Assert.Single(SubtitleSync.Retime(cues, new SyncFit(true, 1, -2, 100, 0.1)));

        Assert.Equal(0, moved.StartSeconds, 3);
        Assert.Equal(0.5, moved.EndSeconds, 3);
        Assert.Equal("Hello", moved.Text);
    }

    [Fact]
    public void SavingKeepsTheOriginalBesideIt()
    {
        var folder = Directory.CreateTempSubdirectory("cg-sync-");
        try
        {
            var path = Path.Combine(folder.FullName, "Movie.srt");
            File.WriteAllText(path, "1\r\n00:00:01,000 --> 00:00:02,000\r\n<i>Hello</i>\r\n");

            var backup = SubtitleSync.Save(path, [new Cue { StartSeconds = 2, EndSeconds = 3, Text = "<i>Hello</i>" }]);

            Assert.Equal(Path.Combine(folder.FullName, "Movie.original.srt"), backup);
            Assert.Contains("00:00:01,000", File.ReadAllText(backup));
            Assert.Contains("00:00:02,000 --> 00:00:03,000", File.ReadAllText(path));
            Assert.Contains("<i>Hello</i>", File.ReadAllText(path));

            // Synced again: the first original stays, the synced file is replaced.
            SubtitleSync.Save(path, [new Cue { StartSeconds = 4, EndSeconds = 5, Text = "Hello" }]);

            Assert.Contains("00:00:01,000", File.ReadAllText(backup));
            Assert.Contains("00:00:04,000", File.ReadAllText(path));
            Assert.Equal(2, folder.GetFiles().Length);
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [Fact]
    public void SyncsTheSelectedFileElseTheOneBesideTheVideo()
    {
        var folder = Directory.CreateTempSubdirectory("cg-sync-");
        try
        {
            var item = new MediaItem(Path.Combine(folder.FullName, "Movie.mkv"));
            Assert.Null(SubtitleSync.FileFor(item));

            File.WriteAllText(item.SidecarPath, string.Empty);
            Assert.Equal(item.SidecarPath, SubtitleSync.FileFor(item));

            var selected = Path.Combine(folder.FullName, "Movie.en.srt");
            File.WriteAllText(selected, string.Empty);
            item.CustomSubtitlePath = selected;
            Assert.Equal(selected, SubtitleSync.FileFor(item));
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [Fact]
    public void SaysHowFarTheLinesMoved()
    {
        var fit = new SyncFit(true, 1, 1.01, 100, 0.1);

        Assert.Equal("Moved 1.0 s later. The old file is kept as Movie.original.srt.",
            new SubtitleSyncResult(SubtitleSyncOutcome.Synced, @"C:\Films\Movie.srt", @"C:\Films\Movie.original.srt", fit, 1.01, 1.01, "x").Describe());

        Assert.Equal("Moved 0.4 s earlier at the start and 5.0 s earlier at the end. The old file is kept as Movie.original.srt.",
            new SubtitleSyncResult(SubtitleSyncOutcome.Synced, @"C:\Films\Movie.srt", @"C:\Films\Movie.original.srt", fit, -0.4, -5, "x").Describe());

        Assert.StartsWith("The subtitles were already in step",
            new SubtitleSyncResult(SubtitleSyncOutcome.AlreadyInSync, @"C:\Films\Movie.srt", null, fit, 0.05, 0.05, "x").Describe());
    }
}
