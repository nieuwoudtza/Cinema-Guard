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

    /// <summary>
    /// Full transcript: how far from a line with the word a heard copy of it is counted against that line. Further off,
    /// it is a word of its own (a scream between lines) and kept.
    /// </summary>
    public const double FullReachSeconds = 1.0;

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

        var entries = Entries(options);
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

            if (shown.Count == 0 || shown.Any(line => Has(line.Text, hit.Label, entries)))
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
    /// <param name="fit">
    /// Full transcript: puts the lines on the transcript's timeline; nothing is dropped unless it was accepted. Null for
    /// the guided transcript, which is on the subtitles' own timeline.
    /// </param>
    /// <param name="keepWithoutLine">
    /// Full transcript: a word with no line of it within reach (a scream between lines) is kept, and only a word heard
    /// more often than the line beside it has is dropped. Each model's words are counted on their own, as both hear the
    /// same word.
    /// </param>
    public static List<Hit> MatchLineCounts(
        IReadOnlyList<Hit> transcriptHits, IReadOnlyList<Cue> cues, HitCollectorOptions options, double reachSeconds, List<Dropped> dropped,
        SyncFit? fit = null, bool keepWithoutLine = false)
    {
        if (fit is { Accepted: false }) return [.. transcriptHits];

        var entries = Entries(options);

        // Every filtered word the lines have: its line, where in the line it sits (by its share of the text), its entry.
        var said = new List<(double Start, double End, double Estimate, string Entry, bool Masked)>();

        foreach (var cue in cues)
        {
            var start = fit?.Map(cue.Start.TotalSeconds) ?? cue.Start.TotalSeconds;
            var end = fit?.Map(cue.End.TotalSeconds) ?? cue.End.TotalSeconds;
            if (end <= start) continue;

            var formatted = SubtitleFormatter.FormatCue(cue.Text, keepMasks: true);
            if (formatted.Length == 0) continue;

            double At(WordMatch match) => start + (match.Index + match.Length / 2.0) / formatted.Length * (end - start);

            foreach (var match in SwearMatcher.Find(formatted, entries))
                said.Add((start, end, At(match), match.Entry, false));

            foreach (var match in SwearMatcher.FindMasked(formatted))
                said.Add((start, end, At(match), SwearMatcher.MaskedLabel, true));
        }

        // Every pairing of a heard word with a line's word it could be: nearest its line first, then nearest where it
        // sits in the line; a masked word (f***) is any word, so a named one is preferred.
        var pairs = new List<(int Hit, int Said, double Distance, double FromEstimate, bool Masked)>();

        for (var h = 0; h < transcriptHits.Count; h++)
        {
            var hit = transcriptHits[h];
            if (!Checked(hit)) continue;

            var (from, to) = Spoken(hit, options);

            for (var s = 0; s < said.Count; s++)
            {
                var line = said[s];
                if (!line.Masked && !Related(line.Entry, hit.Label)) continue;

                var distance = Math.Max(0, Math.Max(line.Start - to, from - line.End));
                if (distance <= reachSeconds) pairs.Add((h, s, distance, Math.Abs((from + to) / 2 - line.Estimate), line.Masked));
            }
        }

        var matchedHits = new HashSet<int>();
        var usedSaid = new HashSet<(HitSource, int)>();

        foreach (var pair in pairs.OrderBy(p => p.Distance).ThenBy(p => p.Masked).ThenBy(p => p.FromEstimate))
        {
            var source = transcriptHits[pair.Hit].Source;
            if (matchedHits.Contains(pair.Hit) || usedSaid.Contains((source, pair.Said))) continue;
            matchedHits.Add(pair.Hit);
            usedSaid.Add((source, pair.Said));
        }

        var withLine = pairs.Select(pair => pair.Hit).ToHashSet();
        var kept = new List<Hit>(transcriptHits.Count);

        for (var h = 0; h < transcriptHits.Count; h++)
        {
            var hit = transcriptHits[h];

            if (!Checked(hit) || matchedHits.Contains(h) || (keepWithoutLine && !withLine.Contains(h))) kept.Add(hit);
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

    private static List<string> Entries(HitCollectorOptions options) =>
        options.WordsFull.Concat(options.WordsSingle).Distinct(StringComparer.Ordinal).ToList();

    /// <summary>
    /// The line has the word, or a form of it: the model often splits or shortens a word the subtitles write whole
    /// ("fuckwits" heard as "fuck wits", "goddamn" as "god damn", "goddam" for "goddamn"). Only filtered words count
    /// as forms, so "Godzilla" never confirms GOD.
    /// </summary>
    private static bool Has(string text, string label, IReadOnlyCollection<string> entries) =>
        SwearMatcher.FindMasked(text).Count > 0 || SwearMatcher.Find(text, entries).Any(match => Related(match.Entry, label));

    /// <summary>One filtered word is a form of the other: FUCK and FUCKING, GOD and GODDAMN, GODDAM and GODDAMN.</summary>
    internal static bool Related(string a, string b) =>
        a.Contains(b, StringComparison.Ordinal) || b.Contains(a, StringComparison.Ordinal);

    private static string Shorten(string text) => text.Length <= 80 ? text : text[..80] + "…";
}
