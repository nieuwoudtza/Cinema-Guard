using System.Text;
using CinemaGuard.Core.Intervals;
using CinemaGuard.Core.Media;
using CinemaGuard.Core.Phonon;
using CinemaGuard.Core.Subtitles;

namespace CinemaGuard.Core.Pipeline;

/// <summary>A stretch of the audio, in seconds on the audio's own timeline.</summary>
public sealed record AudioWindow(double Start, double End)
{
    public double Duration => End - Start;
}

/// <summary>
/// "Transcribe only around the subtitles' words": the speech model hears a few seconds around each subtitle line
/// with a filtered word, rather than the whole film, and (with Mute only the dialogue channels) each channel only
/// around the words found. The windows are joined into one wav with a little silence between them, so the model
/// loads once; its words are then put back on the film's timeline (<see cref="WindowMap"/>).
/// </summary>
public static class GuidedSpeech
{
    /// <summary>
    /// The recommended audio kept either side of a line or a word: subtitles shown a little early or late, and the words
    /// around it. Settings → Transcription changes it (<see cref="Settings.AppSettings.SubtitleGuidedPadMs"/>).
    /// </summary>
    public const double DefaultPadSeconds = 2.0;

    /// <summary>Windows closer together than this are heard as one.</summary>
    public const double JoinGapSeconds = 1.0;

    /// <summary>Silence between the windows in the joined wav, so the model never runs one window's words into the next.</summary>
    public const double SilenceSeconds = 1.0;

    /// <summary>Windows covering more of the film than this save too little: the whole film is transcribed instead.</summary>
    public const double MostOfTheFilm = 0.7;

    /// <summary>The out-of-sync check needs at least this many single words in the subtitles to judge by.</summary>
    public const int SyncCheckMinimumWords = 4;

    /// <summary>The windows around every subtitle line with a filtered (or masked) word.</summary>
    public static List<AudioWindow> ForSubtitles(
        IReadOnlyList<Cue> cues, HitCollectorOptions options, double duration, double padSeconds = DefaultPadSeconds)
    {
        var entries = options.WordsFull.Concat(options.WordsSingle).Distinct(StringComparer.Ordinal).ToList();
        var windows = new List<AudioWindow>();

        foreach (var cue in cues)
        {
            var start = cue.Start.TotalSeconds;
            var end = cue.End.TotalSeconds;
            if (end <= start) continue;

            // Masks kept, as HitCollector reads them: a censored f*** is a word to hear too.
            var formatted = SubtitleFormatter.FormatCue(cue.Text, keepMasks: true);
            if (formatted.Length == 0) continue;
            if (SwearMatcher.Find(formatted, entries).Count == 0 && SwearMatcher.FindMasked(formatted).Count == 0) continue;

            windows.Add(new AudioWindow(start - padSeconds, end + padSeconds));
        }

        return Merge(windows, duration);
    }

    /// <summary>The windows around words already found.</summary>
    public static List<AudioWindow> ForHits(IEnumerable<Hit> hits, double duration, double padSeconds = DefaultPadSeconds) =>
        Merge(hits.Where(hit => hit.End > hit.Start).Select(hit => new AudioWindow(hit.Start - padSeconds, hit.End + padSeconds)), duration);

    public static double PadSeconds(Settings.AppSettings settings) => settings.SubtitleGuidedPadMs / 1000.0;

    /// <summary>Sorted, inside the audio, and joined where they overlap or nearly touch.</summary>
    public static List<AudioWindow> Merge(IEnumerable<AudioWindow> windows, double duration)
    {
        var clamped = windows
            .Select(window => new AudioWindow(Math.Max(0, window.Start), duration > 0 ? Math.Min(duration, window.End) : window.End))
            .Where(window => window.End > window.Start)
            .OrderBy(window => window.Start)
            .ToList();

        var merged = new List<AudioWindow>(clamped.Count);

        foreach (var window in clamped)
        {
            if (merged.Count > 0 && window.Start <= merged[^1].End + JoinGapSeconds)
            {
                if (window.End > merged[^1].End) merged[^1] = merged[^1] with { End = window.End };
            }
            else
            {
                merged.Add(window);
            }
        }

        return merged;
    }

    public static double Covered(IEnumerable<AudioWindow> windows) => windows.Sum(window => window.Duration);

    /// <summary>
    /// The subtitles' single words the guided transcript heard, of all of them. A word it did not hear is still muted
    /// where the subtitles place it; many unheard ones mean the subtitles are out of step with the audio, so the
    /// windows missed the speech.
    /// </summary>
    public static (int Heard, int Total) Coverage(HitSet hits, IReadOnlyList<Cue> cues, HitCollectorOptions options)
    {
        var total = HitCollector.FromSubtitles(cues, SyncFit.Identity, options, []).Count(hit => !hit.WholeCue);
        var unheard = hits.Hits.Count(hit => hit.Source == HitSource.Subtitle && !hit.WholeCue);
        return (Math.Max(0, total - unheard), total);
    }

    public static bool LooksOutOfSync(int heard, int total) => total >= SyncCheckMinimumWords && heard * 2 < total;

    /// <summary>A film's full subtitles have 8 to 15 lines a minute; fewer than this are forced or partial ones.</summary>
    public const double FewestLinesPerMinute = 2.0;

    /// <summary>
    /// Subtitles too sparse to be the whole dialogue: forced subtitles (only the foreign lines, signs) or a partial
    /// file. They cannot say where the words are; the whole film is heard instead.
    /// </summary>
    public static bool LooksPartial(IReadOnlyList<Cue> cues, double duration) =>
        duration >= 600 && cues.Count < duration / 60 * FewestLinesPerMinute;

    /// <summary>Writes the windows of <paramref name="source"/> one after another, with silence between, as a mono 16-bit wav.</summary>
    public static WindowMap WriteJoined(MonoWavReader source, IReadOnlyList<AudioWindow> windows, string targetPath) =>
        WriteJoined([(null, source, windows)], targetPath);

    /// <summary>
    /// The windows of several sources (the dialogue channels) in one wav, source after source, so the model hears
    /// them all in one call. Each piece remembers its source; <see cref="WindowMap.MapBack"/> takes one source's words.
    /// </summary>
    public static WindowMap WriteJoined(
        IReadOnlyList<(string? Source, MonoWavReader Reader, IReadOnlyList<AudioWindow> Windows)> sources, string targetPath)
    {
        var rate = sources.Count > 0 ? sources[0].Reader.SampleRate : 16000;
        if (sources.Any(s => s.Reader.SampleRate != rate)) throw new InvalidDataException("The channels' sample rates differ.");
        var silence = new byte[(int)(SilenceSeconds * rate) * 2];
        var pieces = new List<WindowMap.Piece>(sources.Sum(s => s.Windows.Count));
        long samples = 0;

        using var stream = new FileStream(targetPath, FileMode.Create, FileAccess.Write, FileShare.Read);
        using var writer = new BinaryWriter(stream, Encoding.ASCII, leaveOpen: true);

        // The header's sizes are filled in once the length is known.
        writer.Write("RIFF"u8);
        writer.Write(0);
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
        writer.Write(0);

        foreach (var (name, source, windows) in sources)
        foreach (var window in windows)
        {
            if (pieces.Count > 0)
            {
                writer.Write(silence);
                samples += silence.Length / 2;
            }

            var joinedStart = samples / (double)rate;
            long written = 0;

            // A long window (a film full of words) is read a minute at a time.
            for (var from = window.Start; from < window.End; from += 60)
            {
                var chunk = source.Read(from, Math.Min(window.End, from + 60));
                if (chunk.Length == 0) break;

                var bytes = new byte[chunk.Length * 2];
                for (var i = 0; i < chunk.Length; i++)
                {
                    var value = (short)Math.Clamp(Math.Round(chunk[i] * 32768f), short.MinValue, short.MaxValue);
                    bytes[i * 2] = (byte)value;
                    bytes[i * 2 + 1] = (byte)(value >> 8);
                }

                writer.Write(bytes);
                written += chunk.Length;
            }

            // Cut short at the end of the audio: the piece is as long as what was there.
            if (written == 0) continue;

            samples += written;
            pieces.Add(new WindowMap.Piece(joinedStart, written / (double)rate, window.Start, name));
        }

        var dataBytes = samples * 2;
        writer.Seek(4, SeekOrigin.Begin);
        writer.Write((int)Math.Min(int.MaxValue, 36 + dataBytes));
        writer.Seek(40, SeekOrigin.Begin);
        writer.Write((int)Math.Min(int.MaxValue, dataBytes));

        return new WindowMap(pieces, samples / (double)rate);
    }
}

/// <summary>Where each window sits in the joined wav, to put the model's words back on the film's timeline.</summary>
public sealed class WindowMap
{
    /// <param name="JoinedStart">Where the window starts in the joined wav.</param>
    /// <param name="Length">How long it is there.</param>
    /// <param name="SourceStart">Where it starts in the film's audio.</param>
    /// <param name="Source">Which audio it was cut from (a channel), when the wav joins several.</param>
    public sealed record Piece(double JoinedStart, double Length, double SourceStart, string? Source = null)
    {
        public double JoinedEnd => JoinedStart + Length;
    }

    public IReadOnlyList<Piece> Pieces { get; }

    /// <summary>The joined wav's length, silences included.</summary>
    public double JoinedSeconds { get; }

    public WindowMap(IReadOnlyList<Piece> pieces, double joinedSeconds)
    {
        Pieces = pieces;
        JoinedSeconds = joinedSeconds;
    }

    /// <summary>The piece a moment of the joined wav falls in; -1 in a silence between them.</summary>
    public int PieceAt(double joined)
    {
        int low = 0, high = Pieces.Count - 1;

        while (low <= high)
        {
            var middle = (low + high) / 2;
            var piece = Pieces[middle];

            if (joined < piece.JoinedStart) high = middle - 1;
            else if (joined > piece.JoinedEnd) low = middle + 1;
            else return middle;
        }

        return -1;
    }

    private static double ToSource(Piece piece, double joined) =>
        piece.SourceStart + Math.Clamp(joined, piece.JoinedStart, piece.JoinedEnd) - piece.JoinedStart;

    /// <summary>
    /// The transcript of the joined wav on the film's timeline. A word belongs to the piece its middle falls in; one in
    /// a silence (a model's guess at nothing) is dropped. A sentence that ran over a silence is split at it.
    /// </summary>
    /// <param name="source">Only the words heard in this source's pieces (a channel), when the wav joins several.</param>
    public PhononResult MapBack(PhononResult joined, string? source = null)
    {
        var words = new List<(PhononWord Word, int Piece, double JoinedMiddle)>();
        var mine = Pieces.Where(piece => piece.Source == source).ToList();

        foreach (var word in joined.Words)
        {
            var middle = (word.Start + word.End) / 2;
            var index = PieceAt(middle);
            if (index < 0 || Pieces[index].Source != source) continue;

            var piece = Pieces[index];
            words.Add((new PhononWord { Start = ToSource(piece, word.Start), End = ToSource(piece, word.End), Text = word.Text }, index, middle));
        }

        var segments = new List<PhononSegment>();

        foreach (var segment in joined.Segments)
        {
            var touched = new List<int>();
            for (var index = 0; index < Pieces.Count; index++)
            {
                var piece = Pieces[index];
                if (piece.Source == source && segment.Start < piece.JoinedEnd && segment.End > piece.JoinedStart) touched.Add(index);
            }

            foreach (var index in touched)
            {
                var piece = Pieces[index];
                var text = touched.Count == 1
                    ? segment.Text
                    : string.Join(" ", words
                        .Where(w => w.Piece == index && w.JoinedMiddle >= segment.Start && w.JoinedMiddle <= segment.End)
                        .Select(w => w.Word.Text.Trim()));

                if (string.IsNullOrWhiteSpace(text)) continue;

                segments.Add(new PhononSegment
                {
                    Start = ToSource(piece, Math.Max(segment.Start, piece.JoinedStart)),
                    End = ToSource(piece, Math.Min(segment.End, piece.JoinedEnd)),
                    Text = text,
                });
            }
        }

        var mappedWords = words.Select(w => w.Word).OrderBy(w => w.Start).ToList();
        segments.Sort((a, b) => a.Start.CompareTo(b.Start));

        return new PhononResult
        {
            Text = string.Join(" ", segments.Select(segment => segment.Text.Trim())),
            Segments = segments,
            Words = mappedWords,
            DurationSeconds = mine.Count > 0 ? mine[^1].SourceStart + mine[^1].Length : 0,
            Truncated = joined.Truncated,
        };
    }
}
