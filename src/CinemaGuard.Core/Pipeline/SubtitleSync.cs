using CinemaGuard.Core.Intervals;
using CinemaGuard.Core.Subtitles;

namespace CinemaGuard.Core.Pipeline;

public enum SubtitleSyncOutcome { Synced, AlreadyInSync }

/// <param name="SubtitlePath">The subtitle file synced (or found in step), which keeps its name.</param>
/// <param name="BackupPath">Where the file as it was is kept; null when nothing was written.</param>
/// <param name="StartShift">How far the first line moved, in seconds; positive is later.</param>
/// <param name="EndShift">How far the last line moved: differs from the start when the file was made for another frame rate.</param>
/// <param name="HeardFrom">What the speech came from, for the log and the row: a saved transcript, stretches, the whole film.</param>
public sealed record SubtitleSyncResult(
    SubtitleSyncOutcome Outcome,
    string SubtitlePath,
    string? BackupPath,
    SyncFit Fit,
    double StartShift,
    double EndShift,
    string HeardFrom)
{
    /// <summary>The row's message: how far the lines moved, and where the old file is.</summary>
    public string Describe()
    {
        if (Outcome == SubtitleSyncOutcome.AlreadyInSync)
            return $"The subtitles were already in step with the speech (within {SubtitleSync.InStepSeconds:0.0} s), so the file was left as it is.";

        var moved = Math.Abs(EndShift - StartShift) < SubtitleSync.InStepSeconds
            ? $"Moved {SubtitleSync.DescribeShift((StartShift + EndShift) / 2)}"
            : $"Moved {SubtitleSync.DescribeShift(StartShift)} at the start and {SubtitleSync.DescribeShift(EndShift)} at the end";

        return BackupPath is null
            ? $"{moved}."
            : $"{moved}. The old file is kept as {Path.GetFileName(BackupPath)}.";
    }
}

/// <summary>
/// Sync subtitles: a subtitle file lined up with the film's speech and saved under its own name, the old one kept beside it.
/// The fit is the one a censoring run makes (<see cref="SubtitleAligner"/>); the speech comes from a saved transcript,
/// else a few stretches spread over the film, else the whole film.
/// </summary>
public static class SubtitleSync
{
    /// <summary>How many stretches of the film are heard, spread over it, so a drift shows as well as a gap.</summary>
    public const int StretchCount = 10;

    /// <summary>How long each stretch is.</summary>
    public const double StretchSeconds = 60;

    /// <summary>Lines that would move less than this are in step already: the speech model's own timing is this loose.</summary>
    public const double InStepSeconds = 0.2;

    /// <summary>What the file as it was is renamed with: Movie.srt becomes Movie.original.srt.</summary>
    public const string BackupTag = ".original";

    /// <summary>The subtitle file a sync works on: the one selected for the film, else &lt;name&gt;.srt beside it; null when there is none.</summary>
    public static string? FileFor(MediaItem item)
    {
        if (!string.IsNullOrWhiteSpace(item.CustomSubtitlePath) && File.Exists(item.CustomSubtitlePath)) return item.CustomSubtitlePath;
        return File.Exists(item.SidecarPath) ? item.SidecarPath : null;
    }

    /// <summary>Movie.srt → Movie.original.srt, beside it.</summary>
    public static string BackupPathFor(string subtitlePath) =>
        Path.Combine(Path.GetDirectoryName(subtitlePath) ?? string.Empty,
            Path.GetFileNameWithoutExtension(subtitlePath) + BackupTag + Path.GetExtension(subtitlePath));

    /// <summary>
    /// The stretches to hear: the film between the first and last line cut into <paramref name="count"/> parts, and in each
    /// the <paramref name="length"/> seconds with the most subtitle text, so the stretch is full of speech. A short film
    /// is heard whole.
    /// </summary>
    public static List<AudioWindow> Stretches(IReadOnlyList<Cue> cues, double duration, int count = StretchCount, double length = StretchSeconds)
    {
        var lines = cues.Where(cue => cue.End > cue.Start && cue.Text.Trim().Length > 0).OrderBy(cue => cue.Start).ToList();
        if (lines.Count == 0) return [];

        var first = Math.Max(0, lines[0].StartSeconds);
        var last = lines.Max(cue => cue.EndSeconds);
        if (duration > 0) last = Math.Min(last, duration);

        // Lines past the end of the audio (badly out of step): the whole film is the span to choose from.
        if (last <= first) (first, last) = (0, duration);

        if (last - first <= count * length * 1.5)
            return GuidedSpeech.Merge([new AudioWindow(first - 10, last + 10)], duration);

        var section = (last - first) / count;
        var windows = new List<AudioWindow>(count);

        for (var part = 0; part < count; part++)
        {
            var from = first + part * section;
            var latest = from + section - length;
            var best = from;
            var bestText = -1;

            foreach (var candidate in lines.Where(cue => cue.StartSeconds >= from && cue.StartSeconds <= latest).Select(cue => cue.StartSeconds).Prepend(from))
            {
                var text = lines
                    .Where(cue => cue.StartSeconds >= candidate && cue.StartSeconds < candidate + length)
                    .Sum(cue => cue.Text.Length);

                if (text <= bestText) continue;
                best = candidate;
                bestText = text;
            }

            windows.Add(new AudioWindow(best, best + length));
        }

        return GuidedSpeech.Merge(windows, duration);
    }

    /// <summary>How far the first and the last line move under <paramref name="fit"/>, in seconds.</summary>
    public static (double Start, double End) Shifts(IReadOnlyList<Cue> cues, SyncFit fit)
    {
        if (cues.Count == 0 || !fit.Accepted) return (0, 0);

        var start = cues.Min(cue => cue.StartSeconds);
        var end = cues.Max(cue => cue.EndSeconds);
        return (fit.Map(start) - start, fit.Map(end) - end);
    }

    public static bool InStep((double Start, double End) shifts) =>
        Math.Abs(shifts.Start) < InStepSeconds && Math.Abs(shifts.End) < InStepSeconds;

    /// <summary>The lines moved by <paramref name="fit"/>, never before the start of the film; their text untouched.</summary>
    public static List<Cue> Retime(IReadOnlyList<Cue> cues, SyncFit fit) =>
        cues.Select(cue =>
        {
            var start = Math.Max(0, fit.Map(cue.StartSeconds));
            var end = Math.Max(start + 0.001, fit.Map(cue.EndSeconds));
            return new Cue { StartSeconds = start, EndSeconds = end, Text = cue.Text };
        }).ToList();

    /// <summary>
    /// Writes the synced lines under the file's own name. The file as it was is renamed to Movie.original.srt first; a
    /// file synced before already has its original kept there, which is left alone. Returns where the original is.
    /// </summary>
    public static string Save(string subtitlePath, IReadOnlyList<Cue> synced)
    {
        var backup = BackupPathFor(subtitlePath);
        var fresh = subtitlePath + ".sync.tmp";

        SrtWriter.Write(fresh, synced);

        try
        {
            if (File.Exists(backup)) File.Move(fresh, subtitlePath, overwrite: true);
            else
            {
                File.Move(subtitlePath, backup);

                try
                {
                    File.Move(fresh, subtitlePath);
                }
                catch
                {
                    // Never leave the film without its subtitles: the old file goes back.
                    File.Move(backup, subtitlePath);
                    throw;
                }
            }
        }
        catch
        {
            if (File.Exists(fresh)) File.Delete(fresh);
            throw;
        }

        return backup;
    }

    /// <summary>"1.0 s later", "0.5 s earlier".</summary>
    public static string DescribeShift(double seconds) =>
        Math.Abs(seconds) < 0.05
            ? "less than 0.1 s"
            : string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{Math.Abs(seconds):0.0} s {(seconds > 0 ? "later" : "earlier")}");
}
