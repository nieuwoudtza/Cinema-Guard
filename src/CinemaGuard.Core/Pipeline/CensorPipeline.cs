using System.Diagnostics;
using System.Globalization;
using CinemaGuard.Core.Ffmpeg;
using CinemaGuard.Core.Intervals;
using CinemaGuard.Core.Logging;
using CinemaGuard.Core.Media;
using CinemaGuard.Core.Phonon;
using CinemaGuard.Core.Settings;
using CinemaGuard.Core.Sources;
using CinemaGuard.Core.Speech;
using CinemaGuard.Core.Subtitles;
using CinemaGuard.Core.Tools;

namespace CinemaGuard.Core.Pipeline;

public sealed class PipelineException(string message) : Exception(message);

/// <summary>
/// One file, end to end. Every step is cancellable, every failure is reported on the item, and the
/// user's input and subtitle files are never touched (except the explicit remove-originals option, after validation).
/// </summary>
public sealed partial class CensorPipeline(IProcessRunner runner, ToolLocator locator, SpeechService speech)
{
    private readonly EmbeddedSubtitleExtractor _extractor = new(runner);

    public event Action<MediaItem>? ItemChanged;

    public Task RunAsync(MediaItem item, AppSettings settings, CancellationToken cancellationToken) =>
        RunAsync(item, settings, scanOnly: false, cancellationToken);

    /// <param name="scanOnly">
    /// Only find the words (Review words before censoring): the file ends <see cref="MediaStatus.Scanned"/>, its
    /// <see cref="MediaItem.Scan"/> held for the review. Otherwise a file holding a scan is censored from it,
    /// and any other file goes end to end.
    /// </param>
    public async Task RunAsync(MediaItem item, AppSettings settings, bool scanOnly, CancellationToken cancellationToken)
    {
        var scan = scanOnly ? null : item.Scan;
        if (scanOnly) item.Scan = null;

        item.Status = MediaStatus.Running;
        item.Progress = 0;
        item.Message = null;
        item.OutputPath = null;
        if (scan is null) item.FallbackNote = null;
        item.StartedAt = DateTimeOffset.Now;
        item.FinishedAt = null;

        // Transcripts an earlier version left beside the video move into the cache; a run keeps its cache fresh.
        item.MoveLegacyFiles();
        item.TouchCache();

        try
        {
            if (scan is not null) await CensorAsync(item, settings, scan, null, cancellationToken);
            else await ExecuteAsync(item, settings, scanOnly, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            item.Status = MediaStatus.Cancelled;
            item.StatusText = "Cancelled";
            item.Message = "Cancelled";
            Log.Info($"{Path.GetFileName(item.InputPath)}: cancelled");
        }
        catch (PipelineException ex)
        {
            Fail(item, ex.Message);
        }
        catch (Exception ex)
        {
            Fail(item, ex.Message);
            Log.Error($"Unexpected failure on {item.InputPath}", ex);
        }
        finally
        {
            // Finished, failed or stopped: without "Keep transcripts" nothing of this file is left behind. A file
            // waiting for the review keeps its transcripts until it is censored: the window that reviews it may be
            // another process than the -start run that scanned it, and finds its words again from them.
            if (!settings.KeepTranscripts && item.Status != MediaStatus.Scanned) item.DeleteCache();

            item.FinishedAt = DateTimeOffset.Now;
            Raise(item);
        }
    }

    private async Task ExecuteAsync(MediaItem item, AppSettings settings, bool scanOnly, CancellationToken cancellationToken)
    {
        var fileProgress = new FileProgress();
        var scan = await FindWordsAsync(item, settings, fileProgress, planCensoring: !scanOnly, cancellationToken);
        if (scan is null) return;

        if (scanOnly)
        {
            HoldScan(item, scan);
            return;
        }

        await CensorAsync(item, settings, scan, fileProgress, cancellationToken);
    }

    /// <summary>
    /// Everything up to the words found: probe, subtitles, transcripts, hits. Null when the file is skipped.
    /// </summary>
    /// <param name="planCensoring">The file is censored straight after, so its progress includes the encode.</param>
    private async Task<ScanResult?> FindWordsAsync(
        MediaItem item, AppSettings settings, FileProgress fileProgress, bool planCensoring, CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();
        SetStatus(item, "Checking the file");

        if (!File.Exists(item.InputPath))
            throw new PipelineException("The input file no longer exists.");

        if (!FileTypes.IsSupportedMedia(Path.GetExtension(item.InputPath)))
            throw new PipelineException($"Unsupported file type '{Path.GetExtension(item.InputPath)}'.");

        var audioFile = FileTypes.IsAudioFile(item.InputPath);

        EnsureReadable(item.InputPath);

        // Checked before the transcript: an FFmpeg too old to mute would otherwise fail only after it.
        var (ffmpeg, ffprobe) = await ResolveToolsAsync(settings, cancellationToken);

        SetStatus(item, "Reading media information");
        var probeResult = await runner.RunAsync(new ProcessSpec(ffprobe, FfmpegCommands.Probe(item.InputPath)),
            cancellationToken: cancellationToken);

        if (probeResult.Cancelled) throw new OperationCanceledException(cancellationToken);
        if (!probeResult.Success || string.IsNullOrWhiteSpace(probeResult.StdOut))
            throw new PipelineException($"FFprobe could not read the file: {Tail(probeResult.StdErr)}");

        var probe = MediaProbeParser.Parse(probeResult.StdOut, item.InputPath);
        item.Probe = probe;

        var audio = StreamSelector.SelectAudio(probe, settings.PreferredLanguage)
                    ?? throw new PipelineException("The file has no audio track.");

        item.Audio = audio;

        // The source's other audio tracks, copied unchanged after the censored one when asked for.
        List<MediaStreamInfo> otherAudio = !audioFile && settings.KeepOtherAudioTracks
            ? probe.AudioStreams.Where(stream => stream.Index != audio.Stream.Index).ToList()
            : [];

        var plan = OutputPathPolicy.Decide(item.InputPath, settings, audio.Stream, otherAudio);
        if (plan.Skip)
        {
            Skip(item, plan.SkipReason ?? "already processed");
            return null;
        }

        if (plan.Error is not null) throw new PipelineException(plan.Error);

        CheckSpace(item, probe, settings);

        // The steps that report progress, weighed by the time they are expected to take on this file (its
        // drive, size, resolution, audio; see RunHistory). The transcription steps are planned once it is
        // known which passes are cached.
        var features = StepFeatures.ForMedia(item.InputPath, probe, audio);
        if (planCensoring) PlanCensoring(fileProgress, settings, audio, features);

        ShowExpected(item, fileProgress);

        using var work = WorkFolder.Create(settings.KeepWorkFiles);

        SetStatus(item, "Looking for subtitles");
        var (subtitleCues, subtitleSource, subtitleDetail) = await LoadSubtitlesAsync(item, probe, settings, ffmpeg, work, cancellationToken);
        item.SubtitleSource = subtitleSource;
        item.SubtitleDetail = subtitleDetail;
        item.RunDetails = [];

        PhononResult? english = null;
        PhononResult? multilingual = null;
        GuidedPass? guided = null;

        if (item.GenerateSubtitles)
        {
            if (WantsGuidedPass(item, settings, audio, probe, subtitleCues) is { } windows)
                guided = await TranscribeGuidedAsync(item, settings, audio, windows, ffmpeg, work, fileProgress, features, cancellationToken);

            if (guided is not null) english = guided.Transcript;
            else (english, multilingual) = await TranscribeAsync(item, settings, probe, audio, ffmpeg, work, fileProgress, features, cancellationToken);
        }
        else
        {
            (english, multilingual) = LoadCachedTranscripts(item, settings, audio);
        }

        List<Cue>? legacyOneWord = null;
        if (english is null && File.Exists(item.OneWordPath))
        {
            legacyOneWord = TryReadSubtitleFile(item.OneWordPath);
            if (legacyOneWord is not null && item.SubtitleSource == "None") item.SubtitleSource = "One-word subtitles";
        }

        // Without a transcript, the generated cues are the last source of hits. With one they would
        // only repeat the transcript's own words, so they are not matched a second time.
        if (english is null && legacyOneWord is null && subtitleCues is null && File.Exists(item.GeneratedPath))
        {
            subtitleCues = TryReadSubtitleFile(item.GeneratedPath);
            if (subtitleCues is not null) item.SubtitleSource = "Generated";
        }

        if (english is null && multilingual is null && subtitleCues is null && legacyOneWord is null)
            throw new PipelineException(item.ExtractSubtitles || !HasTextSubtitleTrack(probe)
                ? "There are no subtitles and no transcript to work from. Tick Generate subtitles for this file, or add a subtitle file."
                : "There are no subtitles and no transcript to work from. Tick Extract subtitles (the video has a subtitle track) or Generate subtitles, or add a subtitle file.");

        // The written/embedded subtitles: the original subtitles, else the generated cues, else the one-word cues.
        var outputCues = subtitleCues;
        if (outputCues is null && english is not null)
        {
            if (File.Exists(item.GeneratedPath)) outputCues = TryReadSubtitleFile(item.GeneratedPath);
            if (outputCues is null && !english.IsEmpty) outputCues = CueBuilder.Build(english, settings.MaxCps);
            if (outputCues is not null && item.SubtitleSource == "None") item.SubtitleSource = "Generated";
        }

        outputCues ??= legacyOneWord;

        SetStatus(item, "Finding filtered words");

        var options = HitCollectorOptions.From(settings);

        HitSet Collect() => HitCollector.Collect(
            options,
            probe.DurationSeconds,
            audio.OffsetSeconds,
            english,
            multilingual,
            subtitleCues,
            legacyOneWord,
            settings.AlignSubtitleFiles,
            partialTranscript: guided is not null,
            trustSubtitlesOnScreen: settings.TrustSubtitlesOnScreen,
            guidedReachSeconds: GuidedSpeech.PadSeconds(settings),
            matchSubtitleCounts: settings.MatchSubtitleWordCounts);

        var hits = Collect();
        string? guidedFallback = null;

        if (guided is not null && guided.Windows.Count > 0)
        {
            var (heard, total) = GuidedSpeech.Coverage(hits, subtitleCues!, options);
            Log.Info($"{item.Stem}: the guided pass heard {heard} of the subtitles' {total} single words.");

            if (GuidedSpeech.LooksOutOfSync(heard, total))
            {
                // The windows missed the speech: the subtitles are out of step with this audio (another cut, another
                // frame rate). The whole film is heard instead, and the subtitles aligned to it as usual.
                Log.Warn($"{item.Stem}: the speech model heard only {heard} of the subtitles' {total} words around their lines; the subtitles look out of step with the audio, so the whole film is transcribed instead.");
                SetStatus(item, "Subtitles out of step: transcribing the whole film");

                guided = null;
                (english, multilingual) = await TranscribeAsync(item, settings, probe, audio, ffmpeg, work, fileProgress, features, cancellationToken);
                hits = Collect();
                guidedFallback = $"the model heard only {heard} of the subtitles' {total} words around their lines (subtitles out of step?), so the whole film was transcribed";
            }
        }

        item.Hits = hits;
        item.SyncFit = hits.Fit;

        if (item.SubtitleDetail is null && item.SubtitleSource != "None")
            item.SubtitleDetail = item.SubtitleSource == "Generated" ? "made from the speech model's transcript" : item.SubtitleSource.ToLowerInvariant();

        item.RunDetails.Add("Subtitles: " + (item.SubtitleDetail ?? "none"));
        item.RunDetails.Add("Speech model: " + (guided is not null
            ? DescribeGuided(settings, guided, probe.DurationSeconds)
            : DescribeTranscript(settings, english, fileProgress.Has(PrimaryPassStep))));
        if (guidedFallback is not null) item.RunDetails.Add("Subtitle-guided speech: " + guidedFallback);
        item.RunDetails.Add("Word matching: " + (guided is not null
            ? "the speech model heard only the stretches around the subtitles' words, so a word it heard is timed by it and one it missed is placed by where it sits in its line"
            : DescribeMatching(settings, hits, english, subtitleCues)));

        var dropped = hits.Dropped ?? [];
        foreach (var word in dropped)
            Log.Info(string.Create(CultureInfo.InvariantCulture,
                $"{item.Stem}: not muted: {word.Hit.Source} heard \"{word.Hit.Label}\" at {FormatTime(word.Hit.Start)} ({word.Hit.Start:0.00} s), but {word.Reason}."));

        if (dropped.Count > 0)
            item.RunDetails.Add($"Subtitle check: {dropped.Count} word{(dropped.Count == 1 ? " the speech model heard was" : "s the speech model heard were")} not muted, as the subtitles say {(dropped.Count == 1 ? "it was" : "they were")} not said " +
                                $"({string.Join(", ", dropped.Take(5).Select(word => $"{FormatTime(word.Hit.Start)} {word.Hit.Label}"))}{(dropped.Count > 5 ? ", …" : string.Empty)})");

        foreach (var word in hits.Trimmed ?? [])
            Log.Info(string.Create(CultureInfo.InvariantCulture,
                $"{item.Stem}: {word.Source} word \"{word.Text}\" at {word.Start:0.000} s ran {word.End - word.Start:0.000} s, to {word.End:0.000}; cut to end at {word.TrimmedEnd:0.000} ({word.Reason})."));

        if (settings.SkipMediaNoSwearing && hits.Ranges.Count == 0)
        {
            Skip(item, "no filtered words");
            return null;
        }

        var occurrences = WordOccurrences.Group(hits.Hits);
        WordOccurrences.Describe(occurrences, english, subtitleCues, hits.CaptionFit ?? hits.Fit);

        return new ScanResult
        {
            Probe = probe,
            Audio = audio,
            SubtitleCues = subtitleCues,
            OutputCues = outputCues,
            English = english,
            Hits = hits,
            Occurrences = occurrences,
            Transcribed = fileProgress.Has(PrimaryPassStep) || fileProgress.Has(SecondPassStep),
            GuidedWindows = guided?.Windows,
            Elapsed = stopwatch.Elapsed,
            SettingsKey = ScanResult.KeyFor(settings),
            Ffmpeg = ffmpeg,
            Ffprobe = ffprobe,
        };
    }

    /// <summary>A scan for the review: the file waits, its words held on it, until Censor.</summary>
    private static void HoldScan(MediaItem item, ScanResult scan)
    {
        var count = scan.Occurrences.Count;

        scan.Reviewed = count == 0;
        item.Scan = scan;
        item.Progress = 100;
        item.Status = MediaStatus.Scanned;
        item.StatusText = item.StatusLabel;
        item.Message = count == 0
            ? "No filtered words were found, so there is nothing to review."
            : $"{count} word{(count == 1 ? string.Empty : "s")} to review: click the word count, untick any to leave in, then press Censor.";
    }

    /// <summary>
    /// Mutes the words <paramref name="scan"/> found, less those the review left in, writes the subtitles and
    /// encodes, validates the output and moves it into place.
    /// </summary>
    /// <param name="foundProgress">This run's progress when it also found the words; null for a held scan, which plans its own.</param>
    private async Task CensorAsync(
        MediaItem item, AppSettings settings, ScanResult scan, FileProgress? foundProgress, CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();
        var probe = scan.Probe;
        var audio = scan.Audio;
        var english = scan.English;
        var subtitleCues = scan.SubtitleCues;
        var outputCues = scan.OutputCues;
        var audioFile = FileTypes.IsAudioFile(item.InputPath);
        var features = StepFeatures.ForMedia(item.InputPath, probe, audio);
        var ffmpeg = scan.Ffmpeg;
        var ffprobe = scan.Ffprobe;
        var fileProgress = foundProgress ?? new FileProgress();

        if (foundProgress is null)
        {
            // The words were found in an earlier run: the file and the tools are checked again, as time has passed.
            SetStatus(item, "Checking the file");

            if (!File.Exists(item.InputPath))
                throw new PipelineException("The input file no longer exists.");

            EnsureReadable(item.InputPath);
            CheckSpace(item, probe, settings);
            (ffmpeg, ffprobe) = await ResolveToolsAsync(settings, cancellationToken);

            PlanCensoring(fileProgress, settings, audio, features);
            ShowExpected(item, fileProgress);
        }

        var otherAudio = !audioFile && settings.KeepOtherAudioTracks
            ? probe.AudioStreams.Where(stream => stream.Index != audio.Stream.Index).ToList()
            : [];

        var plan = OutputPathPolicy.Decide(item.InputPath, settings, audio.Stream, otherAudio);
        if (plan.Skip)
        {
            Skip(item, plan.SkipReason ?? "already processed");
            item.Scan = null;
            return;
        }

        if (plan.Error is not null) throw new PipelineException(plan.Error);

        var outputPath = plan.OutputPath!;
        var partialPath = plan.PartialPath!;

        var vocalsChannels = settings.MuteVocalsOnly ? VocalsChannels(audio) : [];

        void DropVocalsChannels()
        {
            fileProgress.Drop(ChannelsAudioStep);
            fileProgress.Drop(ChannelsStep);
            foreach (var channel in vocalsChannels) fileProgress.Drop(ChannelStep(channel));

            ShowProgress(item, fileProgress);
        }

        // The words the review unticked are left in: their hits go, and the mute ranges are rebuilt without them.
        var hits = WordOccurrences.LeaveIn(scan.Hits, scan.Occurrences, probe.DurationSeconds, audio.OffsetSeconds);
        var leftIn = scan.Occurrences.Where(occurrence => !occurrence.Mute).ToList();
        item.Hits = hits;

        // A held scan censored again after a failed attempt says these once.
        item.RunDetails.RemoveAll(line => line.StartsWith("Left in: ", StringComparison.Ordinal) || line.StartsWith("Audio: ", StringComparison.Ordinal));

        if (leftIn.Count > 0)
        {
            var listed = string.Join(", ", leftIn.Take(5).Select(occurrence => $"{FormatTime(occurrence.Start)} {occurrence.Label}"));
            item.RunDetails.Add($"Left in: {leftIn.Count} word{(leftIn.Count == 1 ? string.Empty : "s")} you unticked in the review ({listed}{(leftIn.Count > 5 ? ", …" : string.Empty)})");
            Log.Info($"{item.Stem}: {leftIn.Count} word(s) left in by the review: {string.Join(", ", leftIn.Select(occurrence => $"{FormatTime(occurrence.Start)} {occurrence.Label}"))}.");
        }

        // A word with no length mutes nothing; say so rather than count it as muted.
        var unmuted = hits.Hits.Where(hit => hit.End - hit.Start < 0.02).ToList();
        foreach (var hit in unmuted)
            Log.Warn(string.Create(CultureInfo.InvariantCulture, $"{item.Stem}: \"{hit.Label}\" at {hit.Start:0.000} s ({hit.Source}) has no length and is not muted."));

        if (settings.SkipMediaNoSwearing && hits.Ranges.Count == 0)
        {
            Skip(item, leftIn.Count > 0 ? "every word was left in" : "no filtered words");
            item.Scan = null;
            return;
        }

        using var work = WorkFolder.Create(settings.KeepWorkFiles);

        item.Language = ResolveLanguage(audio.Stream, outputCues);

        // Subtitle files this run creates next to the video; removed again if the run is cancelled.
        var createdSubtitles = new List<string>();

        var container = plan.Extension == "mp4" ? OutputContainer.Mp4 : OutputContainer.Mkv;
        var notes = new List<string>();

        try
        {
            // An audio file carries no subtitle tracks; its transcript stays in the cache.
            var subtitleInputs = audioFile
                ? []
                : WriteSubtitleFiles(item, settings, hits, scan.Occurrences, outputCues, ReferenceEquals(outputCues, subtitleCues), work, createdSubtitles);

            List<MediaStreamInfo> keptSubtitles = [];

            if (!audioFile)
            {
                var kept = await KeepSourceSubtitlesAsync(item, probe, settings, container, ffmpeg, work, cancellationToken);
                subtitleInputs.AddRange(kept.Forced);
                keptSubtitles = kept.Copied;

                if (kept.LeftOut > 0)
                    notes.Add($"{kept.LeftOut} image subtitle track{(kept.LeftOut == 1 ? " was" : "s were")} left out: MP4 cannot hold them (choose MKV in Settings to keep them).");
            }

            SetStatus(item, "Encoding");

            var ranges = hits.Ranges;
            string? filterScript = null;
            var vocals = false;

            if (ranges.Count > 0)
            {
                vocals = settings.MuteVocalsOnly &&
                         english is not null &&
                         ChannelLayouts.CanSplitVocals(audio.Stream.ChannelLayout);

                if (!vocals) DropVocalsChannels();

                if (vocals)
                {
                    var perChannel = await BuildVocalsRangesAsync(
                        item, settings, probe, audio, hits, scan.Occurrences, subtitleCues, english!, ffmpeg, work, fileProgress, features, scan.GuidedWindows, cancellationToken);

                    if (perChannel.Count == 0)
                    {
                        vocals = false;
                    }
                    else
                    {
                        filterScript = work.File("vocals.txt");
                        VocalsGraphBuilder.Write(
                            filterScript,
                            audio.Ordinal,
                            audio.Stream.ChannelLayout!,
                            ChannelLayouts.ChannelsFor(audio.Stream.ChannelLayout!)!,
                            perChannel,
                            settings.MuteFadeMs / 1000.0);
                    }
                }

                if (!vocals)
                {
                    filterScript = work.File("mute.txt");
                    MuteFilterWriter.Write(filterScript, audio.Ordinal, ranges, settings.MuteFadeMs / 1000.0);
                }

                var whyWhole = WholeTrackReason(settings, audio, english, vocals);
                if (whyWhole is not null) notes.Add($"Muted the whole track at each word: {whyWhole}.");

                item.RunDetails.Add($"Audio: {DescribeAudio(probe, audio)}; " + (vocals
                    ? "only the channels carrying the words were muted"
                    : "the whole track was muted at each word" + (whyWhole is null ? string.Empty : $" ({whyWhole})")));
            }
            else
            {
                item.RunDetails.Add($"Audio: {DescribeAudio(probe, audio)}; nothing to mute, copied unchanged");
                if (settings.MuteVocalsOnly) Log.Info($"{item.Stem}: no filtered words, vocals-only mode not needed.");

                // Nothing to mute: the audio is copied, not re-encoded.
                DropVocalsChannels();
                fileProgress.Plan(EncodeStep, ExpectedEncodeSeconds(features, reencodesAudio: false));
                ShowExpected(item, fileProgress);
            }

            var request = new EncodeRequest
            {
                InputPath = item.InputPath,
                OutputPath = partialPath,
                Probe = probe,
                Audio = audio,
                Ranges = ranges,
                FilterScriptPath = filterScript,
                KeepOriginalAudio = settings.KeepOriginalAudio,
                ForceSameAudioEncoding = settings.ForceSameAudioEncoding,
                Container = container,
                Subtitles = subtitleInputs,
                ExtraAudio = otherAudio,
                ExtraSubtitles = keptSubtitles,
                AudioFileExtension = audioFile ? OutputPathPolicy.AudioFileExtension(item.InputPath) : null,
                Language = item.Language,
                AudioTitle = ranges.Count == 0 ? "Original" : vocals ? "Cinema Guard (Vocals Only)" : "Cinema Guard",
                AspectRatio = settings.AspectRatio,
                AspectRatioWidth = settings.AspectRatioWidth,
                AspectRatioHeight = settings.AspectRatioHeight,
            };

            TryDelete(partialPath);

            // The .partial never outlives a failed, cancelled or crashed attempt.
            var moved = false;

            try
            {
                var encodeArguments = FfmpegCommands.Encode(request);
                Log.Info($"{item.Stem}: ffmpeg {CommandLine.Join(encodeArguments)}");

                var encode = await RunFfmpegStepAsync(
                    item, fileProgress, EncodeStep, ffmpeg, encodeArguments,
                    StepKind.Encode, features with { Reencode = ranges.Count > 0 },
                    encodeProgress => item.StatusText = encodeProgress.Speed is null ? "Encoding" : $"Encoding ({encodeProgress.Speed})",
                    cancellationToken);

                if (encode.Cancelled) throw new OperationCanceledException(cancellationToken);
                if (!encode.Success) throw new PipelineException($"FFmpeg failed: {Tail(encode.StdErr)}");

                if (!File.Exists(partialPath))
                    throw new PipelineException("FFmpeg reported success but wrote no output file.");

                // VLC ignores an MP4 subtitle track's default flag; this is what makes it show the track.
                if (container == OutputContainer.Mp4 && request.ShownSubtitle >= 0)
                {
                    try
                    {
                        if (!Mp4SubtitleFlags.Show(partialPath, request.ShownSubtitle))
                            Log.Warn($"{item.Stem}: the shown subtitle track was not found in the output.");
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        Log.Warn($"{item.Stem}: could not mark the subtitles to be shown: {ex.Message}");
                    }
                }

                SetStatus(item, "Checking the output");

                var validation = await OutputValidator.ValidateAsync(
                    runner, ffprobe, partialPath, probe, request.ExpectedAudioStreams, request.ExpectedSubtitleStreams,
                    cancellationToken, expectVideo: !audioFile);

                if (validation.Cancelled) throw new OperationCanceledException(cancellationToken);
                if (!validation.Ok) throw new PipelineException($"The output is not usable: {validation.Error}");

                fileProgress.Complete(CheckStep);
                ShowProgress(item, fileProgress);

                TryDelete(outputPath);
                File.Move(partialPath, outputPath, overwrite: true);
                moved = true;
            }
            finally
            {
                if (!moved) TryDelete(partialPath);
            }
        }
        catch (OperationCanceledException)
        {
            foreach (var path in createdSubtitles) TryDelete(path);
            throw;
        }

        item.OutputPath = outputPath;
        item.Progress = 100;
        item.Status = MediaStatus.Succeeded;
        item.StatusText = "Done";

        var summary = hits.Ranges.Count == 0
            ? leftIn.Count > 0 ? "Every word was left in; copied without mutes." : "No filtered words were heard; copied without mutes."
            : $"{hits.Hits.Count} filtered word{(hits.Hits.Count == 1 ? string.Empty : "s")} in {hits.Ranges.Count} range{(hits.Ranges.Count == 1 ? string.Empty : "s")}.";

        if (leftIn.Count > 0 && hits.Ranges.Count > 0)
            summary += $" {leftIn.Count} left in by you.";

        if (unmuted.Count > 0)
            summary += $" {unmuted.Count} of them had no length to mute (the log lists them).";

        if (english?.Truncated == true) summary += " The transcript was truncated; some words may be missing.";
        if (item.FallbackNote is not null) summary += " " + item.FallbackNote;
        foreach (var note in notes) summary += " " + note;

        item.Message = summary;
        item.Scan = null;

        // The file's own time: finding the words and censoring them, not the wait for the review between.
        // A subtitle-guided run takes a fraction of the usual time and would skew the estimate for whole runs.
        if (!settings.SubtitleGuidedSpeech)
            RunHistory.Default.Record(StepKind.File, features with { Transcribed = scan.Transcribed }, scan.Elapsed + stopwatch.Elapsed);

        if (settings.DeleteOriginalFiles) DeleteOriginals(item, settings.DeleteOriginalsPermanently);
    }

    /// <summary>The FFmpeg and FFprobe to run, or why there are none that will do.</summary>
    private async Task<(string Ffmpeg, string Ffprobe)> ResolveToolsAsync(AppSettings settings, CancellationToken cancellationToken)
    {
        var choice = await locator.FindSupportedFfmpegAsync(settings, cancellationToken);
        var ffmpeg = choice.Path
                     ?? throw new PipelineException("FFmpeg is not installed. Open Tools and press Set up to install it.");
        if (choice.Problem is not null)
            throw new PipelineException($"{choice.Problem} ({ffmpeg}). " + (string.IsNullOrWhiteSpace(settings.FfmpegPath)
                ? "Open Tools and press Set up to install a current copy."
                : "Choose a newer one in Settings, or clear the FFmpeg path there and press Set up on Tools."));
        var ffprobe = locator.ResolveFfprobe(settings, ffmpeg)
                      ?? throw new PipelineException("FFprobe is not installed. Open Tools and press Set up to install it.");

        return (ffmpeg, ffprobe);
    }

    /// <summary>The censoring steps' share of the file's progress: the encode, the check and the vocals channels (dropped if unused).</summary>
    private void PlanCensoring(FileProgress fileProgress, AppSettings settings, AudioSelection audio, StepFeatures features)
    {
        fileProgress.Plan(EncodeStep, ExpectedEncodeSeconds(features, reencodesAudio: true));
        fileProgress.Plan(CheckStep, StepEstimates.CheckOutput);

        var vocalsChannels = settings.MuteVocalsOnly ? VocalsChannels(audio) : [];
        if (vocalsChannels.Count == 0) return;

        // Every dialogue channel (the centre too: it is read to find its words in the others) in one read of the file.
        fileProgress.Plan(ChannelsAudioStep, ExpectedExtractSeconds(features) * 1.5);

        var pass = SpeechService.Plan(settings).Primary;

        if (settings.SubtitleGuidedSpeech)
        {
            // Heard only around the words, all channels in one call: a rough share until the words are known.
            fileProgress.Plan(ChannelsStep, ExpectedTranscribeSeconds(pass, settings,
                features with { DurationSeconds = features.DurationSeconds * 0.05 * vocalsChannels.Count }));
            return;
        }

        var transcribeSeconds = ExpectedTranscribeSeconds(pass, settings, features);
        foreach (var channel in vocalsChannels) fileProgress.Plan(ChannelStep(channel), transcribeSeconds);
    }

    private static string FormatTime(double seconds) => TimeSpan.FromSeconds(Math.Max(0, seconds)).ToString(@"h\:mm\:ss");

    private async Task<(PhononResult? English, PhononResult? Multilingual)> TranscribeAsync(
        MediaItem item, AppSettings settings, MediaProbe probe, AudioSelection audio, string ffmpeg, WorkFolder work,
        FileProgress fileProgress, StepFeatures features, CancellationToken cancellationToken)
    {
        var layout = audio.Stream.ChannelLayout ?? string.Empty;
        var plan = SpeechService.Plan(settings);
        var primaryPass = plan.Primary;
        var secondPass = plan.Multilingual;

        var source = TranscriptSource.ForFile(item.InputPath, primaryPass.CacheKey, audio.Ordinal, settings.DialogueDownmix);
        var primaryCache = item.CachePathFor(primaryPass.CacheKey);
        var english = settings.AlwaysOverwriteSubtitles ? null : TranscriptCache.Load(primaryCache, source);

        PhononResult? multilingual = null;
        TranscriptSource? multilingualSource = null;

        if (secondPass is not null)
        {
            multilingualSource = TranscriptSource.ForFile(item.InputPath, secondPass.CacheKey, audio.Ordinal, settings.DialogueDownmix);
            if (!settings.AlwaysOverwriteSubtitles)
                multilingual = TranscriptCache.Load(item.CachePathFor(secondPass.CacheKey), multilingualSource);
        }

        var wav = work.File("audio16k.wav");
        var needsAudio = english is null || (secondPass is not null && multilingual is null);

        if (needsAudio) fileProgress.Plan(AudioStep, ExpectedExtractSeconds(features));
        if (english is null) fileProgress.Plan(PrimaryPassStep, ExpectedTranscribeSeconds(primaryPass, settings, features));
        if (secondPass is not null && multilingual is null)
            fileProgress.Plan(SecondPassStep, ExpectedTranscribeSeconds(secondPass, settings, features));

        ShowExpected(item, fileProgress);

        if (needsAudio)
        {
            // Say what is missing before spending minutes on the audio.
            foreach (var pass in plan.Passes)
            {
                if (speech.Problem(pass, settings) is { } problem) throw new PipelineException(problem);
            }

            SetStatus(item, "Extracting audio for transcription");
            var extract = await RunFfmpegStepAsync(
                item, fileProgress, AudioStep, ffmpeg,
                FfmpegCommands.ExtractAudio16k(item.InputPath, audio.Ordinal, settings.DialogueDownmix, layout, wav),
                StepKind.ExtractAudio, features, null, cancellationToken);

            if (extract.Cancelled) throw new OperationCanceledException(cancellationToken);
            if (!extract.Success) throw new PipelineException($"Could not extract the audio: {Tail(extract.StdErr)}");
        }

        if (english is null)
        {
            var label = secondPass is null ? $"Transcribing with {primaryPass.DisplayName}" : "Transcribing (English model)";
            SetStatus(item, label);

            var outcome = await TranscribeStepAsync(
                item, fileProgress, PrimaryPassStep, primaryPass, wav, features, settings,
                line => ShowEngineLine(item, label, line),
                cancellationToken);

            english = outcome.Result;
            TranscriptCache.Save(primaryCache, source, english);

            if (english.Truncated) item.Message = "The transcript was truncated; some words may be missing.";
            RecordPass(item, primaryPass, outcome);
        }

        WriteGenerated(item, english, settings);

        if (secondPass is not null)
        {
            if (multilingual is null)
            {
                SetStatus(item, "Transcribing (multilingual pass)");
                var outcome = await TranscribeStepAsync(
                    item, fileProgress, SecondPassStep, secondPass, wav, features, settings,
                    line => ShowEngineLine(item, "Transcribing (multilingual pass)", line),
                    cancellationToken);

                multilingual = outcome.Result;
                TranscriptCache.Save(item.CachePathFor(secondPass.CacheKey), multilingualSource!, multilingual);
                RecordPass(item, secondPass, outcome);
            }

            item.ForeignSpans = ForeignLanguageReporter.Analyse(english, multilingual);
            SaveLanguageReport(item);
        }

        return (english, multilingual);
    }

    /// <summary>What the subtitle-guided pass heard: its transcript, on the film's timeline, and the stretches it covered.</summary>
    private sealed record GuidedPass(PhononResult Transcript, IReadOnlyList<AudioWindow> Windows);

    /// <summary>
    /// The stretches to transcribe when "Transcribe only around the subtitles' words" applies to this file; null to
    /// transcribe the whole film: the setting is off, there are no subtitles, a whole transcript is already saved
    /// (better, and free), or the subtitles' words are spread over most of the film.
    /// </summary>
    private static List<AudioWindow>? WantsGuidedPass(
        MediaItem item, AppSettings settings, AudioSelection audio, MediaProbe probe, List<Cue>? subtitleCues)
    {
        if (!settings.SubtitleGuidedSpeech) return null;

        if (subtitleCues is not { Count: > 0 })
        {
            Log.Info($"{item.Stem}: no subtitles to guide the speech model, so the whole film is transcribed.");
            return null;
        }

        if (GuidedSpeech.LooksPartial(subtitleCues, probe.DurationSeconds))
        {
            Log.Info($"{item.Stem}: the subtitles have only {subtitleCues.Count} lines (forced or partial?), too few to guide the speech model, so the whole film is transcribed.");
            return null;
        }

        var primary = SpeechService.Plan(settings).Primary;
        if (!settings.AlwaysOverwriteSubtitles &&
            TranscriptCache.Load(item.CachePathFor(primary.CacheKey), TranscriptSource.ForFile(item.InputPath, primary.CacheKey, audio.Ordinal, settings.DialogueDownmix)) is not null)
            return null;

        var windows = GuidedSpeech.ForSubtitles(subtitleCues, HitCollectorOptions.From(settings), probe.DurationSeconds, GuidedSpeech.PadSeconds(settings));

        if (probe.DurationSeconds > 0 && GuidedSpeech.Covered(windows) > GuidedSpeech.MostOfTheFilm * probe.DurationSeconds)
        {
            Log.Info($"{item.Stem}: the subtitles' words are spread over most of the film, so the whole film is transcribed.");
            return null;
        }

        return windows;
    }

    /// <summary>
    /// Transcribes only <paramref name="windows"/>: the audio is extracted as usual, the windows are joined into one
    /// short wav, and the model's words are put back on the film's timeline. Not saved as the file's transcript,
    /// which is a whole one. The multilingual pass, which looks for other languages across the film, is not run.
    /// </summary>
    private async Task<GuidedPass> TranscribeGuidedAsync(
        MediaItem item, AppSettings settings, AudioSelection audio, List<AudioWindow> windows, string ffmpeg, WorkFolder work,
        FileProgress fileProgress, StepFeatures features, CancellationToken cancellationToken)
    {
        if (windows.Count == 0)
        {
            Log.Info($"{item.Stem}: the subtitles have no filtered words, so nothing was transcribed (subtitle-guided).");
            return new GuidedPass(new PhononResult(), windows);
        }

        var pass = SpeechService.Plan(settings).Primary;
        var covered = GuidedSpeech.Covered(windows);
        var guidedFeatures = features with { DurationSeconds = covered + windows.Count * GuidedSpeech.SilenceSeconds };

        fileProgress.Plan(AudioStep, ExpectedExtractSeconds(features));
        fileProgress.Plan(PrimaryPassStep, ExpectedTranscribeSeconds(pass, settings, guidedFeatures));
        ShowExpected(item, fileProgress);

        if (speech.Problem(pass, settings) is { } problem) throw new PipelineException(problem);

        SetStatus(item, "Extracting audio for transcription");
        var wav = work.File("audio16k.wav");
        var extract = await RunFfmpegStepAsync(
            item, fileProgress, AudioStep, ffmpeg,
            FfmpegCommands.ExtractAudio16k(item.InputPath, audio.Ordinal, settings.DialogueDownmix, audio.Stream.ChannelLayout ?? string.Empty, wav),
            StepKind.ExtractAudio, features, null, cancellationToken);

        if (extract.Cancelled) throw new OperationCanceledException(cancellationToken);
        if (!extract.Success) throw new PipelineException($"Could not extract the audio: {Tail(extract.StdErr)}");

        var joined = work.File("audio16k-guided.wav");
        WindowMap map;
        using (var reader = new MonoWavReader(wav)) map = GuidedSpeech.WriteJoined(reader, windows, joined);

        var label = $"Transcribing {windows.Count} subtitle stretch{(windows.Count == 1 ? string.Empty : "es")} with {pass.DisplayName}";
        SetStatus(item, label);

        var outcome = await TranscribeStepAsync(
            item, fileProgress, PrimaryPassStep, pass, joined, guidedFeatures with { DurationSeconds = map.JoinedSeconds }, settings,
            line => ShowEngineLine(item, label, line), cancellationToken, recordHistory: false);

        RecordPass(item, pass, outcome);
        var transcript = map.MapBack(outcome.Result);

        Log.Info(string.Create(CultureInfo.InvariantCulture,
            $"{item.Stem}: subtitle-guided pass: {windows.Count} stretches, {covered:0} s of {features.DurationSeconds:0} s ({(features.DurationSeconds > 0 ? covered / features.DurationSeconds * 100 : 0):0.0} %), {transcript.Words.Count} words heard."));

        return new GuidedPass(transcript, windows);
    }

    internal static string DescribeGuidedText(string names, int stretches, double covered, double duration) =>
        stretches == 0
            ? $"{names}, not run: the subtitles have no filtered words (subtitle-guided)"
            : $"{names}, only around the subtitles' words: {stretches} stretch{(stretches == 1 ? string.Empty : "es")}, {FormatTime(covered)} of {FormatTime(duration)}";

    private static string DescribeGuided(AppSettings settings, GuidedPass guided, double duration) =>
        DescribeGuidedText(SpeechService.Plan(settings).Primary.DisplayName, guided.Windows.Count, GuidedSpeech.Covered(guided.Windows), duration);

    /// <summary>
    /// Generate is unticked: use whatever transcripts this audio already has. The selected model's
    /// caches come first; a transcript from another model still beats none.
    /// </summary>
    internal static (PhononResult? English, PhononResult? Multilingual) LoadCachedTranscripts(MediaItem item, AppSettings settings, AudioSelection audio)
    {
        var plan = SpeechService.Plan(settings);

        TranscriptSource SourceFor(string key) => TranscriptSource.ForFile(item.InputPath, key, audio.Ordinal, settings.DialogueDownmix);

        var english = TranscriptCache.Load(item.CachePathFor(plan.Primary.CacheKey), SourceFor(plan.Primary.CacheKey));
        var multilingual = plan.Multilingual is { } second
            ? TranscriptCache.Load(item.CachePathFor(second.CacheKey), SourceFor(second.CacheKey))
            : null;

        if (english is null)
        {
            foreach (var path in new[] { item.EnglishCachePath, item.TranscriptCachePath, item.MultilingualCachePath })
            {
                english = TranscriptCache.Load(path, SourceFor(plan.Primary.CacheKey), anyModel: true);
                if (english is not null) break;
            }
        }

        return (english, multilingual);
    }

    private static void WriteGenerated(MediaItem item, PhononResult english, AppSettings settings)
    {
        if (english.IsEmpty) return;

        try
        {
            var cues = CueBuilder.Build(english, settings.MaxCps);
            if (cues.Count == 0) return;

            item.EnsureCacheFolder();
            SrtWriter.Write(item.GeneratedPath, cues);

            if (settings.WriteOneWordSrt)
            {
                var words = english.Words
                    .Where(w => w.End > w.Start)
                    .Select(w => new Cue { StartSeconds = w.Start, EndSeconds = w.End, Text = w.Text });

                SrtWriter.Write(item.OneWordPath, words);
            }
        }
        catch (Exception ex)
        {
            Log.Warn($"{item.Stem}: could not write the generated subtitles: {ex.Message}");
        }
    }

    private static void SaveLanguageReport(MediaItem item)
    {
        try
        {
            var json = System.Text.Json.JsonSerializer.Serialize(item.ForeignSpans, new System.Text.Json.JsonSerializerOptions
            {
                WriteIndented = true,
                PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase,
            });

            item.EnsureCacheFolder();
            File.WriteAllText(item.LanguageReportPath, json);
        }
        catch (Exception ex)
        {
            Log.Warn($"{item.Stem}: could not write the language report: {ex.Message}");
        }
    }

    private List<SubtitleInput> WriteSubtitleFiles(
        MediaItem item,
        AppSettings settings,
        HitSet hits,
        IReadOnlyList<WordOccurrence> occurrences,
        List<Cue>? sourceCues,
        bool sourceIsSubtitleFile,
        WorkFolder work,
        List<string> createdFiles)
    {
        var inputs = new List<SubtitleInput>();

        if (!settings.CreatesSubtitles || sourceCues is not { Count: > 0 }) return inputs;

        var cues = sourceCues.Select(c => c.Clone()).ToList();

        // A word the review left in is left readable in its line, found before the lines are retimed below.
        // A subtitle file is placed on the speech by the fit, as for the review; generated cues are already on it.
        var spared = WordOccurrences.SparedInCues(occurrences, cues, sourceIsSubtitleFile ? hits.CaptionFit ?? hits.Fit : SyncFit.Identity);

        // The sync fit maps a subtitle file onto the transcript; generated cues are already on it.
        if (sourceIsSubtitleFile && settings.RetimeOutputSubtitles && hits.Fit.Accepted)
        {
            foreach (var cue in cues)
            {
                cue.StartSeconds = hits.Fit.Map(cue.Start.TotalSeconds);
                cue.EndSeconds = hits.Fit.Map(cue.End.TotalSeconds);
            }
        }

        var basePath = settings.EmbedSubtitles
            ? work.File("subtitles")
            : Path.Combine(item.Folder, item.Stem);

        var fresh = settings.EmbedSubtitles
            ? []
            : new[] { CensoredSubtitleWriter.FullPath(basePath, settings), CensoredSubtitleWriter.CensoredPath(basePath, settings) }
                .Where(path => !File.Exists(path))
                .ToList();

        var result = CensoredSubtitleWriter.Write(cues, basePath, settings, settings.SubtitleOutput, spared);

        if (!settings.EmbedSubtitles)
        {
            createdFiles.AddRange(fresh.Where(path => path == result.FullPath || path == result.CensoredPath));
            return inputs;
        }

        // The track chosen in Settings is shown when the video opens; when only the other one is written, that one.
        var showFull = settings.ShowSubtitles switch
        {
            ShownSubtitles.Full => result.FullPath is not null,
            ShownSubtitles.Censored => result.CensoredPath is null,
            _ => false,
        };
        var showCensored = settings.ShowSubtitles != ShownSubtitles.Off && !showFull;

        if (result.FullPath is not null) inputs.Add(new SubtitleInput(result.FullPath, "Full", item.Language, Shown: showFull));
        if (result.CensoredPath is not null) inputs.Add(new SubtitleInput(result.CensoredPath, "Censored", item.Language, Shown: showCensored));

        return inputs;
    }

    private sealed record KeptSubtitles(List<SubtitleInput> Forced, List<MediaStreamInfo> Copied, int LeftOut);

    /// <summary>
    /// The source's own subtitle tracks that go into the output. A forced text track is masked like the
    /// others and embedded flagged forced; a forced image track cannot be masked, so it is copied. With
    /// "Keep the other subtitle tracks", the rest are copied unchanged. MP4 cannot hold image tracks:
    /// those are counted as left out.
    /// </summary>
    private async Task<KeptSubtitles> KeepSourceSubtitlesAsync(
        MediaItem item, MediaProbe probe, AppSettings settings, OutputContainer container, string ffmpeg, WorkFolder work,
        CancellationToken cancellationToken)
    {
        var forced = new List<SubtitleInput>();
        var copied = new List<MediaStreamInfo>();
        var leftOut = 0;

        var entries = settings.WordsFull.Concat(settings.WordsSingle).ToList();
        var censor = settings.MaskCharacter();

        foreach (var stream in probe.SubtitleStreams)
        {
            var wanted = stream.IsForced ? settings.KeepForcedSubtitles : settings.KeepOtherSubtitles;
            if (!wanted) continue;

            if (stream.IsForced && stream.IsTextSubtitle)
            {
                var extracted = await _extractor.ExtractAsync(ffmpeg, probe, stream, work.File($"forced-{stream.Index}.srt"), cancellationToken);
                var cues = extracted is null ? null : TryReadSubtitleFile(extracted);

                if (cues is not { Count: > 0 })
                {
                    Log.Warn($"{item.Stem}: the forced subtitle track #{stream.Index} could not be read; it is left out.");
                    continue;
                }

                var masked = cues.Select(cue =>
                {
                    var copy = cue.Clone();
                    copy.Text = CensoredSubtitleWriter.Mask(cue.Text, entries, censor, out _);
                    return copy;
                }).ToList();

                var path = work.File($"forced-{stream.Index}-masked.srt");
                SrtWriter.Write(path, masked);

                forced.Add(new SubtitleInput(
                    path,
                    string.IsNullOrWhiteSpace(stream.Title) ? "Forced" : stream.Title,
                    stream.Language ?? item.Language,
                    Forced: true));
                continue;
            }

            if (FfmpegCommands.CanKeepSubtitle(stream, container)) copied.Add(stream);
            else leftOut++;
        }

        return new KeptSubtitles(forced, copied, leftOut);
    }

    private async Task<Dictionary<string, IReadOnlyList<TimeRange>>> BuildVocalsRangesAsync(
        MediaItem item,
        AppSettings settings,
        MediaProbe probe,
        AudioSelection audio,
        HitSet hits,
        IReadOnlyList<WordOccurrence> occurrences,
        List<Cue>? subtitleCues,
        PhononResult english,
        string ffmpeg,
        WorkFolder work,
        FileProgress fileProgress,
        StepFeatures features,
        IReadOnlyList<AudioWindow>? guidedWindows,
        CancellationToken cancellationToken)
    {
        var perChannel = new Dictionary<string, IReadOnlyList<TimeRange>>(StringComparer.Ordinal);
        var leftIn = occurrences.Where(occurrence => !occurrence.Mute).ToList();
        var layout = audio.Stream.ChannelLayout ?? string.Empty;
        var channels = ChannelLayouts.ChannelsFor(layout);
        if (channels is null) return perChannel;

        var options = HitCollectorOptions.From(settings);

        List<Hit> wholeCueHits = [];
        if (subtitleCues is { Count: > 0 })
            wholeCueHits = HitCollector.FromSubtitles(subtitleCues, hits.Fit, options, []).Where(h => h.WholeCue).ToList();

        var dialogueChannels = channels.Where(channel => ChannelLayouts.DialogueChannels.Contains(channel)).ToList();
        var others = dialogueChannels.Where(channel => channel != "FC").ToList();

        // The centre is muted wherever the main pass heard a word. Its audio is read to find the other channels'
        // copies of the dialogue; when it cannot be read, nothing is known about those copies and every
        // dialogue channel is muted with the centre.
        var hasCentre = dialogueChannels.Contains("FC");
        if (hasCentre) perChannel["FC"] = hits.Ranges;

        SetStatus(item, $"Reading the {dialogueChannels.Count} dialogue channels");
        var readers = await ExtractChannelsAsync(item, fileProgress, ffmpeg, audio, dialogueChannels, work, features, cancellationToken);

        try
        {
            readers.TryGetValue("FC", out var centre);

            // A channel that could not be read, or whose copies of the centre cannot be checked, is muted with the centre.
            var known = new List<(string Channel, MonoWavReader Reader)>();
            foreach (var channel in others)
            {
                if (readers.GetValueOrDefault(channel) is { } reader && !(hasCentre && centre is null)) known.Add((channel, reader));
                else
                {
                    perChannel[channel] = hits.Ranges;
                    fileProgress.Drop(ChannelStep(channel));
                }
            }

            ShowProgress(item, fileProgress);

            var pass = SpeechService.Plan(settings).Primary;
            var transcripts = new Dictionary<string, PhononResult>(StringComparer.Ordinal);

            if (settings.SubtitleGuidedSpeech)
            {
                // Only around the words (those found, and the stretches the guided pass heard), and every channel in
                // one call, so the model loads once.
                var windows = GuidedSpeech.Merge(
                    (guidedWindows ?? []).Concat(GuidedSpeech.ForHits(hits.Hits, probe.DurationSeconds, GuidedSpeech.PadSeconds(settings))), probe.DurationSeconds);

                if (windows.Count > 0 && known.Count > 0)
                {
                    SetStatus(item, $"Transcribing the {known.Count} other dialogue channels around the words");

                    try
                    {
                        var joined = work.File("channels-guided.wav");
                        var map = GuidedSpeech.WriteJoined(known.Select(k => ((string?)k.Channel, k.Reader, (IReadOnlyList<AudioWindow>)windows)).ToList(), joined);
                        var joinedFeatures = features with { DurationSeconds = map.JoinedSeconds };

                        fileProgress.Plan(ChannelsStep, ExpectedTranscribeSeconds(pass, settings, joinedFeatures));
                        ShowExpected(item, fileProgress);

                        var result = (await TranscribeStepAsync(
                            item, fileProgress, ChannelsStep, pass, joined, joinedFeatures, settings, null, cancellationToken, recordHistory: false)).Result;

                        foreach (var (channel, _) in known) transcripts[channel] = map.MapBack(result, channel);

                        Log.Info(string.Create(CultureInfo.InvariantCulture,
                            $"{item.Stem}: channels {string.Join(", ", known.Select(k => k.Channel))} heard only around the words, in one call: {windows.Count} stretches, {GuidedSpeech.Covered(windows):0} s each."));
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        // The centre's words they carry are still muted; a word only one of them has is not known.
                        Log.Warn($"{item.Stem}: the other dialogue channels could not be transcribed: {ex.Message}");
                    }
                }

                fileProgress.Complete(ChannelsStep);
                ShowProgress(item, fileProgress);
            }
            else
            {
                var index = 0;
                foreach (var (channel, reader) in known)
                {
                    SetStatus(item, $"Transcribing dialogue channel {++index}/{known.Count} ({channel})");

                    try
                    {
                        transcripts[channel] = (await TranscribeStepAsync(
                            item, fileProgress, ChannelStep(channel), pass, reader.Path, features, settings, null, cancellationToken)).Result;
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        // The centre's words it carries are still muted; a word only this channel has is not known.
                        Log.Warn($"{item.Stem}: channel {channel} could not be transcribed: {ex.Message}");
                        fileProgress.Complete(ChannelStep(channel));
                        ShowProgress(item, fileProgress);
                    }
                }
            }

            foreach (var (channel, reader) in known)
            {
                // The words the main pass heard that this channel also carries, too quietly for its own
                // transcript but loud enough to hear once the centre is muted.
                var channelHits = centre is null ? [] : CentreSpeechHits(hits.Hits, centre, reader);
                var carried = channelHits.Count;

                if (transcripts.TryGetValue(channel, out var transcript))
                {
                    var (trimmed, _) = StretchedWords.Trim(transcript, HitSource.English, subtitleCues, hits.CaptionFit ?? hits.Fit);
                    var heard = HitCollector.FromTranscript(trimmed, HitSource.English, options);

                    // The subtitles check this channel's words as they did the main pass's.
                    var dropped = new List<SubtitleConfirmation.Dropped>();
                    if (subtitleCues is { Count: > 0 })
                    {
                        if (guidedWindows is not null)
                            heard = SubtitleConfirmation.MatchLineCounts(heard, subtitleCues, options, GuidedSpeech.PadSeconds(settings), dropped);
                        else
                        {
                            var fit = hits.CaptionFit ?? SyncFit.Identity;

                            if (settings.TrustSubtitlesOnScreen)
                                heard = SubtitleConfirmation.OnScreen(heard, subtitleCues, fit, options, dropped);

                            if (settings.MatchSubtitleWordCounts)
                                heard = SubtitleConfirmation.MatchLineCounts(
                                    heard, subtitleCues, options, SubtitleConfirmation.FullReachSeconds, dropped, fit, keepWithoutLine: true);
                        }
                    }

                    foreach (var word in dropped)
                        Log.Info(string.Create(CultureInfo.InvariantCulture,
                            $"{item.Stem}: channel {channel}: not muted: heard \"{word.Hit.Label}\" at {word.Hit.Start:0.00} s, but {word.Reason}."));

                    channelHits.AddRange(heard);
                }

                channelHits.AddRange(wholeCueHits);

                // This channel's own transcript hears the words the review left in as well; they stay in here too.
                if (leftIn.Count > 0) channelHits.RemoveAll(hit => WordOccurrences.IsLeftIn(hit, leftIn));

                Log.Info($"{item.Stem}: channel {channel} carries the centre's speech at {carried} of {hits.Hits.Count} words.");

                var ranges = HitCollector.BuildRanges(channelHits, probe.DurationSeconds, audio.OffsetSeconds);
                if (ranges.Count > 0) perChannel[channel] = ranges;
            }
        }
        finally
        {
            foreach (var reader in readers.Values) reader.Dispose();
        }

        return perChannel;
    }

    /// <summary>
    /// The channels as 16 kHz mono wavs, all in one read of the file, opened for reading. A channel missing from the
    /// answer could not be extracted or read (a warning says why).
    /// </summary>
    private async Task<Dictionary<string, MonoWavReader>> ExtractChannelsAsync(
        MediaItem item, FileProgress fileProgress, string ffmpeg, AudioSelection audio, IReadOnlyList<string> channels, WorkFolder work,
        StepFeatures features, CancellationToken cancellationToken)
    {
        var readers = new Dictionary<string, MonoWavReader>(StringComparer.Ordinal);
        if (channels.Count == 0)
        {
            fileProgress.Drop(ChannelsAudioStep);
            return readers;
        }

        var targets = channels.Select(channel => (channel, work.File($"channel-{channel}.wav"))).ToList();
        var extract = await RunFfmpegStepAsync(
            item, fileProgress, ChannelsAudioStep, ffmpeg,
            FfmpegCommands.ExtractChannels16k(item.InputPath, audio.Ordinal, targets, 2.5),
            StepKind.ExtractAudio, features, null, cancellationToken);

        if (extract.Cancelled) throw new OperationCanceledException(cancellationToken);

        if (!extract.Success)
        {
            Log.Warn($"{item.Stem}: the dialogue channels could not be extracted: {Tail(extract.StdErr)}");
            fileProgress.Complete(ChannelsAudioStep);
            ShowProgress(item, fileProgress);
            return readers;
        }

        foreach (var (channel, path) in targets)
        {
            try
            {
                readers[channel] = new MonoWavReader(path);
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
            {
                Log.Warn($"{item.Stem}: channel {channel} could not be read: {ex.Message}");
            }
        }

        return readers;
    }

    /// <summary>The hits whose words <paramref name="channel"/> carries a copy of from the centre (see <see cref="DialogueLeak"/>).</summary>
    internal static List<Hit> CentreSpeechHits(IEnumerable<Hit> hits, MonoWavReader centre, MonoWavReader channel)
    {
        var carried = new List<Hit>();

        foreach (var hit in hits)
        {
            if (hit.End <= hit.Start) continue;

            var centreSamples = centre.Read(hit.Start, hit.End);
            var channelSamples = channel.Read(hit.Start, hit.End);

            if (DialogueLeak.CarriesSpeech(centreSamples, channelSamples, centre.SampleRate)) carried.Add(hit);
        }

        return carried;
    }

    /// <summary>
    /// The subtitles to find words in: the file picked for this film, the track picked for it, the .srt
    /// beside it, then the best track inside it. Detail says which, for the badge and Peek.
    /// </summary>
    private async Task<(List<Cue>? Cues, string Source, string? Detail)> LoadSubtitlesAsync(
        MediaItem item, MediaProbe probe, AppSettings settings, string ffmpeg, WorkFolder work, CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(item.CustomSubtitlePath) && File.Exists(item.CustomSubtitlePath))
        {
            var cues = TryReadSubtitleFile(item.CustomSubtitlePath);
            if (cues is not null) return (cues, "Selected file", $"the file you selected, {Path.GetFileName(item.CustomSubtitlePath)}");
        }

        // A track picked for this film beats the .srt beside it; otherwise the .srt comes first.
        var picked = item.ExtractSubtitles && item.SubtitleStreamIndex is not null;

        if (!picked && File.Exists(item.SidecarPath))
        {
            var cues = TryReadSubtitleFile(item.SidecarPath);
            if (cues is not null) return (cues, MediaItem.SubtitleFileSource, $"{Path.GetFileName(item.SidecarPath)} beside the video");
        }

        // Extract subtitles unticked: the track inside the video is left alone.
        if (!item.ExtractSubtitles) return (null, "None", null);

        var stream = StreamSelector.SelectSubtitle(probe, settings.PreferredLanguage, item.SubtitleStreamIndex, out var reason);

        if (stream is not null)
        {
            var target = work.File("embedded.srt");
            var extracted = await _extractor.ExtractAsync(ffmpeg, probe, stream, target, cancellationToken);
            if (extracted is not null)
            {
                var cues = TryReadSubtitleFile(extracted);
                var how = stream.Index == item.SubtitleStreamIndex ? "the one you chose" : "chosen by language";
                if (cues is not null)
                    return (cues, $"Embedded #{probe.SubtitleNumber(stream)}",
                        $"subtitle track {probe.SubtitleNumber(stream)} inside the video ({how}): {stream.Describe()}");
            }
        }
        else if (reason is not null)
        {
            Log.Info($"{item.Stem}: {reason}");
        }

        // The picked track could not be read: the .srt beside the video is still better than nothing.
        if (picked && File.Exists(item.SidecarPath))
        {
            var cues = TryReadSubtitleFile(item.SidecarPath);
            if (cues is not null) return (cues, MediaItem.SubtitleFileSource, $"{Path.GetFileName(item.SidecarPath)} beside the video");
        }

        return (null, "None", null);
    }

    private static bool HasTextSubtitleTrack(MediaProbe probe) => probe.SubtitleStreams.Any(stream => stream.IsTextSubtitle);

    // ---------------------------------------------------------------- what the run worked from, for Peek

    internal static string DescribeTranscript(AppSettings settings, PhononResult? english, bool transcribedNow)
    {
        if (english is null) return "not used (Generate subtitles is off and there is no saved transcript)";

        var names = string.Join(" + ", SpeechService.Plan(settings).Passes.Select(pass => pass.DisplayName));
        return transcribedNow ? $"{names}, transcribed in this run" : $"{names}, the transcript saved from an earlier run";
    }

    internal static string DescribeMatching(AppSettings settings, HitSet hits, PhononResult? english, List<Cue>? subtitleCues)
    {
        if (hits.Alignment is { } alignment)
            return $"{alignment.MatchedWords:N0} of {alignment.SubtitleWords:N0} subtitle words matched to the speech model ({alignment.MatchedShare * 100:0} %); " +
                   "a word only the subtitles have is timed between the spoken words around it";

        if (english is null || subtitleCues is not { Count: > 0 })
            return "not done; it needs both subtitles and the speech model's transcript";

        return settings.AlignSubtitleFiles
            ? "the subtitles did not match the speech (another language or another cut?), so a word only they have is placed by where it sits in its line"
            : "off in the settings";
    }

    internal static string DescribeAudio(MediaProbe probe, AudioSelection audio) =>
        $"track {audio.Ordinal + 1} of {probe.AudioStreams.Count()}, {audio.Stream.Describe()}";

    /// <summary>Why "Mute only the dialogue channels" fell back to the whole track; null when it was off or worked.</summary>
    internal static string? WholeTrackReason(AppSettings settings, AudioSelection audio, PhononResult? english, bool vocals)
    {
        if (!settings.MuteVocalsOnly || vocals) return null;

        var layout = string.IsNullOrWhiteSpace(audio.Stream.ChannelLayout) ? $"{audio.Stream.Channels ?? 0}-channel" : audio.Stream.ChannelLayout;
        if (!ChannelLayouts.CanSplitVocals(audio.Stream.ChannelLayout)) return $"the {layout} track has no separate dialogue channel";
        if (english is null) return "muting only the dialogue channels needs the speech model's transcript";
        return "the dialogue channels could not be read";
    }

    private static List<Cue>? TryReadSubtitleFile(string path)
    {
        try
        {
            return SubtitleReader.ReadFile(path).Cues;
        }
        catch (Exception ex)
        {
            Log.Error($"Could not read the subtitle file {path}", ex);
            return null;
        }
    }

    private static string ResolveLanguage(MediaStreamInfo audio, List<Cue>? cues)
    {
        if (!string.IsNullOrWhiteSpace(audio.Language)) return audio.Language;

        if (cues is { Count: > 0 })
        {
            var sample = string.Join(" ", cues.Take(200).Select(cue => cue.Text));
            var guess = LanguageIdentifier.Identify(sample);

            // The detector speaks ISO 639-1 ("en"); containers want 639-2 ("eng").
            if (guess.IsKnown) return LanguageNames.ToIso(guess.Code);
        }

        return "und";
    }

    private static void CheckSpace(MediaItem item, MediaProbe probe, AppSettings settings)
    {
        var seconds = Math.Max(60, probe.DurationSeconds);
        var workNeeded = (long)(seconds * 32_000 * (settings.MuteVocalsOnly ? 8 : 1) * 1.2) + 200L * 1024 * 1024;

        if (PathGuard.GetFreeSpace(WorkFolder.Root) < workNeeded)
            throw new PipelineException("Not enough free space for the temporary audio. Free some space on C: and try again.");

        var outputFolder = Path.GetDirectoryName(item.InputPath) ?? item.Folder;
        long inputSize = 0;

        try
        {
            inputSize = new FileInfo(item.InputPath).Length;
        }
        catch (Exception ex)
        {
            Log.Warn($"{item.Stem}: could not read the input size for the space check: {ex.Message}");
        }

        if (PathGuard.GetFreeSpace(outputFolder) < (long)(inputSize * 1.1))
            throw new PipelineException("Not enough free space next to the video for the output file.");
    }

    /// <summary>A file another program holds open for writing (a download, a copy) is not ready yet.</summary>
    private static void EnsureReadable(string path)
    {
        try
        {
            using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite)) { }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new PipelineException($"The input file cannot be opened (is it still being copied?): {ex.Message}");
        }
    }

    private static void DeleteOriginals(MediaItem item, bool permanently)
    {
        foreach (var path in new[] { item.InputPath, item.SidecarPath, item.OneWordPath })
        {
            if (permanently) RecycleBin.DeletePermanently(path);
            else RecycleBin.Send(path);
        }

        // Cinema Guard's own files for this video: nothing left to re-run.
        item.DeleteCache();
    }

    /// <summary>Logs which engine ran the pass; a quiet fall back to the CPU is also said on the row.</summary>
    private static void RecordPass(MediaItem item, SpeechPass pass, SpeechOutcome outcome)
    {
        Log.Info($"{item.Stem}: {pass.DisplayName} pass done with {outcome.EngineName}" +
                 (outcome.Note is not null ? $" (fallback: {outcome.Note})" : string.Empty));

        if (outcome.Note is null) return;
        item.FallbackNote ??= $"Transcribed on the CPU because the GPU was unavailable ({outcome.Note.Trim().TrimEnd('.')}).";
    }

    private void Skip(MediaItem item, string reason)
    {
        item.Status = MediaStatus.Skipped;
        item.StatusText = "Skipped";
        item.Progress = 0;
        item.Message = reason;
        Log.Info($"{Path.GetFileName(item.InputPath)}: skipped ({reason})");
    }

    private void Fail(MediaItem item, string message)
    {
        item.Status = MediaStatus.Failed;
        item.StatusText = "Failed";
        item.Message = message;
        Log.Error($"{Path.GetFileName(item.InputPath)}: {message}");
    }

    // ---------------------------------------------------------------- progress

    private const string AudioStep = "audio";
    private const string PrimaryPassStep = "transcribe";
    private const string SecondPassStep = "transcribe-multilingual";
    private const string EncodeStep = "encode";
    private const string CheckStep = "check";

    /// <summary>Every dialogue channel, extracted in one read of the file.</summary>
    private const string ChannelsAudioStep = "channels-audio";

    /// <summary>Subtitle-guided: the other dialogue channels, transcribed together in one call.</summary>
    private const string ChannelsStep = "channels";

    /// <summary>One dialogue channel transcribed in full.</summary>
    private static string ChannelStep(string channel) => $"channel:{channel}";

    /// <summary>The dialogue channels vocals-only mode transcribes one by one (the centre reuses the main transcript).</summary>
    private static IReadOnlyList<string> VocalsChannels(AudioSelection audio)
    {
        var layout = audio.Stream.ChannelLayout;
        if (!ChannelLayouts.CanSplitVocals(layout) || ChannelLayouts.ChannelsFor(layout!) is not { } channels) return [];

        return channels.Where(channel => ChannelLayouts.DialogueChannels.Contains(channel) && channel != "FC").ToList();
    }

    // The expected times: what earlier runs on alike files took, the built-in guesses until there are some.

    private static double ExpectedExtractSeconds(StepFeatures features) =>
        RunHistory.Default.Estimate(StepKind.ExtractAudio, features, StepEstimates.ExtractAudio(features.DurationSeconds));

    private static double ExpectedEncodeSeconds(StepFeatures features, bool reencodesAudio) =>
        RunHistory.Default.Estimate(
            StepKind.Encode,
            features with { Reencode = reencodesAudio },
            StepEstimates.Encode(features.Bytes, features.DurationSeconds, reencodesAudio));

    private double ExpectedTranscribeSeconds(SpeechPass pass, AppSettings settings, StepFeatures features)
    {
        var device = speech.DeviceName(pass, settings);
        var fallback = Math.Max(60, features.DurationSeconds) / RunHistory.DefaultTranscribeSpeed(pass, device);

        return RunHistory.Default.Estimate(StepKind.Transcribe, features with { Engine = RunHistory.EngineKey(pass, device) }, fallback);
    }

    /// <summary>The file's expected time, its weight in the queue's overall percentage.</summary>
    private void ShowExpected(MediaItem item, FileProgress fileProgress)
    {
        item.ExpectedSeconds = Math.Max(1, fileProgress.TotalWeight);
        Raise(item);
    }

    /// <summary>
    /// Runs an FFmpeg command that writes `-progress pipe:1`, filling the step's share as it goes. A
    /// finished step's time is kept in the run history against the file's features.
    /// </summary>
    private async Task<ProcessResult> RunFfmpegStepAsync(
        MediaItem item, FileProgress fileProgress, string step, string ffmpeg, IReadOnlyList<string> arguments,
        StepKind kind, StepFeatures features, Action<FfmpegProgress>? onProgress, CancellationToken cancellationToken)
    {
        var parser = new FfmpegProgress(features.DurationSeconds);
        var stopwatch = Stopwatch.StartNew();

        var result = await runner.RunAsync(
            new ProcessSpec(ffmpeg, arguments),
            onStandardOutput: line =>
            {
                parser.Feed(line);
                if (parser.Percent <= 0) return;
                onProgress?.Invoke(parser);
                fileProgress.Report(step, parser.Percent / 100);
                ShowProgress(item, fileProgress);
            },
            cancellationToken: cancellationToken);

        if (result.Success)
        {
            RunHistory.Default.Record(kind, features, stopwatch.Elapsed);
            fileProgress.Complete(step);
            ShowProgress(item, fileProgress);
        }

        return result;
    }

    /// <summary>
    /// One transcription pass as a step. Whisper and Parakeet report their own progress; Phonon and the
    /// server do not, so until a real value arrives the step fills by the elapsed time against what this
    /// model took on earlier files (held at 95 % if it runs long). The time is kept for next time.
    /// </summary>
    private async Task<SpeechOutcome> TranscribeStepAsync(
        MediaItem item, FileProgress fileProgress, string step, SpeechPass pass, string wav, StepFeatures features,
        AppSettings settings, Action<string>? status, CancellationToken cancellationToken, bool recordHistory = true)
    {
        var device = speech.DeviceName(pass, settings);
        var expected = ExpectedTranscribeSeconds(pass, settings, features);
        var stopwatch = Stopwatch.StartNew();
        var reported = false;

        using var ticker = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

        var estimate = Task.Run(async () =>
        {
            try
            {
                while (true)
                {
                    await Task.Delay(TimeSpan.FromSeconds(1), ticker.Token);
                    if (reported) continue;
                    fileProgress.Report(step, Math.Min(0.95, stopwatch.Elapsed.TotalSeconds / expected));
                    ShowProgress(item, fileProgress);
                }
            }
            catch (OperationCanceledException)
            {
                // The pass finished or was cancelled.
            }
        }, CancellationToken.None);

        try
        {
            var outcome = await speech.TranscribeAsync(pass, wav, settings, status, cancellationToken, value =>
            {
                reported = true;
                fileProgress.Report(step, value / 100);
                ShowProgress(item, fileProgress);
            });

            // A quiet fall back to the CPU ran on another device than the one the time is kept for. Short joined
            // stretches (subtitle-guided) are mostly the model's start-up and would skew the speed for whole films.
            if (outcome.Note is null && recordHistory)
                RunHistory.Default.Record(StepKind.Transcribe, features with { Engine = RunHistory.EngineKey(pass, device) }, stopwatch.Elapsed);

            fileProgress.Complete(step);
            ShowProgress(item, fileProgress);
            return outcome;
        }
        finally
        {
            ticker.Cancel();
            await estimate;
        }
    }

    /// <summary>Copies the file's percentage to the row; small changes are not worth a UI update.</summary>
    private void ShowProgress(MediaItem item, FileProgress fileProgress)
    {
        var percent = fileProgress.Percent;
        if (percent - item.Progress < 0.1) return;

        item.Progress = percent;
        Raise(item);
    }

    /// <summary>
    /// A line the speech engine printed, after the step's label. The transcript itself arrives as a JSON
    /// line on the same stream; that is data, not news for the row (or a --progress reader).
    /// </summary>
    private void ShowEngineLine(MediaItem item, string label, string line)
    {
        if (line.TrimStart().StartsWith('{')) return;

        SetStatus(item, $"{label}: {Shorten(line, 80)}");
    }

    private void SetStatus(MediaItem item, string text)
    {
        item.StatusText = text;
        Raise(item);
    }

    private void Raise(MediaItem item)
    {
        try { ItemChanged?.Invoke(item); } catch (Exception ex) { Log.Warn($"Status listener failed: {ex.Message}"); }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch (Exception ex)
        {
            Log.Warn($"Could not delete {path}: {ex.Message}");
        }
    }

    private static string Tail(string text) => LocalPhononRunner.Tail(text);

    private static string Shorten(string text, int length)
    {
        var trimmed = text.Trim();
        return trimmed.Length <= length ? trimmed : trimmed[..length] + "…";
    }
}

/// <param name="Scanned">Files a scan-only run left waiting for the review.</param>
public sealed record QueueSummary(int Succeeded, int Skipped, int Failed, int Cancelled, TimeSpan Elapsed, int Scanned = 0)
{
    public int Total => Succeeded + Skipped + Failed + Cancelled + Scanned;
    public bool Fits => Failed == 0 && Cancelled == 0;

    public string Describe()
    {
        var parts = new List<string>();
        if (Scanned > 0) parts.Add($"{Scanned} ready for review");
        if (Succeeded > 0) parts.Add($"{Succeeded} done");
        if (Skipped > 0) parts.Add($"{Skipped} skipped");
        if (Failed > 0) parts.Add($"{Failed} failed");
        if (Cancelled > 0) parts.Add($"{Cancelled} cancelled");
        return parts.Count == 0 ? "Nothing to do" : string.Join(", ", parts);
    }
}

/// <summary>
/// Runs a queue one file at a time. One failure never stops the rest. Files can join a running queue,
/// and a file taken off it is cancelled on its own (or never started) while the others carry on.
/// </summary>
public sealed class QueueRunner(CensorPipeline pipeline, SpeechService speech)
{
    private readonly object _gate = new();
    private readonly HashSet<MediaItem> _removed = [];
    private MediaItem? _current;
    private CancellationTokenSource? _currentCancellation;

    public Task<QueueSummary> RunAsync(IReadOnlyList<MediaItem> items, AppSettings settings, CancellationToken cancellationToken, bool scanOnly = false)
    {
        var queue = new Queue<MediaItem>(items);
        return RunAsync(() => queue.TryDequeue(out var item) ? item : null, settings, cancellationToken, scanOnly);
    }

    /// <param name="next">The next file to run, or null when there is none. Asked after every file, so files added mid-run are picked up.</param>
    /// <param name="scanOnly">Only find each file's words, for the review before censoring (see <see cref="CensorPipeline.RunAsync(MediaItem, AppSettings, bool, CancellationToken)"/>).</param>
    public async Task<QueueSummary> RunAsync(Func<MediaItem?> next, AppSettings settings, CancellationToken cancellationToken, bool scanOnly = false)
    {
        var stopwatch = Stopwatch.StartNew();
        var ran = new List<MediaItem>();

        lock (_gate) _removed.Clear();
        KeepAwake.Start();
        speech.BeginSession();

        try
        {
            while (next() is { } item)
            {
                if (IsRemoved(item)) continue;
                ran.Add(item);

                if (cancellationToken.IsCancellationRequested)
                {
                    item.Status = MediaStatus.Cancelled;
                    item.StatusText = "Cancelled";
                    item.Message = "Cancelled";
                    continue;
                }

                using var itemCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                lock (_gate)
                {
                    _current = item;
                    _currentCancellation = itemCancellation;
                }

                try
                {
                    await pipeline.RunAsync(item, settings, scanOnly, itemCancellation.Token);
                }
                finally
                {
                    lock (_gate)
                    {
                        _current = null;
                        _currentCancellation = null;
                    }
                }
            }
        }
        finally
        {
            // The speech engine stays loaded across the queue's files; free its memory and VRAM now.
            speech.EndSession();
            KeepAwake.Stop();
            stopwatch.Stop();
        }

        // Files taken off the queue are not part of its outcome.
        var counted = ran.Where(item => !IsRemoved(item)).ToList();

        return new QueueSummary(
            counted.Count(i => i.Status == MediaStatus.Succeeded),
            counted.Count(i => i.Status == MediaStatus.Skipped),
            counted.Count(i => i.Status == MediaStatus.Failed),
            counted.Count(i => i.Status == MediaStatus.Cancelled),
            stopwatch.Elapsed,
            counted.Count(i => i.Status == MediaStatus.Scanned));
    }

    /// <summary>Takes a file off the running queue: cancels it if it is the one running, and never starts it otherwise.</summary>
    public void Remove(MediaItem item)
    {
        CancellationTokenSource? cancellation;

        lock (_gate)
        {
            _removed.Add(item);
            cancellation = ReferenceEquals(_current, item) ? _currentCancellation : null;
        }

        try
        {
            cancellation?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // The file finished in the meantime.
        }
    }

    private bool IsRemoved(MediaItem item)
    {
        lock (_gate) return _removed.Contains(item);
    }
}
