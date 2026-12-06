using System.Globalization;
using CinemaGuard.Core.Ffmpeg;
using CinemaGuard.Core.Intervals;
using CinemaGuard.Core.Logging;
using CinemaGuard.Core.Media;
using CinemaGuard.Core.Phonon;
using CinemaGuard.Core.Settings;
using CinemaGuard.Core.Speech;
using CinemaGuard.Core.Subtitles;
using CinemaGuard.Core.Tools;

namespace CinemaGuard.Core.Pipeline;

/// <summary>Sync subtitles: the film's subtitle file lined up with its speech, without censoring anything (see <see cref="SubtitleSync"/>).</summary>
public sealed partial class CensorPipeline
{
    private const string SyncStretchesStep = "sync-stretches";
    private const string SyncWholeStep = "sync-whole";

    /// <summary>
    /// Lines the film's subtitle file up with its speech and saves it under its own name, the old file kept as
    /// Movie.original.srt. The speech is a saved transcript when there is one, else a few stretches spread over the film,
    /// else (when those do not match) the whole film. Fails with a <see cref="PipelineException"/> saying why, leaving the
    /// file as it was. The row shows each step; its status and progress in the queue are left as they were.
    /// </summary>
    public async Task<SubtitleSyncResult> SyncSubtitlesAsync(MediaItem item, AppSettings settings, CancellationToken cancellationToken)
    {
        var progress = item.Progress;

        try
        {
            return await SyncAsync(item, settings, cancellationToken);
        }
        finally
        {
            item.Progress = progress;
            Raise(item);
        }
    }

    private async Task<SubtitleSyncResult> SyncAsync(MediaItem item, AppSettings settings, CancellationToken cancellationToken)
    {
        var path = SubtitleSync.FileFor(item)
                   ?? throw new PipelineException("There is no subtitle file to sync. Download subtitles, save the track inside the video as .srt, or select a subtitle file first.");

        if (!string.Equals(Path.GetExtension(path), ".srt", StringComparison.OrdinalIgnoreCase))
            throw new PipelineException($"Only .srt files can be synced, and {Path.GetFileName(path)} is not one.");

        SetStatus(item, "Reading the subtitles");
        var document = SubtitleReader.ReadFile(path);
        var cues = document.Cues;

        if (document.Format != SubtitleFormat.Srt || cues.Count == 0)
            throw new PipelineException($"{Path.GetFileName(path)} has no subtitle lines to sync.");

        if (!File.Exists(item.InputPath)) throw new PipelineException("The video no longer exists.");
        EnsureReadable(item.InputPath);

        var (ffmpeg, ffprobe) = await ResolveToolsAsync(settings, cancellationToken);

        SetStatus(item, "Reading media information");
        var probeResult = await runner.RunAsync(new ProcessSpec(ffprobe, FfmpegCommands.Probe(item.InputPath)), cancellationToken: cancellationToken);

        if (probeResult.Cancelled) throw new OperationCanceledException(cancellationToken);
        if (!probeResult.Success || string.IsNullOrWhiteSpace(probeResult.StdOut))
            throw new PipelineException($"FFprobe could not read the file: {Tail(probeResult.StdErr)}");

        var probe = MediaProbeParser.Parse(probeResult.StdOut, item.InputPath);
        var audio = StreamSelector.SelectAudio(probe, settings.PreferredLanguage)
                    ?? throw new PipelineException("The file has no audio track.");

        item.TouchCache();

        // A transcript an earlier run saved: free, and the whole film.
        var fit = SyncFit.Identity;
        var heardFrom = string.Empty;
        var (saved, _) = LoadCachedTranscripts(item, settings, audio);

        if (saved is { IsEmpty: false })
        {
            fit = SubtitleAligner.FitForSync(cues, saved);
            heardFrom = "the transcript saved from an earlier run";
            LogFit(item, heardFrom, fit);
        }

        if (!fit.Accepted) (fit, heardFrom) = await SyncFromSpeechAsync(item, settings, probe, audio, cues, ffmpeg, cancellationToken);

        if (!fit.Accepted)
            throw new PipelineException("The subtitles could not be matched to the speech, so the file was left as it is. " +
                                        "They may be for another cut of the film, or in a language the speech model does not hear.");

        var shifts = SubtitleSync.Shifts(cues, fit);

        if (SubtitleSync.InStep(shifts))
            return new SubtitleSyncResult(SubtitleSyncOutcome.AlreadyInSync, path, null, fit, shifts.Start, shifts.End, heardFrom);

        SetStatus(item, "Saving the synced subtitles");
        var backup = SubtitleSync.Save(path, SubtitleSync.Retime(cues, fit));

        Log.Info(string.Create(CultureInfo.InvariantCulture,
            $"{item.Stem}: synced {Path.GetFileName(path)} from {heardFrom}: {shifts.Start:+0.00;-0.00} s at the start, {shifts.End:+0.00;-0.00} s at the end; the old file is {Path.GetFileName(backup)}."));

        return new SubtitleSyncResult(SubtitleSyncOutcome.Synced, path, backup, fit, shifts.Start, shifts.End, heardFrom);
    }

    /// <summary>
    /// The fit from the speech model: a few stretches spread over the film first, the whole film when they do not match (or
    /// the stretches would be most of it anyway). A whole-film transcript is saved like a censoring run's, for later runs.
    /// </summary>
    private async Task<(SyncFit Fit, string HeardFrom)> SyncFromSpeechAsync(
        MediaItem item, AppSettings settings, MediaProbe probe, AudioSelection audio, List<Cue> cues, string ffmpeg,
        CancellationToken cancellationToken)
    {
        var pass = SpeechService.Plan(settings).Primary;
        if (speech.Problem(pass, settings) is { } problem) throw new PipelineException(problem);

        using var work = WorkFolder.Create(settings.KeepWorkFiles);
        var features = StepFeatures.ForMedia(item.InputPath, probe, audio);
        var fileProgress = new FileProgress();

        var windows = SubtitleSync.Stretches(cues, probe.DurationSeconds);
        var covered = GuidedSpeech.Covered(windows);
        var stretches = windows.Count > 0 && (probe.DurationSeconds <= 0 || covered < GuidedSpeech.MostOfTheFilm * probe.DurationSeconds);

        fileProgress.Plan(AudioStep, ExpectedExtractSeconds(features));
        if (stretches)
            fileProgress.Plan(SyncStretchesStep, ExpectedTranscribeSeconds(pass, settings,
                features with { DurationSeconds = covered + windows.Count * GuidedSpeech.SilenceSeconds }));
        else
            fileProgress.Plan(SyncWholeStep, ExpectedTranscribeSeconds(pass, settings, features));

        SetStatus(item, "Extracting audio for syncing");
        var wav = work.File("audio16k.wav");
        var extract = await RunFfmpegStepAsync(
            item, fileProgress, AudioStep, ffmpeg,
            FfmpegCommands.ExtractAudio16k(item.InputPath, audio.Ordinal, settings.DialogueDownmix, audio.Stream.ChannelLayout ?? string.Empty, wav),
            StepKind.ExtractAudio, features, null, cancellationToken);

        if (extract.Cancelled) throw new OperationCanceledException(cancellationToken);
        if (!extract.Success) throw new PipelineException($"Could not extract the audio: {Tail(extract.StdErr)}");

        if (stretches)
        {
            var joined = work.File("audio16k-sync.wav");
            WindowMap map;
            using (var reader = new MonoWavReader(wav)) map = GuidedSpeech.WriteJoined(reader, windows, joined);

            var label = $"Syncing: transcribing {windows.Count} stretch{(windows.Count == 1 ? string.Empty : "es")} with {pass.DisplayName}";
            SetStatus(item, label);

            var outcome = await TranscribeStepAsync(
                item, fileProgress, SyncStretchesStep, pass, joined, features with { DurationSeconds = map.JoinedSeconds }, settings,
                line => ShowEngineLine(item, label, line), cancellationToken, recordHistory: false);

            RecordPass(item, pass, outcome);

            var fit = SubtitleAligner.FitForSync(cues, map.MapBack(outcome.Result));
            var heardFrom = $"{windows.Count} stretches of the film ({FormatTime(covered)} of {FormatTime(probe.DurationSeconds)})";
            LogFit(item, heardFrom, fit);

            if (fit.Accepted) return (fit, heardFrom);

            Log.Info($"{item.Stem}: the stretches did not match the subtitles well enough, so the whole film is transcribed.");
            fileProgress.Plan(SyncWholeStep, ExpectedTranscribeSeconds(pass, settings, features));
        }

        var wholeLabel = $"Syncing: transcribing the whole film with {pass.DisplayName}";
        SetStatus(item, wholeLabel);

        var whole = await TranscribeStepAsync(
            item, fileProgress, SyncWholeStep, pass, wav, features, settings, line => ShowEngineLine(item, wholeLabel, line), cancellationToken);

        RecordPass(item, pass, whole);

        // Kept as the film's transcript, as a censoring run keeps it, so censoring it next needs no transcription.
        if (settings.KeepTranscripts && !whole.Result.IsEmpty)
            TranscriptCache.Save(item.CachePathFor(pass.CacheKey),
                TranscriptSource.ForFile(item.InputPath, pass.CacheKey, audio.Ordinal, settings.DialogueDownmix), whole.Result);

        var wholeFit = SubtitleAligner.FitForSync(cues, whole.Result);
        LogFit(item, "the whole film", wholeFit);
        return (wholeFit, "the whole film");
    }

    private static void LogFit(MediaItem item, string heardFrom, SyncFit fit) =>
        Log.Info(fit.Accepted
            ? FormattableString.Invariant($"{item.Stem}: sync fit from {heardFrom}: slope {fit.Slope:0.00000}, offset {fit.Intercept:+0.000;-0.000} s, {fit.Anchors} anchors, median residual {fit.MedianResidual:0.000} s.")
            : FormattableString.Invariant($"{item.Stem}: no sync fit from {heardFrom} ({fit.Anchors} anchors, median residual {fit.MedianResidual:0.000} s)."));
}
