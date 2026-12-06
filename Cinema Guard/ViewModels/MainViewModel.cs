using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CinemaGuard.Core;
using CinemaGuard.Core.Ffmpeg;
using CinemaGuard.Core.Intervals;
using CinemaGuard.Core.Logging;
using CinemaGuard.Core.Media;
using CinemaGuard.Core.Phonon;
using CinemaGuard.Core.Pipeline;
using CinemaGuard.Core.Settings;
using CinemaGuard.Core.Sources;
using CinemaGuard.Core.Speech;
using CinemaGuard.Core.Subtitles;
using CinemaGuard.Core.Tools;
using Cinema_Guard.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Cinema_Guard.ViewModels;

public sealed record PeekRow(string Word, int Count, string Times);

/// <param name="Details">What the run worked from ("Subtitles: …", "Audio: …"); empty before the file has been censored.</param>
public sealed record PeekContent(string Header, string Subtitle, IReadOnlyList<PeekRow> Rows, IReadOnlyList<string> Details);

/// <summary>An audio track for Listen to channels: its place among the audio tracks, a description, its channels.</summary>
public sealed record ListenTrack(int Ordinal, string Label, IReadOnlyList<string> Channels);

public enum GenerateMode { All, Missing, None }

/// <summary>The Queue page's "When finished" choice, in its order.</summary>
public enum QueueFinishedAction { Nothing, Sleep, Hibernate, Restart, ShutDown }

/// <summary>The queue window's state: the file list, the run loop, and the per-row actions.</summary>
public sealed partial class MainViewModel : ObservableObject
{
    private readonly QueueRunner _queueRunner;
    private readonly CensorPipeline _pipeline;
    private readonly SettingsService _settingsService;
    private readonly ToolLocator _locator;
    private readonly IProcessRunner _runner;
    private readonly SubloaderService _subloader;
    private readonly EmbeddedSubtitleExtractor _extractor;
    private readonly DispatcherQueue _dispatcher;
    private readonly DispatcherQueueTimer _clockTimer;
    private readonly Stopwatch _clock = new();

    private CancellationTokenSource? _cancellation;

    /// <summary>The files a running queue has still to start, in queue order. The runner takes from it on its own thread.</summary>
    private readonly List<MediaItem> _pending = [];

    /// <summary>The running queue only finds words, for the review (Review words before censoring).</summary>
    private bool _scanRound;

    /// <summary>
    /// The running queue censors reviewed files: a file added meanwhile, or one whose scan was dropped, waits
    /// to be scanned and reviewed instead of being censored unseen.
    /// </summary>
    private bool _reviewedRound;

    private readonly SpeechService _speech;

    public MainViewModel(
        QueueRunner queueRunner,
        CensorPipeline pipeline,
        SettingsService settingsService,
        ToolLocator locator,
        IProcessRunner runner,
        SubloaderService subloader,
        EmbeddedSubtitleExtractor extractor,
        UpdateService updates,
        SpeechService speech,
        PhononService phonon,
        DockerImagePuller puller)
    {
        _updates = updates;
        _speech = speech;
        _phonon = phonon;
        _puller = puller;
        _queueRunner = queueRunner;
        _pipeline = pipeline;
        _settingsService = settingsService;
        _locator = locator;
        _runner = runner;
        _subloader = subloader;
        _extractor = extractor;

        _dispatcher = DispatcherQueue.GetForCurrentThread();
        _clockTimer = _dispatcher.CreateTimer();
        _clockTimer.Interval = TimeSpan.FromSeconds(1);
        _clockTimer.Tick += (_, _) =>
        {
            ElapsedText = Format(_clock.Elapsed);
            foreach (var item in Items.Where(item => item.Item.Status == MediaStatus.Running)) item.RefreshElapsed();
            UpdateAggregates();
        };

        _pipeline.ItemChanged += OnItemChanged;
        _settingsService.Changed += () => _dispatcher.TryEnqueue(() =>
        {
            OnPropertyChanged(nameof(Settings));
            OnPropertyChanged(nameof(SpeechSummary));

            // A running queue's files are left alone; Censor checks them again before it starts.
            if (!IsBusy) DropStaleScans();
            UpdateAggregates();
        });
        _speech.Models.Changed += () => _dispatcher.TryEnqueue(() => OnPropertyChanged(nameof(SpeechSummary)));
        _puller.Changed += OnPullerChanged;
    }

    /// <summary>The chip next to Start: which model the next run uses, and on what.</summary>
    public string SpeechSummary => _speech.Describe(Settings, shortForm: true);

    /// <summary>
    /// Why Start would fail for want of a download (in words), or null. Only files that still need a
    /// transcript count; a file with a saved transcript of this model runs without the model.
    /// </summary>
    public string? MissingSpeechModel()
    {
        var plan = SpeechService.Plan(Settings);
        var needsModel = Items.Any(item => item.GenerateSubtitles && !File.Exists(item.Item.CachePathFor(plan.Primary.CacheKey)));
        if (!needsModel) return null;

        return plan.Passes.Select(pass => _speech.Problem(pass, Settings)).FirstOrDefault(problem => problem is not null);
    }

    public ObservableCollection<MediaItemViewModel> Items { get; } = [];

    public SettingsService SettingsService => _settingsService;
    public AppSettings Settings => _settingsService.Current;

    [ObservableProperty] private string _statusText = "Drop video or audio files here, or add them with the buttons above.";
    [ObservableProperty] private double _overallProgress;

    /// <summary>"37% overall · file 2 of 5" in the footer while the queue runs; empty otherwise.</summary>
    [ObservableProperty] private string _overallProgressText = string.Empty;

    /// <summary>The censor queue is running.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsBusy))]
    private bool _isRunning;

    /// <summary>Save subtitles as .srt or Download subtitles is working through files.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsBusy))]
    private bool _isSubtitleTaskRunning;

    /// <summary>
    /// Media is being processed, by the queue or a subtitle action: Stop shows instead of Censor, and
    /// nothing else that reads or writes the files may start until it ends.
    /// </summary>
    public bool IsBusy => IsRunning || IsSubtitleTaskRunning;

    [ObservableProperty] private bool _isEmpty = true;
    [ObservableProperty] private string _queueSummaryText = "No files queued";
    [ObservableProperty] private string _elapsedText = string.Empty;
    [ObservableProperty] private bool _isSummaryOpen;
    [ObservableProperty] private string _summaryTitle = string.Empty;
    [ObservableProperty] private string _summaryMessage = string.Empty;
    [ObservableProperty] private InfoBarSeverity _summarySeverity = InfoBarSeverity.Informational;

    // ---------------------------------------------------------------- queue

    public void AddPaths(IEnumerable<string> paths, bool recursive)
    {
        foreach (var path in paths)
        {
            if (Directory.Exists(path))
            {
                foreach (var file in FileTypes.MediaInFolder(path, recursive)) AddFile(file);
            }
            else
            {
                AddFile(path);
            }
        }

        UpdateAggregates();
    }

    private void AddFile(string path)
    {
        string full;

        try
        {
            full = Path.GetFullPath(path);
        }
        catch (Exception ex)
        {
            Log.Warn($"Ignoring '{path}': {ex.Message}");
            return;
        }

        if (!File.Exists(full) || !FileTypes.IsSupportedMedia(Path.GetExtension(full))) return;
        if (Items.Any(item => string.Equals(item.Item.InputPath, full, StringComparison.OrdinalIgnoreCase))) return;

        var media = new MediaItem(full);
        var audioFile = FileTypes.IsAudioFile(full);

        // Files an earlier version left beside the video go into Cinema Guard's cache straight away.
        // An audio file has no subtitles of its own: the speech model is the only way to hear its words.
        media.MoveLegacyFiles();
        media.GenerateSubtitles = Settings.GenerateSubtitlesForNewFiles || audioFile;
        media.ExtractSubtitles = Settings.ExtractSubtitlesForNewFiles && !audioFile;
        media.SubtitleSource = media.SubtitleSourceOnDisk();
        media.ExpectedSeconds = RunHistory.Default.EstimateFile(full, media.GenerateSubtitles);

        var row = new MediaItemViewModel(media);

        // Ticking Generate or Extract drops a scan, which can change what Censor does next.
        row.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(MediaItemViewModel.GenerateSubtitles) or nameof(MediaItemViewModel.ExtractSubtitles)) UpdateAggregates();
        };

        Items.Add(row);

        // A file added while the queue runs joins the end of it, unless it has to be reviewed first.
        if (IsRunning && !_reviewedRound)
        {
            lock (_pending) _pending.Add(media);
        }

        Log.Info($"Queued {Path.GetFileName(full)}");
    }

    /// <summary>For "Selected files without any subtitles": no subtitle file and nothing transcribed before.</summary>
    private static bool HasNoSubtitles(MediaItem item) =>
        !File.Exists(item.SidecarPath) &&
        !File.Exists(item.GeneratedPath) &&
        !File.Exists(item.OneWordPath) &&
        !item.HasAnyTranscriptCache;

    /// <summary>Takes files off the queue. While it runs, a waiting file never starts and the running one is cancelled.</summary>
    public void Remove(IEnumerable<MediaItemViewModel> items)
    {
        foreach (var item in items.ToList())
        {
            if (IsRunning)
            {
                lock (_pending) _pending.Remove(item.Item);
                _queueRunner.Remove(item.Item);
            }

            Items.Remove(item);
        }

        UpdateAggregates();
    }

    public void Clear() => Remove(Items);

    /// <summary>The next file for the running queue, or null when none is left.</summary>
    private MediaItem? TakeNext()
    {
        lock (_pending)
        {
            while (_pending.Count > 0)
            {
                var next = _pending[0];
                _pending.RemoveAt(0);

                // Its scan was dropped since Censor was pressed (its subtitles changed): it is scanned and reviewed again first.
                if (_reviewedRound && next.Scan is null) continue;

                return next;
            }

            return null;
        }
    }

    public void SetGenerateMode(GenerateMode mode, IEnumerable<MediaItemViewModel>? targets = null)
    {
        if (IsBusy) return;

        foreach (var item in targets ?? Items)
        {
            item.GenerateSubtitles = mode switch
            {
                GenerateMode.All => true,
                GenerateMode.None => false,
                _ => HasNoSubtitles(item.Item),
            };
        }
    }

    public void SetCustomSubtitle(MediaItemViewModel item, string path)
    {
        if (!File.Exists(path) || !FileTypes.IsSupportedSubtitle(Path.GetExtension(path))) return;

        if (IsBusy)
        {
            ShowSummary("Busy", "Wait for the files being processed to finish, or press Stop, before choosing subtitles.", InfoBarSeverity.Warning);
            return;
        }

        item.Item.DropScan();
        item.Item.CustomSubtitlePath = path;
        item.Item.SubtitleStreamIndex = null;
        item.Item.SubtitleSource = "Selected file";
        item.Item.SubtitleDetail = $"the file you selected, {Path.GetFileName(path)}";
        item.GenerateSubtitles = false;
        item.Sync();
    }

    /// <summary>Reads the file's tracks with FFprobe; the error in words when it cannot.</summary>
    public async Task<(MediaProbe? Probe, string? Error)> ProbeAsync(MediaItemViewModel target)
    {
        var ffprobe = _locator.ResolveFfprobe(Settings);
        if (ffprobe is null) return (null, "FFmpeg is missing. Open Tools and press Set up to install it.");

        var result = await _runner.RunAsync(new ProcessSpec(ffprobe, FfmpegCommands.Probe(target.Item.InputPath)));
        if (!result.Success) return (null, "FFprobe could not read the file.");

        try
        {
            return (MediaProbeParser.Parse(result.StdOut, target.Item.InputPath), null);
        }
        catch (Exception ex)
        {
            Log.Warn($"Could not read the tracks of {target.FileName}: {ex.Message}");
            return (null, "FFprobe could not read the file.");
        }
    }

    /// <summary>
    /// Uses the subtitle track <paramref name="streamIndex"/> inside the video for this file, ahead of an .srt
    /// beside it; null goes back to choosing by the preferred language.
    /// </summary>
    public void SetSubtitleTrack(MediaItemViewModel target, MediaProbe probe, int? streamIndex)
    {
        if (IsBusy) return;

        var item = target.Item;
        if (item.SubtitleStreamIndex != streamIndex) item.DropScan();
        item.SubtitleStreamIndex = streamIndex;

        if (streamIndex is not null && probe.SubtitleStreams.FirstOrDefault(s => s.Index == streamIndex) is { } stream)
        {
            var number = probe.SubtitleNumber(stream);
            item.CustomSubtitlePath = null;
            target.ExtractSubtitles = true;
            item.SubtitleSource = $"Embedded #{number}";
            item.SubtitleDetail = $"subtitle track {number} inside the video (the one you chose): {stream.Describe()}";
        }
        else
        {
            item.SubtitleSource = item.SubtitleSourceOnDisk();
            item.SubtitleDetail = null;
        }

        target.Sync();
    }

    // ---------------------------------------------------------------- listen to channels

    private static string ListenFolder => Path.Combine(WorkFolder.Root, "listen");

    /// <summary>The file's audio tracks with their channels, the one Censor would use first.</summary>
    public (IReadOnlyList<ListenTrack> Tracks, int Chosen) ListenTracks(MediaProbe probe)
    {
        var tracks = probe.AudioStreams
            .Select((stream, ordinal) => new ListenTrack(ordinal, $"Track {ordinal + 1}: {stream.Describe()}", ChannelLayouts.ChannelsOf(stream)))
            .ToList();

        var chosen = StreamSelector.SelectAudio(probe, Settings.PreferredLanguage)?.Ordinal ?? 0;
        return (tracks, chosen);
    }

    /// <summary>
    /// Twenty seconds (or <paramref name="seconds"/>) of one channel, or the whole track when <paramref name="channel"/>
    /// is null, from <paramref name="startSeconds"/>, as a wav to play; null when FFmpeg could not make it.
    /// </summary>
    public async Task<string?> PrepareListeningAsync(
        MediaItemViewModel target, int audioOrdinal, string? channel, double startSeconds, CancellationToken cancellationToken, double seconds = 20)
    {
        var ffmpeg = _locator.ResolveFfmpeg(Settings);
        if (ffmpeg is null) return null;

        Directory.CreateDirectory(ListenFolder);
        var path = Path.Combine(ListenFolder, $"{Guid.NewGuid():N}.wav");

        var result = await _runner.RunAsync(
            new ProcessSpec(ffmpeg, FfmpegCommands.ChannelPreview(target.Item.InputPath, audioOrdinal, channel, startSeconds, seconds, path)),
            cancellationToken: cancellationToken);

        if (result.Success && File.Exists(path)) return path;

        if (!result.Cancelled) Log.Warn($"Could not prepare {channel ?? "the whole track"} of {target.FileName}: {result.StdErr.Trim()}");
        return null;
    }

    /// <summary>Listen to channels' clips by file, track and start, then by channel ("" for the whole track).</summary>
    private static readonly Dictionary<string, Dictionary<string, string>> ChannelClips = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Listen to channels: twenty seconds of one channel (or the whole track, null). The first one asked for at a
    /// start makes every channel's clip and the whole track's in one read of the file; the rest then play at once.
    /// </summary>
    public async Task<string?> PrepareChannelClipAsync(
        MediaItemViewModel target, int audioOrdinal, IReadOnlyList<string> channels, string? channel, double startSeconds, CancellationToken cancellationToken)
    {
        var key = string.Create(CultureInfo.InvariantCulture, $"{target.Item.InputPath}|{audioOrdinal}|{startSeconds}");
        var name = channel ?? string.Empty;

        if (ChannelClips.TryGetValue(key, out var made) && made.TryGetValue(name, out var cached) && File.Exists(cached)) return cached;

        var ffmpeg = _locator.ResolveFfmpeg(Settings);
        if (ffmpeg is null) return null;

        Directory.CreateDirectory(ListenFolder);
        var wanted = channels.Cast<string?>().Append(null)
            .Select(c => (Channel: c, TargetPath: Path.Combine(ListenFolder, $"{Guid.NewGuid():N}.wav")))
            .ToList();

        var result = await _runner.RunAsync(
            new ProcessSpec(ffmpeg, FfmpegCommands.ChannelPreviews(target.Item.InputPath, audioOrdinal, wanted, startSeconds, 20)),
            cancellationToken: cancellationToken);

        if (result.Cancelled) throw new OperationCanceledException(cancellationToken);

        if (!result.Success)
        {
            // One channel FFmpeg cannot split out spoils the lot: this one alone may still be made.
            Log.Warn($"Could not prepare the channels of {target.FileName} together: {result.StdErr.Trim()}");
            return await PrepareListeningAsync(target, audioOrdinal, channel, startSeconds, cancellationToken);
        }

        made = wanted.Where(w => File.Exists(w.TargetPath)).ToDictionary(w => w.Channel ?? string.Empty, w => w.TargetPath, StringComparer.Ordinal);
        ChannelClips[key] = made;

        return made.GetValueOrDefault(name);
    }

    /// <summary>Removes the clips Listen to channels made. Never throws.</summary>
    public static void CleanupListening()
    {
        ChannelClips.Clear();

        try
        {
            if (Directory.Exists(ListenFolder)) Directory.Delete(ListenFolder, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Warn($"Could not remove the listening clips: {ex.Message}");
        }
    }

    public void OpenFolder(MediaItemViewModel item)
    {
        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{item.Item.InputPath}\"") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Log.Warn($"Could not open the folder: {ex.Message}");
        }
    }

    // ---------------------------------------------------------------- run

    /// <summary>What to do with the PC once the queue has run to the end. Not saved: it is chosen for one run.</summary>
    [ObservableProperty] private int _whenFinishedIndex;

    public QueueFinishedAction WhenFinished => (QueueFinishedAction)Math.Clamp(WhenFinishedIndex, 0, (int)QueueFinishedAction.ShutDown);

    /// <summary>Runs the queue. True when it ran to the end: not stopped, not crashed, not refused at the start.</summary>
    public async Task<bool> StartAsync()
    {
        if (IsBusy) return false;

        if (Items.Count == 0)
        {
            ShowSummary("No media queued", "Add at least one video or audio file before starting.", InfoBarSeverity.Warning);
            return false;
        }

        if (Settings.WordsFull.Count == 0 && Settings.WordsSingle.Count == 0)
        {
            ShowSummary("No filter applied", "Open the Filter page and select at least one word.", InfoBarSeverity.Warning);
            return false;
        }

        var problems = Settings.Validate();
        if (problems.Count > 0)
        {
            ShowSummary("Check the settings", string.Join(" ", problems), InfoBarSeverity.Error);
            return false;
        }

        var completed = false;

        // Scans the filter or settings no longer fit are found again, whichever way the queue runs.
        DropStaleScans();
        var (targets, scanOnly) = PlanRound();

        IsRunning = true;
        IsSummaryOpen = false;
        OverallProgress = 0;
        _scanRound = scanOnly;
        _reviewedRound = Settings.ReviewBeforeCensoring && !scanOnly;
        _cancellation = new CancellationTokenSource();
        _clock.Restart();
        _clockTimer.Start();

        foreach (var item in targets) item.ResetForRun();
        UpdateAggregates();

        try
        {
            lock (_pending)
            {
                _pending.Clear();
                _pending.AddRange(targets.Select(item => item.Item));
            }

            var token = _cancellation.Token;

            // A copy, so editing the filter or settings mid-run never changes a file halfway through.
            var settings = Settings.Clone();
            var summary = await Task.Run(() => _queueRunner.RunAsync(TakeNext, settings, token, scanOnly), token);

            StatusText = summary.Describe();

            if (scanOnly && summary.Scanned > 0)
            {
                ShowSummary(
                    "Ready for review",
                    $"{summary.Describe()} in {Format(summary.Elapsed)}. Click each file's word count to check its words and untick any to leave in, then press Censor.",
                    summary.Fits ? InfoBarSeverity.Informational : InfoBarSeverity.Warning);
            }
            else
            {
                ShowSummary(
                    summary.Fits ? "Finished" : "Finished with problems",
                    $"{summary.Describe()} in {Format(summary.Elapsed)}.",
                    summary.Fits ? InfoBarSeverity.Success : InfoBarSeverity.Warning);
            }

            // Stop pressed near the end still counts as stopped. A scan is not the end: the files still wait for Censor.
            completed = !token.IsCancellationRequested && !scanOnly;
        }
        catch (OperationCanceledException)
        {
            StatusText = "Cancelled";
            ShowSummary("Cancelled", "The queue was stopped.", InfoBarSeverity.Warning);
        }
        catch (Exception ex)
        {
            Log.Error("The queue failed", ex);
            StatusText = "Failed";
            ShowSummary("Something went wrong", ex.Message, InfoBarSeverity.Error);
        }
        finally
        {
            IsRunning = false;
            _scanRound = false;
            _reviewedRound = false;
            lock (_pending) _pending.Clear();
            _clock.Stop();
            _clockTimer.Stop();
            _cancellation?.Dispose();
            _cancellation = null;

            // Reviewed files a stopped queue never reached go back to waiting for Censor, review intact.
            foreach (var item in Items.Where(item => item.Item.Scan is not null && item.Item.StartedAt is null))
                ShowScanned(item);

            UpdateAggregates();
        }

        return completed;
    }

    /// <summary>
    /// Which files this Censor runs, and whether it only finds their words. With Review words before censoring:
    /// files not yet scanned are scanned; once none are left, the scanned ones are censored; with neither, the
    /// whole queue starts over with a scan. Without it, every file runs, a scanned one from its scan.
    /// </summary>
    private (List<MediaItemViewModel> Targets, bool ScanOnly) PlanRound()
    {
        if (!Settings.ReviewBeforeCensoring) return (Items.ToList(), false);

        var toScan = Items.Where(NeedsScan).ToList();
        if (toScan.Count > 0) return (toScan, true);

        var scanned = Items.Where(item => item.Item.Scan is not null).ToList();
        if (scanned.Count > 0) return (scanned, false);

        return (Items.ToList(), true);
    }

    /// <summary>Not scanned since it was added or its subtitles changed, or its scan was stopped.</summary>
    private static bool NeedsScan(MediaItemViewModel item) =>
        item.Item.Scan is null && item.Item.Status is MediaStatus.Waiting or MediaStatus.Cancelled;

    /// <summary>What the next Censor does with Review words before censoring on: find the words, or mute them.</summary>
    public bool NextRunScans => Settings.ReviewBeforeCensoring && !IsRunning && PlanRound().ScanOnly;

    /// <summary>
    /// Files handed over for the review (a -start run with the review on, or --review): scanned now, so they show
    /// Ready for review. A -start run saved their transcripts, so this only reads them again. Never censors: when
    /// the next run would not be a scan, or a queue is running (a scan picks new files up itself), it does nothing.
    /// </summary>
    public async Task ScanForReviewAsync()
    {
        if (IsBusy || !NextRunScans) return;
        await StartAsync();
    }

    /// <summary>Scanned files whose words nobody has looked at yet; Censor asks first.</summary>
    public int UnreviewedCount() =>
        Settings.ReviewBeforeCensoring && !NextRunScans ? Items.Count(item => item.Item.Scan is { Reviewed: false }) : 0;

    /// <summary>Files holding a scan that closing the app would forget.</summary>
    public int HeldScanCount => Items.Count(item => item.Item.Scan is not null);

    /// <summary>A scan whose words were found with another filter, padding or speech model is found again.</summary>
    private void DropStaleScans()
    {
        var key = ScanResult.KeyFor(Settings);

        foreach (var item in Items.Where(item => item.Item.Scan is { } scan && scan.SettingsKey != key && item.Item.Status != MediaStatus.Running))
        {
            item.Item.DropScan();
            item.Item.Message = "The filter or speech model changed after the scan, so the words are found again on the next Censor.";
            item.Sync();
        }
    }

    // ---------------------------------------------------------------- review

    /// <summary>The words of a scanned file can be reviewed: not while it, or a queue censoring reviewed files, runs.</summary>
    public bool CanReview(MediaItemViewModel target) =>
        target.Item.Scan is not null && target.Item.Status != MediaStatus.Running && !(IsRunning && !_scanRound);

    /// <summary>The review was saved: the row says how many words are left in.</summary>
    public void ReviewSaved(MediaItemViewModel target)
    {
        if (target.Item.Scan is not { } scan) return;

        scan.Reviewed = true;
        if (target.Item.Status is MediaStatus.Scanned or MediaStatus.Waiting) ShowScanned(target);
        else target.Sync();

        UpdateAggregates();
    }

    /// <summary>A file waiting with its scan: the status and message say where its review stands.</summary>
    private static void ShowScanned(MediaItemViewModel target)
    {
        var item = target.Item;
        if (item.Scan is not { } scan) return;

        var count = scan.Occurrences.Count;
        var leftIn = scan.LeftInCount;

        item.Status = MediaStatus.Scanned;
        item.StatusText = item.StatusLabel;
        item.Progress = 100;
        item.Message = count == 0
            ? "No filtered words were found, so there is nothing to review."
            : !scan.Reviewed
                ? $"{count} word{(count == 1 ? string.Empty : "s")} to review: click the word count, untick any to leave in, then press Censor."
                : leftIn == 0
                    ? $"All {count} words will be muted."
                    : $"{leftIn} of {count} words left in; the rest will be muted.";

        target.Sync();
    }

    /// <summary>Stops the queue, or the subtitle action that is running.</summary>
    public void Stop()
    {
        if (!IsBusy) return;

        StatusText = "Stopping…";
        _cancellation?.Cancel();
    }

    /// <summary>Marks a subtitle action as running, so Stop shows and nothing else can start alongside it.</summary>
    private CancellationToken BeginSubtitleTask()
    {
        IsSubtitleTaskRunning = true;
        IsSummaryOpen = false;
        _cancellation = new CancellationTokenSource();
        return _cancellation.Token;
    }

    private void EndSubtitleTask()
    {
        _cancellation?.Dispose();
        _cancellation = null;
        IsSubtitleTaskRunning = false;
    }

    // ---------------------------------------------------------------- subtitle actions

    /// <summary>Extracts an embedded text track to &lt;name&gt;.srt (never overwriting an existing one).</summary>
    public async Task ExtractSubtitlesAsync(IEnumerable<MediaItemViewModel> targets)
    {
        if (IsBusy) return;

        var ffmpeg = _locator.ResolveFfmpeg(Settings);
        var ffprobe = _locator.ResolveFfprobe(Settings);

        if (ffmpeg is null || ffprobe is null)
        {
            ShowSummary("FFmpeg is missing", "Open Tools and press Set up to install it.", InfoBarSeverity.Error);
            return;
        }

        var token = BeginSubtitleTask();
        var extracted = 0;
        var attempted = 0;
        var cancelled = false;

        try
        {
            foreach (var target in targets.ToList())
            {
                // A file taken off the queue meanwhile is left alone.
                if (!Items.Contains(target)) continue;

                cancelled = token.IsCancellationRequested;
                if (cancelled) break;

                attempted++;
                var item = target.Item;
                item.StatusText = "Extracting subtitles";
                item.Message = null;
                target.IsWorking = true;

                try
                {
                    var probeResult = await _runner.RunAsync(new ProcessSpec(ffprobe, FfmpegCommands.Probe(item.InputPath)), cancellationToken: token);
                    if (probeResult.Cancelled) throw new OperationCanceledException(token);
                    if (!probeResult.Success) throw new Exception("FFprobe could not read the file.");

                    var probe = MediaProbeParser.Parse(probeResult.StdOut, item.InputPath);
                    var stream = StreamSelector.SelectSubtitle(probe, Settings.PreferredLanguage, out var reason)
                                 ?? throw new Exception(reason ?? "No text subtitle track was found.");

                    var targetPath = FreeSubtitlePath(item, stream.Language);

                    var path = await _extractor.ExtractAsync(ffmpeg, probe, stream, targetPath, token);

                    if (path is null) throw new Exception("FFmpeg could not extract the track.");

                    item.DropScan();
                    item.CustomSubtitlePath = path;
                    item.SubtitleSource = "Embedded";
                    item.StatusText = "Subtitles saved";
                    item.Message = Path.GetFileName(path);
                    target.GenerateSubtitles = false;
                    extracted++;
                }
                catch (OperationCanceledException)
                {
                    item.StatusText = "Cancelled";
                    cancelled = true;
                }
                catch (Exception ex)
                {
                    item.StatusText = "Could not save the subtitles";
                    item.Message = ex.Message;
                    Log.Warn($"{item.Stem}: {ex.Message}");
                }
                finally
                {
                    target.IsWorking = false;
                }

                if (cancelled) break;
            }

            // Stop pressed as the last file finished still reports as stopped.
            cancelled |= token.IsCancellationRequested;
        }
        finally
        {
            EndSubtitleTask();
        }

        if (cancelled)
        {
            StatusText = "Cancelled";
            ShowSummary("Cancelled", $"Saving subtitles was stopped; {extracted}/{attempted} saved beside the video.", InfoBarSeverity.Warning);
            return;
        }

        ShowSummary("Save subtitles as .srt", $"{extracted}/{attempted} saved beside the video.", extracted == attempted ? InfoBarSeverity.Success : InfoBarSeverity.Warning);
    }

    /// <summary>
    /// &lt;name&gt;.srt, else &lt;name&gt;.eng.srt, else &lt;name&gt;.eng.2.srt and so on: the first name not
    /// taken, so saving a track never replaces a subtitle file already beside the video.
    /// </summary>
    private static string FreeSubtitlePath(MediaItem item, string? language)
    {
        if (!File.Exists(item.SidecarPath)) return item.SidecarPath;

        var tag = string.IsNullOrWhiteSpace(language) ? "eng" : language;
        var path = Path.Combine(item.Folder, $"{item.Stem}.{tag}.srt");

        for (var copy = 2; File.Exists(path); copy++)
            path = Path.Combine(item.Folder, $"{item.Stem}.{tag}.{copy}.srt");

        return path;
    }

    /// <summary>
    /// Sync subtitles: each file's subtitle file lined up with its speech and saved under its own name, the old one kept
    /// as &lt;name&gt;.original.srt. Nothing is censored.
    /// </summary>
    public async Task SyncSubtitlesAsync(IEnumerable<MediaItemViewModel> targets)
    {
        if (IsBusy) return;

        var token = BeginSubtitleTask();
        var synced = 0;
        var inStep = 0;
        var attempted = 0;
        var cancelled = false;

        try
        {
            foreach (var target in targets.ToList())
            {
                // A file taken off the queue meanwhile is left alone.
                if (!Items.Contains(target)) continue;

                cancelled = token.IsCancellationRequested;
                if (cancelled) break;

                attempted++;
                var item = target.Item;
                item.Message = null;
                target.IsWorking = true;

                try
                {
                    var result = await _pipeline.SyncSubtitlesAsync(item, Settings, token);

                    if (result.Outcome == SubtitleSyncOutcome.Synced)
                    {
                        // The words were found with the old timings.
                        item.DropScan();
                        item.StatusText = "Subtitles synced";
                        synced++;
                    }
                    else
                    {
                        item.StatusText = "Subtitles already in sync";
                        inStep++;
                    }

                    item.Message = result.Describe();
                }
                catch (OperationCanceledException)
                {
                    item.StatusText = "Cancelled";
                    cancelled = true;
                }
                catch (Exception ex)
                {
                    item.StatusText = "Could not sync the subtitles";
                    item.Message = ex.Message;
                    if (ex is not PipelineException) Log.Error($"{item.Stem}: syncing the subtitles failed", ex);
                }
                finally
                {
                    target.IsWorking = false;
                    target.Sync();
                }

                if (cancelled) break;
            }

            // Stop pressed as the last file finished still reports as stopped.
            cancelled |= token.IsCancellationRequested;
        }
        finally
        {
            EndSubtitleTask();
        }

        var done = synced + inStep;
        var detail = inStep == 0 ? $"{synced}/{attempted} synced." : $"{synced}/{attempted} synced; {inStep} {(inStep == 1 ? "was" : "were")} already in sync.";

        if (cancelled)
        {
            StatusText = "Cancelled";
            ShowSummary("Cancelled", $"Syncing subtitles was stopped; {detail}", InfoBarSeverity.Warning);
            return;
        }

        ShowSummary("Sync subtitles", detail, done == attempted ? InfoBarSeverity.Success : InfoBarSeverity.Warning);
    }

    public async Task DownloadSubtitlesAsync(IEnumerable<MediaItemViewModel> targets)
    {
        if (IsBusy) return;

        var subloader = _locator.ResolveSubloader(Settings);

        if (subloader is null)
        {
            ShowSummary("Subloader is missing", "Install subloader-cli or set its path in Settings.", InfoBarSeverity.Error);
            return;
        }

        var token = BeginSubtitleTask();
        var downloaded = 0;
        var attempted = 0;
        var quota = false;
        string? quotaMessage = null;
        var cancelled = false;

        try
        {
            foreach (var target in targets.ToList())
            {
                if (quota) break;

                // A file taken off the queue meanwhile is left alone.
                if (!Items.Contains(target)) continue;

                cancelled = token.IsCancellationRequested;
                if (cancelled) break;

                attempted++;
                var item = target.Item;
                item.StatusText = "Downloading subtitles";
                item.Message = null;
                target.IsWorking = true;

                try
                {
                    var result = await _subloader.DownloadAsync(subloader, item.InputPath, Settings.PreferredLanguage, token);
                    quota = result.QuotaReached;
                    if (quota) quotaMessage = result.Message;

                    if (quota)
                    {
                        item.StatusText = "Daily download limit reached";
                        item.Message = result.Message;
                    }
                    else if (result.Success && result.SubtitlePath is not null)
                    {
                        item.DropScan();
                        item.CustomSubtitlePath = result.SubtitlePath;
                        item.SubtitleSource = "Downloaded";
                        target.GenerateSubtitles = false;
                        item.StatusText = "Subtitles downloaded";
                        item.Message = Path.GetFileName(result.SubtitlePath);
                        downloaded++;
                    }
                    else
                    {
                        item.StatusText = "Download failed";
                        item.Message = result.Message;
                    }
                }
                catch (OperationCanceledException)
                {
                    item.StatusText = "Cancelled";
                    cancelled = true;
                }
                catch (Exception ex)
                {
                    item.StatusText = "Download failed";
                    item.Message = ex.Message;
                    Log.Warn($"{item.Stem}: {ex.Message}");
                }
                finally
                {
                    target.IsWorking = false;
                }

                if (cancelled) break;
            }

            // Stop pressed as the last file finished still reports as stopped.
            cancelled |= token.IsCancellationRequested;
        }
        finally
        {
            EndSubtitleTask();
        }

        if (cancelled)
        {
            StatusText = "Cancelled";
            ShowSummary("Cancelled", $"Downloading subtitles was stopped; {downloaded}/{attempted} downloaded.", InfoBarSeverity.Warning);
            return;
        }

        ShowSummary(
            quota ? "OpenSubtitles download limit reached" : "Download subtitles",
            quota
                ? $"{quotaMessage} {downloaded}/{attempted} downloaded before that; the rest were left alone."
                : $"{downloaded}/{attempted} downloaded successfully.",
            quota || downloaded < attempted ? InfoBarSeverity.Warning : InfoBarSeverity.Success);
    }

    public Task<PeekContent> BuildPeekAsync(MediaItemViewModel target)
    {
        var item = target.Item;

        return Task.Run(() =>
        {
            if (item.Hits is not null) return Build(item.Hits);

            var options = HitCollectorOptions.From(Settings);

            List<Cue>? cues = null;

            foreach (var path in new[] { item.CustomSubtitlePath, item.SidecarPath, item.GeneratedPath, item.OneWordPath })
            {
                if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) continue;

                try
                {
                    cues = SubtitleReader.ReadFile(path).Cues;
                    break;
                }
                catch (Exception ex)
                {
                    Log.Warn($"Could not read {path}: {ex.Message}");
                }
            }

            var set = HitCollector.Collect(options, item.Probe?.DurationSeconds ?? 0, 0, null, null, cues, null, false);
            return Build(set);
        });

        PeekContent Build(HitSet set)
        {
            var rows = set.Hits
                .GroupBy(hit => hit.Label)
                .OrderByDescending(group => group.Count())
                .Select(group =>
                {
                    var times = string.Join(", ", group.OrderBy(hit => hit.Start).Take(6)
                        .Select(hit => TimeSpan.FromSeconds(Math.Max(0, hit.Start)).ToString(@"hh\:mm\:ss\.fff")));

                    if (group.Count() > 6) times += ", …";
                    return new PeekRow(group.Key, group.Count(), times);
                })
                .ToList();

            var subtitle = $"{Plural(set.Hits.Count, "hit")} · {Plural(set.Ranges.Count, "mute range")}";
            if (set.Fit.Accepted) subtitle += $" · subtitles retimed ({(set.Fit.Slope - 1) * 100:+0.0;-0.0} %, {set.Fit.Intercept:+0.00;-0.00} s)";
            if (set.Alignment is { } alignment) subtitle += $" · {alignment.MatchedShare * 100:0} % of subtitle words matched";

            // Before a run, only the subtitles on disk were read: say so instead of describing a run that did not happen.
            var details = ReferenceEquals(set, item.Hits)
                ? item.RunDetails.ToList()
                : ["Not censored yet: these are the words in the subtitles alone. Press Censor to see which subtitles, " +
                   "speech model and audio channels the run uses."];

            return new PeekContent(item.Stem, subtitle, rows, details);
        }

        static string Plural(int count, string noun) => count == 1 ? $"1 {noun}" : $"{count} {noun}s";
    }

    public IReadOnlyList<ForeignSpanDto> GetForeignSpans(MediaItemViewModel target)
    {
        var spans = target.Item.ForeignSpans;

        if (spans.Count == 0 && File.Exists(target.Item.LanguageReportPath))
        {
            try
            {
                var json = File.ReadAllText(target.Item.LanguageReportPath);
                var loaded = System.Text.Json.JsonSerializer.Deserialize<List<ForeignSpan>>(json,
                    new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                if (loaded is not null) spans = loaded;
            }
            catch (Exception ex)
            {
                Log.Warn($"Could not read the language report: {ex.Message}");
            }
        }

        return spans.Select(span => new ForeignSpanDto(
                span.Range,
                $"{span.LanguageName} ({span.LanguageCode})",
                span.Segments.ToString(),
                span.Text,
                string.IsNullOrWhiteSpace(span.EnglishText) ? "—" : span.EnglishText))
            .ToList();
    }

    // ---------------------------------------------------------------- helpers

    private void OnItemChanged(MediaItem item)
    {
        _dispatcher.TryEnqueue(() =>
        {
            var target = Items.FirstOrDefault(candidate => ReferenceEquals(candidate.Item, item));
            target?.Sync();
            UpdateAggregates();
        });
    }

    /// <summary>
    /// For the Queue page coming back into view: the settings may have changed meanwhile (they apply before
    /// they are saved), which can make scans stale and changes what Censor does next.
    /// </summary>
    public void RefreshQueueState()
    {
        if (!IsBusy) DropStaleScans();
        UpdateAggregates();
    }

    /// <summary>The primary button: Scan while Review words before censoring has files to find words in, else Censor.</summary>
    public string StartText => NextRunScans ? "Scan" : "Censor";

    public string StartToolTip => NextRunScans
        ? "Find the words in each file not scanned yet, without changing anything. Then review them and press Censor."
        : Settings.ReviewBeforeCensoring
            ? "Censor the scanned files, leaving in the words you unticked. Each gets a muted copy beside it."
            : "Censor every file in the queue, one after another. Each gets a muted copy beside it.";

    private void UpdateAggregates()
    {
        IsEmpty = Items.Count == 0;
        OnPropertyChanged(nameof(StartText));
        OnPropertyChanged(nameof(StartToolTip));

        if (Items.Count == 0)
        {
            OverallProgress = 0;
            OverallProgressText = string.Empty;
            QueueSummaryText = "No files queued";
            return;
        }

        var finished = Items.Count(item => item.Item.IsFinished);
        var scanned = Items.Count(item => item.Item.Status == MediaStatus.Scanned);
        // Each file weighs what it is expected to take, so a long film moves the total more than a short episode.
        var weights = Items.Sum(item => Math.Max(1, item.Item.ExpectedSeconds));
        var progress = Items.Sum(item => Math.Max(1, item.Item.ExpectedSeconds) * (item.Item.Status switch
        {
            MediaStatus.Succeeded or MediaStatus.Skipped or MediaStatus.Failed or MediaStatus.Cancelled or MediaStatus.Scanned => 100,
            _ => item.Item.Progress,
        })) / weights;

        OverallProgress = progress;
        QueueSummaryText = $"{Items.Count} file{(Items.Count == 1 ? string.Empty : "s")} · {finished} finished" +
                           (scanned > 0 ? $" · {scanned} ready for review" : string.Empty);
        OverallProgressText = string.Empty;

        if (!IsRunning) return;

        OverallProgressText = $"{Math.Floor(progress):0}% overall";

        var current = Items.FirstOrDefault(item => item.Item.Status == MediaStatus.Running);

        if (current is not null)
            OverallProgressText += $" · file {Items.IndexOf(current) + 1} of {Items.Count}";

        // The running file's time left plus every waiting file's expected time.
        var remaining = Items.Sum(item => item.Item.EstimatedRemaining?.TotalSeconds ?? 0);
        if (remaining > 0) OverallProgressText += " · " + FormatRemaining(TimeSpan.FromSeconds(remaining));
    }

    private void ShowSummary(string title, string message, InfoBarSeverity severity)
    {
        SummaryTitle = title;
        SummaryMessage = message;
        SummarySeverity = severity;
        IsSummaryOpen = true;
        Log.Info($"{title}: {message}");
    }

    private static string Format(TimeSpan time) => FormatElapsed(time);

    internal static string FormatElapsed(TimeSpan time) =>
        $"{(int)time.TotalHours:00}:{time.Minutes:00}:{time.Seconds:00}";

    /// <summary>"less than a minute left", "about 12 min left", "about 1 h 20 min left": an estimate, so rounded.</summary>
    internal static string FormatRemaining(TimeSpan time)
    {
        if (time.TotalSeconds < 60) return "less than a minute left";

        var minutes = (int)Math.Ceiling(time.TotalMinutes);
        return minutes < 60 ? $"about {minutes} min left" : $"about {minutes / 60} h {minutes % 60} min left";
    }
}

public sealed record ForeignSpanDto(string Range, string Language, string Segments, string Text, string EnglishText);
