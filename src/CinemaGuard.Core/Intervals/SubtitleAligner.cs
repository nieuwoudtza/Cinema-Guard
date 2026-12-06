using CinemaGuard.Core.Phonon;
using CinemaGuard.Core.Subtitles;

namespace CinemaGuard.Core.Intervals;

/// <summary>
/// Fits the subtitle file onto the transcript. A downloaded or ripped SRT is often timed for another
/// frame rate (24.000 against 23.976 is common, which is 6 seconds late by the end of a film).
/// Anchors are cue words that appear exactly once within a window around their estimated time;
/// a robust least-squares line through them gives the mapping.
/// </summary>
public sealed record SyncFit(bool Accepted, double Slope, double Intercept, int Anchors, double MedianResidual)
{
    public static SyncFit Identity { get; } = new(false, 1, 0, 0, 0);

    public double Map(double seconds) => Accepted ? Slope * seconds + Intercept : seconds;
}

public static class SubtitleAligner
{
    private const double SearchWindowSeconds = 15;
    private const double OutlierResidual = 1.0;
    private const double AcceptMedianResidual = 0.4;
    private const int MinimumAnchors = 30;
    private const double SlopeTolerance = 0.05;

    private static readonly HashSet<string> StopWords = new(StringComparer.Ordinal)
    {
        "THE", "AND", "YOU", "THAT", "THIS", "WHAT", "WITH", "HAVE", "THERE", "THEY", "THEIR",
        "ABOUT", "WHICH", "WHEN", "WHERE", "WOULD", "COULD", "SHOULD", "BECAUSE", "BEEN", "FROM",
        "JUST", "KNOW", "LIKE", "WELL", "RIGHT", "GET", "GOT", "GOING", "WANT", "YEAH", "OKAY",
        "WELL", "DON'T", "DIDN'T", "DOESN'T", "ISN'T", "AREN'T", "CAN'T", "WON'T",
    };

    public static SyncFit Fit(IReadOnlyList<Cue> cues, PhononResult transcript)
    {
        if (cues.Count == 0 || transcript.Words.Count == 0) return SyncFit.Identity;

        var index = BuildWordIndex(transcript);
        var anchors = new List<(double Subtitle, double Transcript)>();

        foreach (var (estimate, token) in Tokens(cues))
        {
            if (!index.TryGetValue(token, out var times)) continue;

            var matches = times.Where(t => Math.Abs(t - estimate) <= SearchWindowSeconds).ToList();

            // Exactly one plausible word: this anchor is unambiguous.
            if (matches.Count == 1) anchors.Add((estimate, matches[0]));

            if (anchors.Count >= 6000) break;
        }

        return Solve(anchors);
    }

    /// <summary>
    /// The fit Sync subtitles saves: each line's first three words found where they are heard, so a line comes up as its
    /// speech starts. <see cref="Fit"/> places a word by where it sits in its line's time, and a line stays up after its
    /// words end, so its fit shows lines about a quarter of a second before their speech: fine for finding words, not for
    /// reading them. Only a line whose first three words are heard once near it counts.
    /// </summary>
    public static SyncFit FitLineStarts(IReadOnlyList<Cue> cues, PhononResult transcript)
    {
        if (cues.Count == 0 || transcript.Words.Count == 0) return SyncFit.Identity;

        var words = transcript.Words
            .Select(word => (word.Start, Text: SwearMatcher.NormaliseWord(word.Text)))
            .Where(word => word.Text.Length > 0)
            .OrderBy(word => word.Start)
            .ToList();
        var starts = words.Select(word => word.Start).ToList();
        var anchors = new List<(double Subtitle, double Transcript)>();

        foreach (var cue in cues)
        {
            var first = SubtitleFormatter.FormatCue(cue.Text)
                .Split(' ', StringSplitOptions.RemoveEmptyEntries)
                .Select(SwearMatcher.NormaliseWord)
                .Where(word => word.Length > 0)
                .Take(3)
                .ToArray();
            if (first.Length < 3) continue;

            var shown = cue.Start.TotalSeconds;
            var from = starts.BinarySearch(shown - SearchWindowSeconds);
            if (from < 0) from = ~from;

            int found = -1, count = 0;
            for (var i = from; i + 2 < words.Count && starts[i] <= shown + SearchWindowSeconds; i++)
            {
                if (words[i].Text != first[0] || words[i + 1].Text != first[1] || words[i + 2].Text != first[2]) continue;
                found = i;
                count++;
            }

            if (count == 1) anchors.Add((shown, starts[found]));
        }

        var fit = Solve(anchors);
        if (!fit.Accepted) return fit;

        // A drift smaller than the speech model's own timing over the whole span is noise, not another frame rate (24 against
        // 23.976 fps is 5 s over a film): the lines are moved by one amount, the middle of what the anchors on the line say.
        var span = anchors.Max(a => a.Subtitle) - anchors.Min(a => a.Subtitle);
        if (Math.Abs(fit.Slope - 1) * span >= NoDriftSeconds) return fit;

        var gaps = anchors
            .Where(a => Math.Abs(fit.Map(a.Subtitle) - a.Transcript) <= OutlierResidual)
            .Select(a => a.Transcript - a.Subtitle)
            .OrderBy(gap => gap)
            .ToList();

        return fit with { Slope = 1, Intercept = gaps[gaps.Count / 2] };
    }

    /// <summary>A drift under this over the whole film is treated as none (<see cref="FitLineStarts"/>).</summary>
    private const double NoDriftSeconds = 0.25;

    /// <summary>A straight line through the anchors, refitted without those more than a second off it; Identity unless it fits well.</summary>
    private static SyncFit Solve(List<(double Subtitle, double Transcript)> anchors)
    {
        if (anchors.Count < MinimumAnchors) return SyncFit.Identity;

        var (slope, intercept) = LeastSquares(anchors);

        for (var pass = 0; pass < 5; pass++)
        {
            var kept = anchors.Where(a => Math.Abs(slope * a.Subtitle + intercept - a.Transcript) <= OutlierResidual).ToList();
            if (kept.Count < MinimumAnchors) return SyncFit.Identity;

            var changed = kept.Count != anchors.Count;
            anchors = kept;
            (slope, intercept) = LeastSquares(anchors);
            if (!changed) break;
        }

        var residuals = anchors.Select(a => Math.Abs(slope * a.Subtitle + intercept - a.Transcript)).OrderBy(r => r).ToList();
        var median = residuals[residuals.Count / 2];

        var accepted = anchors.Count >= MinimumAnchors &&
                       median <= AcceptMedianResidual &&
                       slope >= 1 - SlopeTolerance &&
                       slope <= 1 + SlopeTolerance;

        return accepted
            ? new SyncFit(true, slope, intercept, anchors.Count, median)
            : SyncFit.Identity with { Anchors = anchors.Count, MedianResidual = median };
    }

    /// <summary>The longest gap <see cref="FitForSync"/> looks for: an intro or a studio logo the subtitles were not made with.</summary>
    public const double LongestOffsetSeconds = 300;

    private const double OffsetBinSeconds = 0.5;
    private const double LeastOffsetVotes = 10;

    /// <summary>
    /// The speeds a subtitle file made for another release runs at, against the film: 23.976, 24 and 25 frames a second
    /// against each other. 25 against 23.976 is over 3 minutes by the end of a film, too far for one offset to find.
    /// </summary>
    private static readonly double[] FrameRateRatios =
        [1, 25 / 23.976, 23.976 / 25, 24 / 23.976, 23.976 / 24, 25.0 / 24, 24.0 / 25];

    /// <summary>
    /// The fit Sync subtitles saves (<see cref="FitLineStarts"/>), for a file that may be far out: a gap of up to
    /// <paramref name="longestOffset"/> seconds, and a file made for another frame rate. Each common frame-rate ratio is
    /// tried and the one most lines agree with is kept; the file's own speed wins when it does about as well.
    /// </summary>
    public static SyncFit FitForSync(IReadOnlyList<Cue> cues, PhononResult transcript, double longestOffset = LongestOffsetSeconds)
    {
        var fits = FrameRateRatios
            .Select(ratio =>
            {
                var scaled = ratio == 1 ? cues : Moved(cues, ratio, 0);
                var fit = FitAnyOffset(scaled, transcript, longestOffset);

                // t = slope * (ratio * s) + intercept, for a line at s in the original file.
                return (Ratio: ratio, Fit: fit with { Slope = fit.Slope * ratio });
            })
            .Where(entry => entry.Fit.Accepted)
            .ToList();

        if (fits.Count == 0) return SyncFit.Identity;

        var best = fits.MaxBy(entry => entry.Fit.Anchors);
        var own = fits.FirstOrDefault(entry => entry.Ratio == 1);
        return own.Fit is not null && own.Fit.Anchors >= best.Fit.Anchors * 0.9 ? own.Fit : best.Fit;
    }

    private static List<Cue> Moved(IReadOnlyList<Cue> cues, double scale, double offset) =>
        cues.Select(cue => new Cue
        {
            Start = TimeSpan.FromSeconds(cue.Start.TotalSeconds * scale + offset),
            End = TimeSpan.FromSeconds(cue.End.TotalSeconds * scale + offset),
            Text = cue.Text,
        }).ToList();

    /// <summary>
    /// <see cref="FitLineStarts"/> for subtitles that may be far out: it only looks <see cref="SearchWindowSeconds"/> either
    /// side of a line, so a gap of a minute is first found roughly (<see cref="RoughOffset"/>), the lines moved by it,
    /// fitted, and the two put together. A file that is close already is fitted as it is.
    /// </summary>
    private static SyncFit FitAnyOffset(IReadOnlyList<Cue> cues, PhononResult transcript, double longestOffset)
    {
        var direct = FitLineStarts(cues, transcript);
        if (RoughOffset(cues, transcript, longestOffset) is not { } rough || Math.Abs(rough) < SearchWindowSeconds / 3) return direct;

        var moved = cues.Select(cue => new Cue { Start = cue.Start + TimeSpan.FromSeconds(rough), End = cue.End + TimeSpan.FromSeconds(rough), Text = cue.Text }).ToList();
        var fit = FitLineStarts(moved, transcript);
        if (!fit.Accepted || (direct.Accepted && direct.Anchors >= fit.Anchors)) return direct;

        // t = slope * (s + rough) + intercept, for a line at s in the original file.
        return fit with { Intercept = fit.Slope * rough + fit.Intercept };
    }

    /// <summary>
    /// Roughly how far the speech is after the subtitles (negative: before), to half a second: every subtitle word votes
    /// for each gap to the same word in the transcript, a word heard often voting less. The gap most votes agree on wins;
    /// null when no gap stands out.
    /// </summary>
    public static double? RoughOffset(IReadOnlyList<Cue> cues, PhononResult transcript, double longestOffset = LongestOffsetSeconds)
    {
        if (cues.Count == 0 || transcript.Words.Count == 0) return null;

        var index = BuildWordIndex(transcript);
        var votes = new Dictionary<int, double>();

        foreach (var (estimate, token) in Tokens(cues))
        {
            if (!index.TryGetValue(token, out var times)) continue;

            var near = times.Where(t => Math.Abs(t - estimate) <= longestOffset).ToList();
            if (near.Count == 0) continue;

            foreach (var time in near)
            {
                var bin = (int)Math.Round((time - estimate) / OffsetBinSeconds);
                votes[bin] = votes.GetValueOrDefault(bin) + 1.0 / near.Count;
            }
        }

        if (votes.Count == 0) return null;

        // A gap's votes with its neighbours': the speech model's timing spreads one gap over a bin or two.
        var (best, score) = votes.Keys
            .Select(bin => (Bin: bin, Score: votes.GetValueOrDefault(bin - 1) + votes[bin] + votes.GetValueOrDefault(bin + 1)))
            .MaxBy(entry => entry.Score);

        return score >= LeastOffsetVotes ? best * OffsetBinSeconds : null;
    }

    /// <summary>
    /// The subtitle words worth matching (five letters or more, not a common word), each with where in its line it should
    /// be heard: its place in the line's text, spread over the line's time.
    /// </summary>
    private static IEnumerable<(double Estimate, string Token)> Tokens(IReadOnlyList<Cue> cues)
    {
        foreach (var cue in cues)
        {
            var duration = cue.End.TotalSeconds - cue.Start.TotalSeconds;
            if (duration <= 0.2) continue;

            var formatted = SubtitleFormatter.FormatCue(cue.Text);
            if (formatted.Length < 8) continue;

            var searchFrom = 0;

            foreach (var rawToken in formatted.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                var token = rawToken.Trim('-', '\'', '"', '.', ',', '?', '!').ToUpperInvariant();
                if (token.Length < 5 || StopWords.Contains(token)) continue;

                var position = formatted.IndexOf(rawToken, searchFrom, StringComparison.Ordinal);
                if (position < 0) position = searchFrom;
                searchFrom = Math.Min(formatted.Length, position + rawToken.Length);

                yield return (cue.Start.TotalSeconds + (position + rawToken.Length / 2.0) / formatted.Length * duration, token);
            }
        }
    }

    private static Dictionary<string, List<double>> BuildWordIndex(PhononResult transcript)
    {
        var index = new Dictionary<string, List<double>>(StringComparer.Ordinal);

        foreach (var word in transcript.Words)
        {
            var normalised = SwearMatcher.NormaliseWord(word.Text);
            if (normalised.Length < 5) continue;

            if (!index.TryGetValue(normalised, out var list))
            {
                list = [];
                index[normalised] = list;
            }

            list.Add(word.Start);
        }

        foreach (var list in index.Values) list.Sort();
        return index;
    }

    private static (double Slope, double Intercept) LeastSquares(List<(double Subtitle, double Transcript)> points)
    {
        var count = points.Count;
        var meanX = points.Average(p => p.Subtitle);
        var meanY = points.Average(p => p.Transcript);

        double numerator = 0, denominator = 0;
        foreach (var (x, y) in points)
        {
            numerator += (x - meanX) * (y - meanY);
            denominator += (x - meanX) * (x - meanX);
        }

        var slope = denominator <= 1e-9 ? 1.0 : numerator / denominator;
        return (slope, meanY - slope * meanX);
    }
}
