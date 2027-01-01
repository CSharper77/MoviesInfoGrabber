using System.Text;
using System.Text.RegularExpressions;
using MovieInfo.Core.Models;

namespace MovieInfo.Core.Utilities;

/// <summary>
/// Word-timestamp-driven Smart Cinema Subtitle Segmenter.
/// Produces theatrical/streaming-quality cues:
/// - Max 42 chars/line, max 2 lines (84 chars/cue)
/// - 1.0s - 6.0s cue duration with natural reading tail and zero overlap
/// - Splits preferentially on sentence punctuation, natural speech pauses, and clauses
/// - Balanced / bottom-heavy 2-line wrapping that avoids dangling articles & prepositions
/// </summary>
public static partial class SmartCinemaSegmenter
{
    private static readonly HashSet<string> WeakLineEndWords = new(StringComparer.OrdinalIgnoreCase)
    {
        // English articles, prepositions, auxiliary connectors
        "a", "an", "the", "to", "of", "in", "on", "at", "by", "for", "with", "from", "into", "onto",
        "my", "your", "his", "her", "its", "our", "their", "this", "that", "these", "those",
        "and", "or", "but", "if", "as", "is", "are", "was", "were", "be", "not", "no",
        // French
        "le", "la", "les", "un", "une", "des", "de", "du", "au", "aux", "en", "à", "dans", "pour", "par", "avec", "et", "ou", "ne",
        // Spanish / Italian / Portuguese
        "el", "los", "las", "del", "al", "con", "sin", "por", "para", "que", "y", "o", "il", "lo", "gli", "di", "da", "e",
        // German
        "der", "die", "das", "ein", "eine", "dem", "den", "des", "im", "am", "zu", "von", "mit", "und", "oder",
        // Arabic prepositions & particles
        "في", "من", "إلى", "على", "عن", "مع", "أن", "إن", "لا", "ما", "هل", "قد", "لم", "لن", "و", "أو"
    };

    private static readonly HashSet<string> ConjunctionStartWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "and", "but", "or", "so", "because", "when", "while", "where", "then", "that", "which", "who",
        "if", "though", "although", "unless", "until", "since", "before", "after",
        "et", "mais", "ou", "donc", "car", "quand", "alors", "que", "qui", "si",
        "pero", "porque", "cuando", "mientras", "aunque", "sino",
        "aber", "oder", "weil", "wenn", "dass", "obwohl",
        "لكن", "ولكن", "أو", "لأن", "عندما", "بينما", "إذا", "حتى", "ثم"
    };

    [GeneratedRegex(@"^(?:(?<sh>\d{1,2}):)?(?<sm>\d{2}):(?<ss>\d{2})[,\.](?<sms>\d{1,3})\s*-->\s*(?:(?<eh>\d{1,2}):)?(?<em>\d{2}):(?<es>\d{2})[,\.](?<ems>\d{1,3})")]
    private static partial Regex CueTimestampRegex();

    [GeneratedRegex(@"\s+")]
    private static partial Regex MultiSpaceRegex();

    public static List<SubtitleCue> Segment(
        IReadOnlyList<TimedWord> rawWords,
        SubtitleSegmentOptions? options = null)
    {
        options ??= SubtitleSegmentOptions.Default;
        var words = NormalizeWords(rawWords);
        if (words.Count == 0)
            return [];

        // 1. Partition word stream at hard pauses so distinct dialogue turns never bleed together
        var utterances = SplitAtHardPauses(words, options.HardPauseSeconds);

        // 2. Segment each utterance into cinema-sized cues
        var draftCues = new List<(double Start, double End, string Text)>();
        foreach (var utterance in utterances)
        {
            SegmentUtterance(utterance, options, draftCues);
        }

        if (draftCues.Count == 0)
            return [];

        // 3. Polish timings: enforce 1.0s-6.0s duration, add gentle reading tail, eliminate overlaps
        return PolishTimings(draftCues, options);
    }

    public static string WrapCinemaLines(
        string text,
        int maxCharsPerLine = 42,
        int maxLines = 2)
    {
        if (string.IsNullOrWhiteSpace(text))
            return string.Empty;

        var normalized = text.Replace("\r\n", "\n").Replace("\r", "\n").Trim();

        // Preserve explicit two-speaker dialogue lines (e.g. "- Hello.\n- Hi there.")
        var existingLines = normalized
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        if (existingLines.Length == 2 &&
            (existingLines[0].StartsWith('-') || existingLines[1].StartsWith('-')))
        {
            var l1 = TrimExcessSpaces(existingLines[0]);
            var l2 = TrimExcessSpaces(existingLines[1]);
            if (l1.Length <= maxCharsPerLine && l2.Length <= maxCharsPerLine)
                return $"{l1}\n{l2}";
        }

        var flat = TrimExcessSpaces(string.Join(' ', existingLines));
        if (flat.Length <= maxCharsPerLine || maxLines <= 1)
            return flat;

        // If flat text fits into 2 lines, find the optimal balanced/punctuation-aware split point
        var splitPos = FindBestTwoLineBreak(flat, maxCharsPerLine);
        if (splitPos > 0)
        {
            var line1 = flat[..splitPos].Trim();
            var line2 = flat[splitPos..].Trim();
            if (line1.Length > 0 && line2.Length > 0)
                return $"{line1}\n{line2}";
        }

        // Greedy fallback when text exceeds 2 * maxCharsPerLine (e.g. very verbose translated line)
        return GreedyWrap(flat, maxCharsPerLine, maxLines);
    }

    /// <summary>
    /// Reflows a translated cue to adhere to Smart Cinema line limits (42 chars/line, max 2 lines).
    /// If a translated cue expands well beyond 84 chars and has sufficient duration (>= 2.0s),
    /// splits it proportionally into two clean consecutive cues.
    /// </summary>
    public static List<SubtitleCue> ReflowTranslatedCues(
        IReadOnlyList<SubtitleCue> cues,
        SubtitleSegmentOptions? options = null)
    {
        options ??= SubtitleSegmentOptions.Default;
        var maxCueChars = options.MaxCharsPerLine * options.MaxLines;
        var expanded = new List<(double Start, double End, string Text)>(cues.Count);

        foreach (var cue in cues)
        {
            var clean = cue.Text.Replace("\r\n", "\n").Replace("\r", "\n").Trim();
            if (string.IsNullOrWhiteSpace(clean))
                continue;

            var flat = TrimExcessSpaces(clean.Replace('\n', ' '));
            var duration = cue.EndSeconds - cue.StartSeconds;

            // Check if explicit two-speaker dialogue already fits
            var rawLines = clean.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (rawLines.Length == 2 &&
                (rawLines[0].StartsWith('-') || rawLines[1].StartsWith('-')) &&
                rawLines[0].Length <= options.MaxCharsPerLine &&
                rawLines[1].Length <= options.MaxCharsPerLine)
            {
                expanded.Add((cue.StartSeconds, cue.EndSeconds, $"{rawLines[0]}\n{rawLines[1]}"));
                continue;
            }

            if (flat.Length <= maxCueChars || duration < options.MinDurationSeconds * 2.0)
            {
                var wrapped = WrapCinemaLines(clean, options.MaxCharsPerLine, options.MaxLines);
                expanded.Add((cue.StartSeconds, cue.EndSeconds, wrapped));
                continue;
            }

            // Translated line expanded significantly — split cleanly into two balanced sub-cues
            var midSplit = FindBestBalancedSplitIndex(flat);
            if (midSplit > 0 && midSplit < flat.Length)
            {
                var part1 = flat[..midSplit].Trim();
                var part2 = flat[midSplit..].Trim();
                if (part1.Length > 0 && part2.Length > 0)
                {
                    var ratio = Math.Clamp(part1.Length / (double)(part1.Length + part2.Length), 0.30, 0.70);
                    var splitTime = cue.StartSeconds + duration * ratio;
                    var end1 = Math.Max(cue.StartSeconds + options.MinDurationSeconds, splitTime - options.MinGapSeconds / 2.0);
                    var start2 = end1 + options.MinGapSeconds;

                    if (cue.EndSeconds - start2 >= options.MinDurationSeconds * 0.8)
                    {
                        expanded.Add((cue.StartSeconds, end1, WrapCinemaLines(part1, options.MaxCharsPerLine, options.MaxLines)));
                        expanded.Add((start2, cue.EndSeconds, WrapCinemaLines(part2, options.MaxCharsPerLine, options.MaxLines)));
                        continue;
                    }
                }
            }

            expanded.Add((cue.StartSeconds, cue.EndSeconds, WrapCinemaLines(clean, options.MaxCharsPerLine, options.MaxLines)));
        }

        // Preserve original translated timings closely while guaranteeing zero overlap and clean indices
        var result = new List<SubtitleCue>(expanded.Count);
        for (var i = 0; i < expanded.Count; i++)
        {
            var (start, end, text) = expanded[i];
            start = Math.Max(0, start);
            if (end <= start + 0.1)
                end = start + options.MinDurationSeconds;

            if (i + 1 < expanded.Count)
            {
                var maxEnd = expanded[i + 1].Start - options.MinGapSeconds;
                if (end > maxEnd && maxEnd > start + 0.1)
                    end = maxEnd;
            }

            result.Add(new SubtitleCue(i + 1, start, end, text));
        }

        return result;
    }

    public static List<SubtitleCue> ParseSrtOrVttCues(string content)
    {
        var cues = new List<SubtitleCue>();
        if (string.IsNullOrWhiteSpace(content))
            return cues;

        var normalized = content.TrimStart('\uFEFF').Replace("\r\n", "\n").Replace("\r", "\n");
        var lines = normalized.Split('\n');

        var i = 0;
        var index = 1;
        while (i < lines.Length)
        {
            var line = lines[i].Trim();
            var match = CueTimestampRegex().Match(line);
            if (!match.Success)
            {
                i++;
                continue;
            }

            var start = ParseTimeToSeconds(
                match.Groups["sh"].Value,
                match.Groups["sm"].Value,
                match.Groups["ss"].Value,
                match.Groups["sms"].Value);
            var end = ParseTimeToSeconds(
                match.Groups["eh"].Value,
                match.Groups["em"].Value,
                match.Groups["es"].Value,
                match.Groups["ems"].Value);

            i++;
            var textLines = new List<string>();
            while (i < lines.Length && !string.IsNullOrWhiteSpace(lines[i]))
            {
                textLines.Add(lines[i].Trim());
                i++;
            }

            var text = string.Join('\n', textLines).Trim();
            if (!string.IsNullOrWhiteSpace(text))
            {
                if (end <= start)
                    end = start + 1.0;

                cues.Add(new SubtitleCue(index++, start, end, text));
            }
        }

        return cues;
    }

    public static string FormatAsSrt(IReadOnlyList<SubtitleCue> cues)
    {
        var sb = new StringBuilder(cues.Count * 64);
        for (var i = 0; i < cues.Count; i++)
        {
            var cue = cues[i];
            sb.Append(i + 1).Append("\r\n");
            sb.Append(FormatSrtTimestamp(cue.StartSeconds))
              .Append(" --> ")
              .Append(FormatSrtTimestamp(cue.EndSeconds))
              .Append("\r\n");
            sb.Append(cue.Text.Replace("\r\n", "\n").Replace("\n", "\r\n"))
              .Append("\r\n\r\n");
        }
        return sb.ToString();
    }

    public static string FormatSrtTimestamp(double seconds)
    {
        if (double.IsNaN(seconds) || double.IsInfinity(seconds) || seconds < 0)
            seconds = 0;

        var totalMs = (long)Math.Round(seconds * 1000.0);
        var ts = TimeSpan.FromMilliseconds(totalMs);
        var hours = (int)ts.TotalHours;
        return $"{hours:00}:{ts.Minutes:00}:{ts.Seconds:00},{ts.Milliseconds:000}";
    }

    private static List<TimedWord> NormalizeWords(IReadOnlyList<TimedWord> rawWords)
    {
        var cleaned = new List<TimedWord>(rawWords.Count);
        foreach (var raw in rawWords)
        {
            if (string.IsNullOrWhiteSpace(raw.Text))
                continue;

            var text = raw.Text.Trim();
            var start = Math.Max(0, double.IsFinite(raw.StartSeconds) ? raw.StartSeconds : 0);
            var end = double.IsFinite(raw.EndSeconds) ? Math.Max(start + 0.04, raw.EndSeconds) : start + 0.15;

            if (cleaned.Count > 0)
            {
                var prev = cleaned[^1];
                if (start < prev.StartSeconds)
                    start = prev.StartSeconds;
                if (end < start + 0.04)
                    end = start + 0.04;

                // Attach bare punctuation tokens onto the preceding word
                if (IsPurePunctuation(text))
                {
                    cleaned[^1] = prev with
                    {
                        Text = prev.Text + text,
                        EndSeconds = Math.Max(prev.EndSeconds, end)
                    };
                    continue;
                }
            }

            cleaned.Add(new TimedWord(text, start, end, raw.Joined));
        }

        return cleaned;
    }

    private static List<List<TimedWord>> SplitAtHardPauses(List<TimedWord> words, double hardPauseSeconds)
    {
        var utterances = new List<List<TimedWord>>();
        var current = new List<TimedWord> { words[0] };

        for (var i = 1; i < words.Count; i++)
        {
            var gap = words[i].StartSeconds - words[i - 1].EndSeconds;
            if (gap >= hardPauseSeconds)
            {
                utterances.Add(current);
                current = new List<TimedWord> { words[i] };
            }
            else
            {
                current.Add(words[i]);
            }
        }

        if (current.Count > 0)
            utterances.Add(current);

        return utterances;
    }

    private static void SegmentUtterance(
        List<TimedWord> utterance,
        SubtitleSegmentOptions options,
        List<(double Start, double End, string Text)> output)
    {
        var idx = 0;
        var count = utterance.Count;

        while (idx < count)
        {
            var cueStart = utterance[idx].StartSeconds;
            var bestEnd = idx;
            var bestScore = double.NegativeInfinity;
            var maxFittingEnd = idx;

            var sb = new StringBuilder(128);
            var reachedEndOfUtterance = false;

            for (var j = idx; j < count; j++)
            {
                var w = utterance[j];
                if (j > idx && !w.Joined)
                    sb.Append(' ');
                sb.Append(w.Text);

                var candidateText = sb.ToString();
                var duration = w.EndSeconds - cueStart;
                var fits = j == idx || (duration <= options.MaxDurationSeconds && CanFitInCinemaLines(candidateText, options.MaxCharsPerLine, options.MaxLines));

                if (!fits)
                    break;

                maxFittingEnd = j;
                var isLastInUtterance = j == count - 1;
                if (isLastInUtterance)
                    reachedEndOfUtterance = true;

                var gapAfter = isLastInUtterance ? 2.0 : Math.Max(0, utterance[j + 1].StartSeconds - w.EndSeconds);
                var nextWord = isLastInUtterance ? null : utterance[j + 1].Text;

                var score = ScoreSplitPoint(
                    candidateText,
                    w.Text,
                    nextWord,
                    duration,
                    gapAfter,
                    isLastInUtterance,
                    utterance,
                    j,
                    options);

                if (score > bestScore)
                {
                    bestScore = score;
                    bestEnd = j;
                }

                // Immediate break on strong sentence end with sufficient duration or pause
                if (!isLastInUtterance &&
                    EndsWithSentencePunctuation(w.Text) &&
                    (duration >= options.MinDurationSeconds || candidateText.Length >= 24 || gapAfter >= 0.25))
                {
                    // Check if the remaining utterance is also short enough to merge cleanly into the same 2-line cue
                    // ONLY when this cue is ultra-short (< 1.1s and < 22 chars) and there's almost no pause (< 0.20s)
                    if (duration < 1.1 && candidateText.Length < 22 && gapAfter < 0.20)
                    {
                        continue;
                    }

                    bestEnd = j;
                    break;
                }

                // Immediate break on natural speech pause once cue has comfortable substance
                if (!isLastInUtterance &&
                    gapAfter >= options.NaturalPauseSeconds &&
                    (duration >= options.MinDurationSeconds || candidateText.Length >= 20))
                {
                    bestEnd = j;
                    break;
                }
            }

            // If the entire remaining utterance fits cleanly inside a single cue without needing an earlier break, take it all
            if (reachedEndOfUtterance && maxFittingEnd == count - 1 && bestEnd < count - 1)
            {
                var fullText = JoinWords(utterance, idx, count - 1);
                var fullDuration = utterance[^1].EndSeconds - cueStart;
                var bestGapAfter = utterance[bestEnd + 1].StartSeconds - utterance[bestEnd].EndSeconds;
                var bestEndsSentence = EndsWithSentencePunctuation(utterance[bestEnd].Text);

                // Keep the split only if it's a true sentence end or natural pause; otherwise keep the whole short utterance together
                if (!bestEndsSentence && bestGapAfter < options.NaturalPauseSeconds &&
                    fullDuration <= options.MaxDurationSeconds &&
                    CanFitInCinemaLines(fullText, options.MaxCharsPerLine, options.MaxLines))
                {
                    bestEnd = count - 1;
                }
            }

            // Avoid leaving a tiny trailing orphan (1-2 very short words) when breaking mid-sentence
            if (bestEnd < count - 1 && maxFittingEnd < count - 1)
            {
                var remainingChars = EstimateJoinedLength(utterance, bestEnd + 1, count - 1);
                var remainingWords = count - 1 - bestEnd;
                if (remainingWords <= 2 && remainingChars <= 14 && !EndsWithSentencePunctuation(utterance[bestEnd].Text))
                {
                    // Rebalance by pulling the split slightly earlier toward midpoint of [idx..count-1]
                    var rebalanced = FindBalancedEarlierSplit(utterance, idx, bestEnd, options);
                    if (rebalanced >= idx && rebalanced < bestEnd)
                    {
                        bestEnd = rebalanced;
                    }
                }
            }

            var text = JoinWords(utterance, idx, bestEnd);
            var wrapped = WrapCinemaLines(text, options.MaxCharsPerLine, options.MaxLines);
            var cueEnd = utterance[bestEnd].EndSeconds;
            output.Add((cueStart, cueEnd, wrapped));

            idx = bestEnd + 1;
        }
    }

    private static double ScoreSplitPoint(
        string candidateText,
        string lastWord,
        string? nextWord,
        double duration,
        double gapAfter,
        bool isLastInUtterance,
        List<TimedWord> utterance,
        int wordIndex,
        SubtitleSegmentOptions options)
    {
        var score = 0.0;
        var len = candidateText.Length;
        var maxChars = options.MaxCharsPerLine * options.MaxLines;

        // 1. Utterance end bonus
        if (isLastInUtterance)
        {
            score += 90.0;
        }

        // 2. Punctuation rewards
        if (EndsWithSentencePunctuation(lastWord))
        {
            score += 110.0;
        }
        else if (EndsWithClausePunctuation(lastWord))
        {
            score += len >= 24 || duration >= 1.5 ? 55.0 : 25.0;
        }

        // 3. Natural pause reward
        if (!isLastInUtterance && gapAfter >= options.NaturalPauseSeconds)
        {
            score += 75.0 + Math.Min(35.0, (gapAfter - options.NaturalPauseSeconds) * 50.0);
        }
        else if (!isLastInUtterance && gapAfter >= 0.25)
        {
            score += 22.0;
        }

        // 4. Conjunction / grammatical boundary reward
        if (!string.IsNullOrEmpty(nextWord) && ConjunctionStartWords.Contains(StripPunctuation(nextWord)))
        {
            score += len >= 24 ? 26.0 : 8.0;
        }

        // 5. Avoid ending on weak articles/prepositions
        var bareLast = StripPunctuation(lastWord);
        if (!isLastInUtterance && WeakLineEndWords.Contains(bareLast) && !EndsWithAnyPunctuation(lastWord))
        {
            score -= 32.0;
        }

        // 6. Duration sweet spot (1.5s - 4.8s)
        if (duration >= 1.5 && duration <= 4.8)
            score += 20.0;
        else if (duration < options.MinDurationSeconds && !isLastInUtterance)
            score -= 28.0;
        else if (duration > 5.4)
            score -= 10.0;

        // 7. Character length sweet spot (30 - 76 chars)
        var fillRatio = len / (double)maxChars;
        if (fillRatio >= 0.35 && fillRatio <= 0.90)
            score += 18.0 * fillRatio;
        else if (len < 16 && !isLastInUtterance && !EndsWithSentencePunctuation(lastWord))
            score -= 20.0;

        // 8. Orphan prevention if remainder is tiny
        if (!isLastInUtterance && !EndsWithSentencePunctuation(lastWord))
        {
            var remWords = utterance.Count - 1 - wordIndex;
            if (remWords == 1 && utterance[^1].Text.Length <= 10)
                score -= 30.0;
        }

        return score;
    }

    private static int FindBalancedEarlierSplit(
        List<TimedWord> utterance,
        int start,
        int currentEnd,
        SubtitleSegmentOptions options)
    {
        var totalChars = EstimateJoinedLength(utterance, start, utterance.Count - 1);
        var target = totalChars / 2.0;
        var best = currentEnd;
        var bestScore = double.NegativeInfinity;

        var runningChars = 0;
        for (var j = start; j < currentEnd; j++)
        {
            if (j > start && !utterance[j].Joined)
                runningChars++;
            runningChars += utterance[j].Text.Length;

            var dur = utterance[j].EndSeconds - utterance[start].StartSeconds;
            if (dur < options.MinDurationSeconds * 0.75)
                continue;

            var distPenalty = Math.Abs(runningChars - target);
            var bonus = 0.0;
            if (EndsWithClausePunctuation(utterance[j].Text)) bonus += 18.0;
            var gap = utterance[j + 1].StartSeconds - utterance[j].EndSeconds;
            if (gap >= 0.20) bonus += 15.0;
            if (ConjunctionStartWords.Contains(StripPunctuation(utterance[j + 1].Text))) bonus += 12.0;
            if (WeakLineEndWords.Contains(StripPunctuation(utterance[j].Text))) bonus -= 18.0;

            var score = bonus - distPenalty;
            if (score > bestScore)
            {
                bestScore = score;
                best = j;
            }
        }

        return best;
    }

    private static List<SubtitleCue> PolishTimings(
        List<(double Start, double End, string Text)> drafts,
        SubtitleSegmentOptions options)
    {
        var starts = new double[drafts.Count];
        var ends = new double[drafts.Count];

        for (var i = 0; i < drafts.Count; i++)
        {
            starts[i] = Math.Max(0, drafts[i].Start);
            ends[i] = Math.Max(starts[i] + 0.1, drafts[i].End);
        }

        for (var i = 0; i < drafts.Count; i++)
        {
            var nextStart = i + 1 < drafts.Count ? starts[i + 1] : double.PositiveInfinity;
            var prevEnd = i > 0 ? ends[i - 1] : 0.0;
            var maxAllowedEnd = double.IsPositiveInfinity(nextStart)
                ? starts[i] + options.MaxDurationSeconds
                : Math.Min(starts[i] + options.MaxDurationSeconds, nextStart - options.MinGapSeconds);

            var duration = ends[i] - starts[i];

            // Enforce minimum duration (1.0s) when space permits
            if (duration < options.MinDurationSeconds)
            {
                var desiredEnd = starts[i] + options.MinDurationSeconds;
                if (desiredEnd <= maxAllowedEnd)
                {
                    ends[i] = desiredEnd;
                }
                else
                {
                    if (maxAllowedEnd > ends[i])
                        ends[i] = maxAllowedEnd;

                    // Borrow up to 80ms before start if still under minimum duration and gap from previous allows
                    var deficit = options.MinDurationSeconds - (ends[i] - starts[i]);
                    if (deficit > 0)
                    {
                        var minAllowedStart = i > 0 ? prevEnd + options.MinGapSeconds : 0.0;
                        var borrow = Math.Min(deficit, Math.Min(0.08, Math.Max(0, starts[i] - minAllowedStart)));
                        starts[i] -= borrow;
                    }
                }
            }
            else
            {
                // Add subtle natural reading tail (120ms) when there is silence after the cue
                var readingTail = Math.Min(0.12, Math.Max(0, maxAllowedEnd - ends[i]));
                if (ends[i] - starts[i] + readingTail <= options.MaxDurationSeconds)
                {
                    ends[i] += readingTail;
                }
            }

            // Strictly clamp maximum duration (6.0s)
            if (ends[i] - starts[i] > options.MaxDurationSeconds)
            {
                ends[i] = starts[i] + options.MaxDurationSeconds;
            }

            // Strictly prevent overlap with next cue
            if (i + 1 < drafts.Count && ends[i] > starts[i + 1] - options.MinGapSeconds)
            {
                var clamped = starts[i + 1] - options.MinGapSeconds;
                ends[i] = clamped > starts[i] + 0.1
                    ? clamped
                    : Math.Max(starts[i] + 0.05, starts[i + 1] - 0.01);
            }
        }

        var result = new List<SubtitleCue>(drafts.Count);
        for (var i = 0; i < drafts.Count; i++)
        {
            result.Add(new SubtitleCue(i + 1, starts[i], ends[i], drafts[i].Text));
        }

        return result;
    }

    private static bool CanFitInCinemaLines(string flatText, int maxCharsPerLine, int maxLines)
    {
        if (flatText.Length <= maxCharsPerLine)
            return true;

        if (maxLines <= 1 || flatText.Length > maxCharsPerLine * maxLines)
            return false;

        if (maxLines == 2)
            return FindBestTwoLineBreak(flatText, maxCharsPerLine) > 0;

        var wrapped = GreedyWrap(flatText, maxCharsPerLine, maxLines + 1);
        var lines = wrapped.Split('\n');
        return lines.Length <= maxLines && lines.All(l => l.Length <= maxCharsPerLine);
    }

    private static int FindBestTwoLineBreak(string text, int maxCharsPerLine)
    {
        var bestPos = -1;
        var bestScore = double.NegativeInfinity;
        var foundSpaceBreak = false;

        for (var i = 1; i < text.Length; i++)
        {
            if (text[i] != ' ')
                continue;

            var len1 = i;
            var len2 = text.Length - i - 1;
            if (len1 == 0 || len2 == 0 || len1 > maxCharsPerLine || len2 > maxCharsPerLine)
                continue;

            foundSpaceBreak = true;

            // Balance score: lower length difference is better, with slight preference for bottom-heavy pyramid (len2 >= len1)
            var diff = Math.Abs(len1 - len2);
            var score = 50.0 - diff * 1.4;
            if (len2 >= len1 && diff <= 12)
                score += 4.5;

            var leftToken = GetLastWordBefore(text, i);
            var rightToken = GetFirstWordAfter(text, i);

            if (EndsWithSentencePunctuation(leftToken))
                score += 28.0;
            else if (EndsWithClausePunctuation(leftToken))
                score += 20.0;

            if (ConjunctionStartWords.Contains(StripPunctuation(rightToken)))
                score += 10.0;

            if (WeakLineEndWords.Contains(StripPunctuation(leftToken)) && !EndsWithAnyPunctuation(leftToken))
                score -= 16.0;

            if (score > bestScore)
            {
                bestScore = score;
                bestPos = i;
            }
        }

        if (foundSpaceBreak)
            return bestPos;

        // CJK / scripts without spaces: split cleanly near midpoint within maxCharsPerLine
        if (!text.Contains(' ') && text.Length <= maxCharsPerLine * 2)
        {
            var mid = text.Length / 2;
            // Prefer splitting right after CJK punctuation near midpoint
            for (var delta = 0; delta <= 6; delta++)
            {
                foreach (var candidate in new[] { mid + delta, mid - delta })
                {
                    if (candidate <= 0 || candidate >= text.Length)
                        continue;
                    if (candidate <= maxCharsPerLine && text.Length - candidate <= maxCharsPerLine &&
                        IsCjkPunctuation(text[candidate - 1]))
                    {
                        return candidate;
                    }
                }
            }
            return Math.Clamp(mid, text.Length - maxCharsPerLine, maxCharsPerLine);
        }

        return -1;
    }

    private static int FindBestBalancedSplitIndex(string text)
    {
        var mid = text.Length / 2;
        var bestPos = -1;
        var bestScore = double.NegativeInfinity;

        for (var i = 1; i < text.Length - 1; i++)
        {
            if (text[i] != ' ')
                continue;

            var dist = Math.Abs(i - mid);
            if (dist > text.Length * 0.35)
                continue;

            var score = 40.0 - dist;
            var leftToken = GetLastWordBefore(text, i);
            if (EndsWithSentencePunctuation(leftToken)) score += 35.0;
            else if (EndsWithClausePunctuation(leftToken)) score += 20.0;
            if (WeakLineEndWords.Contains(StripPunctuation(leftToken))) score -= 12.0;

            if (score > bestScore)
            {
                bestScore = score;
                bestPos = i;
            }
        }

        return bestPos > 0 ? bestPos : mid;
    }

    private static string GreedyWrap(string text, int maxCharsPerLine, int maxLines)
    {
        var words = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.Length == 0) return string.Empty;

        var lines = new List<string>(maxLines);
        var current = new StringBuilder();

        foreach (var word in words)
        {
            if (current.Length == 0)
            {
                current.Append(word);
                continue;
            }

            if (current.Length + 1 + word.Length <= maxCharsPerLine || lines.Count >= maxLines - 1)
            {
                current.Append(' ').Append(word);
            }
            else
            {
                lines.Add(current.ToString());
                current.Clear();
                current.Append(word);
            }
        }

        if (current.Length > 0)
            lines.Add(current.ToString());

        return string.Join('\n', lines);
    }

    private static string JoinWords(List<TimedWord> words, int startIndex, int endIndex)
    {
        var sb = new StringBuilder();
        for (var i = startIndex; i <= endIndex; i++)
        {
            if (i > startIndex && !words[i].Joined)
                sb.Append(' ');
            sb.Append(words[i].Text);
        }
        return sb.ToString();
    }

    private static int EstimateJoinedLength(List<TimedWord> words, int startIndex, int endIndex)
    {
        var total = 0;
        for (var i = startIndex; i <= endIndex; i++)
        {
            if (i > startIndex && !words[i].Joined)
                total++;
            total += words[i].Text.Length;
        }
        return total;
    }

    private static string GetLastWordBefore(string text, int spaceIndex)
    {
        var prevSpace = text.LastIndexOf(' ', spaceIndex - 1);
        return text[(prevSpace + 1)..spaceIndex];
    }

    private static string GetFirstWordAfter(string text, int spaceIndex)
    {
        var start = spaceIndex + 1;
        var nextSpace = text.IndexOf(' ', start);
        return nextSpace < 0 ? text[start..] : text[start..nextSpace];
    }

    private static bool EndsWithSentencePunctuation(string token)
    {
        if (string.IsNullOrEmpty(token)) return false;
        var trimmed = token.TrimEnd('"', '\'', '”', '’', '»', ')', ']');
        if (trimmed.Length == 0) return false;
        var last = trimmed[^1];
        return last is '.' or '!' or '?' or '؟' or '。' or '！' or '？' or '…';
    }

    private static bool EndsWithClausePunctuation(string token)
    {
        if (string.IsNullOrEmpty(token)) return false;
        var trimmed = token.TrimEnd('"', '\'', '”', '’', '»', ')', ']');
        if (trimmed.Length == 0) return false;
        var last = trimmed[^1];
        return last is ',' or ';' or ':' or '،' or '؛' or '、' or '—' or '–';
    }

    private static bool EndsWithAnyPunctuation(string token) =>
        EndsWithSentencePunctuation(token) || EndsWithClausePunctuation(token);

    private static bool IsPurePunctuation(string text)
    {
        foreach (var ch in text)
        {
            if (char.IsLetterOrDigit(ch))
                return false;
        }
        return text.Length > 0;
    }

    private static bool IsCjkPunctuation(char ch) =>
        ch is '。' or '！' or '？' or '，' or '、' or '；' or '：';

    private static string StripPunctuation(string token) =>
        token.Trim('.', ',', '!', '?', ';', ':', '"', '\'', '“', '”', '‘', '’', '«', '»', '(', ')', '[', ']', '،', '؟', '؛', '—', '–', '-');

    private static string TrimExcessSpaces(string s) =>
        MultiSpaceRegex().Replace(s.Trim(), " ");

    private static double ParseTimeToSeconds(string h, string m, string s, string ms)
    {
        var hours = string.IsNullOrEmpty(h) ? 0 : int.Parse(h);
        var mins = int.Parse(m);
        var secs = int.Parse(s);
        var millis = int.Parse(ms.PadRight(3, '0')[..3]);
        return hours * 3600.0 + mins * 60.0 + secs + millis / 1000.0;
    }
}
