using CinemaGuard.Core.Ffmpeg;
using CinemaGuard.Core.Pipeline;
using CinemaGuard.Core.Settings;

namespace CinemaGuard.Core.Tests;

public class FileProgressTests
{
    [Fact]
    public void WeighsStepsByTheirExpectedTime()
    {
        var progress = new FileProgress();
        progress.Plan("audio", 10);
        progress.Plan("transcribe", 60);
        progress.Plan("encode", 30);

        progress.Complete("audio");
        Assert.Equal(10, progress.Percent, 3);

        progress.Report("transcribe", 0.5);
        Assert.Equal(40, progress.Percent, 3);
    }

    [Fact]
    public void NeverGoesBackWhenAStepIsAdded()
    {
        var progress = new FileProgress();
        progress.Plan("encode", 50);
        progress.Plan("audio", 50);
        progress.Complete("audio");
        Assert.Equal(50, progress.Percent, 3);

        progress.Plan("channel:FL", 100);
        Assert.Equal(50, progress.Percent, 3);
    }

    [Fact]
    public void DroppingAnUnusedStepMovesForward()
    {
        var progress = new FileProgress();
        progress.Plan("audio", 25);
        progress.Plan("channel:FL", 50);
        progress.Plan("encode", 25);
        progress.Complete("audio");

        progress.Drop("channel:FL");
        Assert.Equal(50, progress.Percent, 3);
    }

    [Fact]
    public void StopsShortOfOneHundredUntilThePipelineFinishes()
    {
        var progress = new FileProgress();
        progress.Plan("encode", 30);
        progress.Complete("encode");

        Assert.True(progress.Percent < 100);
    }

    [Fact]
    public void IgnoresReportsForUnplannedSteps()
    {
        var progress = new FileProgress();
        progress.Plan("encode", 30);
        progress.Report("audio", 1);

        Assert.Equal(0, progress.Percent, 3);
    }

    [Fact]
    public void AudioExtractionWritesProgress()
    {
        var arguments = FfmpegCommands.ExtractAudio16k("in.mkv", 0, DownmixMode.Plain, "5.1", "out.wav");
        Assert.Equal("pipe:1", ArgList.Next(arguments, "-progress"));

        var channels = FfmpegCommands.ExtractChannels16k("in.mkv", 0, [("FL", "fl.wav")], 2.5);
        Assert.Equal("pipe:1", ArgList.Next(channels, "-progress"));
    }

    [Fact]
    public void EveryChannelIsExtractedInOneRead()
    {
        var arguments = FfmpegCommands.ExtractChannels16k("in.mkv", 1, [("FC", "fc.wav"), ("FL", "fl.wav"), ("SR", "sr.wav")], 2.5);

        Assert.Single(arguments, argument => argument == "-i");
        Assert.Equal(
            "[0:a:1]asplit=3[s0][s1][s2];[s0]pan=mono|c0=FC,volume=2.5[o0];[s1]pan=mono|c0=FL,volume=2.5[o1];[s2]pan=mono|c0=SR,volume=2.5[o2]",
            ArgList.Next(arguments, "-filter_complex"));

        // Each branch to its own 16 kHz wav.
        Assert.Equal(["[o0]", "[o1]", "[o2]"], arguments.Where((_, i) => i > 0 && arguments[i - 1] == "-map"));
        Assert.Equal(["fc.wav", "fl.wav", "sr.wav"], arguments.Where(argument => argument.EndsWith(".wav", StringComparison.Ordinal)));
        Assert.Equal(3, arguments.Count(argument => argument == "16000"));
    }

    [Fact]
    public void OneChannelNeedsNoSplit()
    {
        var arguments = FfmpegCommands.ExtractChannels16k("in.mkv", 0, [("FC", "fc.wav")], 2.5);
        Assert.Equal("[0:a:0]pan=mono|c0=FC,volume=2.5[o0]", ArgList.Next(arguments, "-filter_complex"));
    }

    [Fact]
    public void ListenToChannelsMakesEveryClipInOneRead()
    {
        var arguments = FfmpegCommands.ChannelPreviews("in.mkv", 0, [("FC", "fc.wav"), (null, "mix.wav")], 600, 20);

        Assert.Equal("600", ArgList.Next(arguments, "-ss"));
        Assert.Equal("20", ArgList.Next(arguments, "-t"));
        Assert.Equal("[0:a:0]asplit=2[s0][s1];[s0]pan=stereo|c0=FC|c1=FC[o0];[s1]aformat=channel_layouts=stereo[o1]",
            ArgList.Next(arguments, "-filter_complex"));
    }
}
