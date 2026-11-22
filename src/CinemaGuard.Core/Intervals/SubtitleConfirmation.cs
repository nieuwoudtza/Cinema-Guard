using CinemaGuard.Core.Subtitles;

namespace CinemaGuard.Core.Intervals;

/// <summary>
/// The subtitles as a check on the speech model, which sometimes hears a filtered word that was not said ("Go!",
/// "gonna", "grazie" and "Godzilla" heard as GOD). Tested on four films, the subtitles were right every time the
/// two disagreed (owner, 2026-11-22).
/// </summary>
public static class SubtitleConfirmation
{
    /// <summary>Subtitles are often shown a little before or after the line is spoken.</summary>
    public const double LeewaySeconds = 0.3;

    /// <summary>A word the model heard, and why the subtitles say it was not said.</summary>
    public sealed record Dropped(Hit Hit, string Reason);

    /// <summary>
    /// Full transcript: a word the model heard while a subtitle line was on screen that does not have it is dropped.
    /// A word heard while no subtitle is shown (a scream, a mumble the subtitles leave out) is kept. Only for subtitles
    /// shown to line up with the speech (<paramref name="fit"/> accepted), which puts them on the transcript's timeline.
    /// </summary>
    public static List<Hit> OnScreen(
        IReadOnlyList<Hit> transcriptHits, IReadOnlyList<Cue> cues, SyncFit fit, HitCollectorOptions options, List<Dropped> dropped)
    {
        if (!fit.Accepted || cues.Count == 0) return [.. transcriptHits];

        var lines = cues
            .Select(cue => (Start: fit.Map(cue.Start.TotalSeconds), End: fit.Map(cue.End.TotalSeconds), Text: SubtitleFormatter.FormatCue(cue.Text, keepMasks: true)))
            .Where(line => line.End > line.Start)
            .OrderBy(line => line.Start)
            .ToList();

        var kept = new List<Hit>(transcriptHits.Count);

        foreach (var hit in transcriptHits)
        {
            if (!Checked(hit))
            {
                kept.Add(hit);
                continue;
            }

            var (from, to) = Spoken(hit, options);
            var shown = lines.Where(line => line.Start - LeewaySeconds <= to && from <= line.End + LeewaySeconds).ToList();

            if (shown.Count == 0 || shown.Any(line => Has(line.Text, hit.Label)))
            {
                kept.Add(hit);
                continue;
            }

            dropped.Add(new Dropped(hit, $"the subtitle on screen says \"{Shorten(string.Join(" / ", shown.Select(line => line.Text)))}\""));
        }

        return kept;
    }

    /// <summary>
    /// Subtitle-guided transcript: the model heard only the stretches around the lines with filtered words, so each of
    /// its words should be one the lines have. Each line's word is matched to the nearest word the model heard; a word
    /// the model heard more often than the lines around it say (a second GOD for one "Oh, God.") is dropped.
    /// </summary>
    /// <param name="reachSeconds">How far from its line a word may be heard: the audio the guided pass heard around it.</param>
    public static List<Hit> MatchLineCounts(
        IReadOnlyList<Hit> transcriptHits, IReadOnlyList<Cue> cues, HitCollectorOptions options, double reachSeconds, List<Dropped> dropped)
    {
        var full = options.WordsFull.ToHashSet(StringComparer.Ordinal);
        var single = options.WordsSingle.Where(w => !full.Contains(w)).ToList();

        // Every filtered word the lines have: (line start, line end, entry, masked).
        var said = new List<(double Start, double End, string Entry, bool Masked)>();

        foreach (var cue in cues)
        {
            var start = cue.Start.TotalSeconds;
            var end = cue.End.TotalSeconds;
            if (end <= start) continue;

            var formatted = SubtitleFormatter.FormatCue(cue.Text, keepMasks: true);
            if (formatted.Length == 0) continue;

            foreach (var match in SwearMatcher.Find(formatted, full).Concat(SwearMatcher.Find(formatted, single)))
                said.Add((start, end, match.Entry, false));

            foreach (var _ in SwearMatcher.FindMasked(formatted))
                said.Add((start, end, SwearMatcher.MaskedLabel, true));
        }

        // Every pairing of a heard word with a line's word it could be, nearest first; a masked word (f***) is any word,
        // so a named one is preferred.
        var pairs = new List<(int Hit, int Said, double Distance, bool Masked)>();

        for (var h = 0; h < transcriptHits.Count; h++)
        {
            var hit = transcriptHits[h];
            if (!Checked(hit)) continue;

            var (from, to) = Spoken(hit, options);

            for (var s = 0; s < said.Count; s++)
            {
                var line = said[s];
                if (!line.Masked && !string.Equals(line.Entry, hit.Label, StringComparison.Ordinal)) continue;

                var distance = Math.Max(0, Math.Max(line.Start - to, from - line.End));
                if (distance <= reachSeconds) pairs.Add((h, s, distance, line.Masked));
            }
        }

        var matchedHits = new HashSet<int>();
        var usedSaid = new HashSet<int>();

        foreach (var pair in pairs.OrderBy(p => p.Distance).ThenBy(p => p.Masked))
        {
            if (matchedHits.Contains(pair.Hit) || usedSaid.Contains(pair.Said)) continue;
            matchedHits.Add(pair.Hit);
            usedSaid.Add(pair.Said);
        }

        var kept = new List<Hit>(transcriptHits.Count);

        for (var h = 0; h < transcriptHits.Count; h++)
        {
            var hit = transcriptHits[h];

            if (!Checked(hit) || matchedHits.Contains(h)) kept.Add(hit);
            else dropped.Add(new Dropped(hit, "the subtitle lines around it have it fewer times than the model heard it"));
        }

        return kept;
    }

    /// <summary>Words the model heard; a word the transcript itself masked is left alone.</summary>
    private static bool Checked(Hit hit) => hit.Source is HitSource.English or HitSource.Multilingual;

    /// <summary>When the word (or, for a sentence-list word, its sentence) was spoken: the hit without its padding.</summary>
    private static (double From, double To) Spoken(Hit hit, HitCollectorOptions options)
    {
        var before = (hit.WholeCue ? options.LinePadBeforeMs : options.WordPadBeforeMs) / 1000.0;
        var after = (hit.WholeCue ? options.LinePadAfterMs : options.WordPadAfterMs) / 1000.0;
        var from = hit.Start + before;
        var to = hit.End - after;
        return to >= from ? (from, to) : ((from + to) / 2, (from + to) / 2);
    }

    private static bool Has(string text, string label) =>
        SwearMatcher.Find(text, [label]).Count > 0 || SwearMatcher.FindMasked(text).Count > 0;

    private static string Shorten(string text) => text.Length <= 80 ? text : text[..80] + "…";
}
