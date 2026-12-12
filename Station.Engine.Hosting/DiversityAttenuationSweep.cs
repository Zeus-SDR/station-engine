// SPDX-License-Identifier: GPL-2.0-or-later

namespace Zeus.Server;

internal sealed record DiversityRfSweepStep(string Stage, int? Adc, DiversityAttenuationPair Pair)
{
    public bool Written { get; set; }
    public string Outcome { get; set; } = "step-rejected";
    public double? SnrAdvantageDb { get; set; }
    public double? Adc0HeadroomDb { get; set; }
    public double? Adc1HeadroomDb { get; set; }
    public double? Gain { get; set; }
    public double? PhaseDeg { get; set; }
}

internal sealed class DiversityRfSweepReport
{
    public string? TraceFile { get; set; }
    public int WeightScores { get; set; }
    public bool TraceIncomplete { get; set; }
    public DiversityAttenuationPair? Minimum { get; set; }
    public DiversityAttenuationPair? Baseline { get; set; }
    public DiversityAttenuationPair? Anchor { get; set; }
    public int[][] PlannedLevels { get; set; } = [[], []];
    public bool TimeLimitReached { get; set; }
    public string? StoppedReason { get; set; }
    public List<DiversityRfSweepStep> Steps { get; } = [];
    public int[][] WrittenLevels => AxisLevels(null);
    public int[][] RfMeasuredLevels => AxisLevels("rf-measured");
    public int[][] MeasuredLevels => Enumerable.Range(0, 2).Select(adc =>
        Steps.Where(s => s.Stage == "joint" && s.Outcome == "measured")
            .Select(s => adc == 0 ? s.Pair.Adc0 : s.Pair.Adc1).Distinct().ToArray()).ToArray();

    private int[][] AxisLevels(string? outcome)
    {
        int[] Axis(int adc)
        {
            var levels = Steps.Where(s => (s.Adc == adc || s.Stage == "anchor")
                    && s.Written && (outcome is null || s.Outcome == outcome))
                .Select(s => adc == 0 ? s.Pair.Adc0 : s.Pair.Adc1);
            if (outcome == "rf-measured" && Baseline is { } b && b == Anchor)
                levels = levels.Prepend(adc == 0 ? b.Adc0 : b.Adc1);
            return levels.Distinct().ToArray();
        }
        return [Axis(0), Axis(1)];
    }

    private static string FormatLevels(int[] levels)
    {
        if (levels.Length == 0) return "no levels";
        var ordered = levels.Order().ToArray();
        var ranges = new List<string>();
        for (int i = 0; i < ordered.Length; i++)
        {
            int first = ordered[i];
            while (i + 1 < ordered.Length && ordered[i + 1] == ordered[i] + 1) i++;
            ranges.Add(first == ordered[i] ? first.ToString() : $"{first}-{ordered[i]}");
        }
        return string.Join(", ", ranges) + " dB";
    }

    internal DiversitySnrResult Attach(DiversitySnrResult result)
    {
        if (Minimum is null)
            return StoppedReason is null ? result : result with { Sweep = this, Message = $"{result.Message} No ADC sweep started. {StoppedReason}" };
        var measured = RfMeasuredLevels;
        bool complete = measured[0].Length == PlannedLevels[0].Length && measured[1].Length == PlannedLevels[1].Length;
        var finalists = Steps.Where(s => s.Stage == "joint" && s.Written).ToArray();
        var summary = $" {(complete ? "Full" : "Partial")} RF sweep. Measured headroom at {measured[0].Length}/{PlannedLevels[0].Length} ADC0 levels and {measured[1].Length}/{PlannedLevels[1].Length} ADC1 levels.";
        if (finalists.Length > 0)
            summary += $" Verified the received signal on {finalists.Count(s => s.Outcome == "measured")}/{finalists.Length} shortlisted pairs tried.";
        if (!complete && Steps.Any(s => s.Stage == "sweep" && s.Outcome == nameof(DiversityAttenuationTrialReadiness.InsufficientHeadroom)))
            summary += " Some levels lacked enough headroom for a safe measurement.";
        var written = WrittenLevels;
        summary += $" ADC0 swept {FormatLevels(written[0])}. ADC1 swept {FormatLevels(written[1])}.";
        if (Minimum is { } floor && (floor.Adc0 > 0 || floor.Adc1 > 0))
            summary += $" Starting headroom set lower limits of {floor.Adc0} dB on ADC0 and {floor.Adc1} dB on ADC1.";
        if (TimeLimitReached) summary += " The search time expired.";
        if (StoppedReason is not null) summary += $" {StoppedReason}";
        return result with { Sweep = this, Message = result.Message + summary };
    }
}

// Hold the companion at its anchor throughout an axis scan. The original pair
// is already measured; sweep upward first, then cover lower eligible pads.
internal sealed class DiversityAttenuationSweep
{
    internal const int Maximum = 31;
    private readonly Dictionary<int, (double Headroom, double Companion)>[] _axes = [[], []];
    private readonly DiversityAttenuationPair _original;
    private readonly double? _voiceRatioDb;
    private readonly HashSet<DiversityAttenuationPair> _visited;

    internal DiversityAttenuationPair Minimum { get; }
    internal DiversityAttenuationPair Anchor { get; }
    internal int[][] PlannedLevels { get; }
    internal string Stage { get; private set; } = "sweep";
    internal int? Adc { get; private set; }

    internal DiversityAttenuationSweep(DiversityAttenuationPair original, double headroom0, double headroom1,
        double? voiceRatioDb)
    {
        Minimum = new(LowerBound(original.Adc0, headroom0), LowerBound(original.Adc1, headroom1));
        Anchor = new(Math.Max(original.Adc0, Minimum.Adc0), Math.Max(original.Adc1, Minimum.Adc1));
        PlannedLevels = [AxisLevels(Anchor.Adc0, Minimum.Adc0), AxisLevels(Anchor.Adc1, Minimum.Adc1)];
        _visited = [original];
        _original = original;
        _voiceRatioDb = voiceRatioDb is { } ratio && double.IsFinite(ratio) ? ratio : null;
        RecordHardware(original, headroom0, headroom1);
    }

    private static int[] AxisLevels(int anchor, int lower) => [
        .. Enumerable.Range(anchor, Maximum - anchor + 1),
        .. Enumerable.Range(lower, anchor - lower)
    ];

    private static int LowerBound(int baseline, double measuredHeadroom)
    {
        int eligibleReduction = Math.Max(0, (int)Math.Floor(measuredHeadroom - RadioService.DiversityTrialHeadroomDb));
        int requiredPadding = Math.Max(0, (int)Math.Ceiling(RadioService.DiversityTrialUnreducedHeadroomDb - measuredHeadroom));
        return Math.Clamp(baseline - eligibleReduction + requiredPadding, 0, Maximum);
    }

    internal void RecordHardware(DiversityAttenuationPair pair, double headroom0, double headroom1)
    {
        if (!double.IsFinite(headroom0) || !double.IsFinite(headroom1)) return;
        if (pair.Adc1 == Anchor.Adc1 && pair.Adc0 >= Minimum.Adc0) _axes[0][pair.Adc0] = (headroom0, headroom1);
        if (pair.Adc0 == Anchor.Adc0 && pair.Adc1 >= Minimum.Adc1) _axes[1][pair.Adc1] = (headroom1, headroom0);
    }

    internal IEnumerable<DiversityAttenuationPair> Candidates()
    {
        var anchor = Anchor;
        if (_visited.Add(anchor))
        {
            Stage = "anchor";
            yield return anchor;
        }
        Stage = "sweep";
        foreach (bool belowAnchor in new[] { false, true })
        {
            for (int adc = 0; adc < 2; adc++)
            {
                Adc = adc;
                int start = adc == 0 ? anchor.Adc0 : anchor.Adc1;
                foreach (int level in PlannedLevels[adc])
                {
                    if ((level < start) != belowAnchor) continue;
                    var pair = adc == 0 ? anchor with { Adc0 = level } : anchor with { Adc1 = level };
                    if (_visited.Add(pair)) yield return pair;
                }
            }
        }

        Stage = "joint";
        Adc = null;
        foreach (var pair in Shortlist()) yield return pair;
    }

    private readonly record struct Candidate(DiversityAttenuationPair Pair, double Headroom0, double Headroom1, double Imbalance);

    private IEnumerable<DiversityAttenuationPair> Shortlist()
    {
        double slope0 = PadSlope(_axes[0]), slope1 = PadSlope(_axes[1]);
        var margin0 = AvailableHeadroom(_axes[0], slope0);
        var margin1 = AvailableHeadroom(_axes[1], slope1);
        List<Candidate> candidates = [];
        foreach (var (adc0, h0) in margin0)
        foreach (var (adc1, h1) in margin1)
        {
            var pair = new DiversityAttenuationPair(adc0, adc1);
            if (pair == _original) continue;
            // The baseline ratio is noise-subtracted wanted speech. Converter
            // peaks measure available headroom, not the level of the wanted voice.
            double difference = _voiceRatioDb is { } ratio
                ? Math.Abs(ratio - slope0 * (adc0 - _original.Adc0) + slope1 * (adc1 - _original.Adc1)) : 0;
            candidates.Add(new(pair, h0, h1, difference));
        }
        // Compare physically different hypotheses on the air: balanced speech,
        // maximum ADC utilization, and joint settings with a little more peak reserve.
        List<DiversityAttenuationPair> selected = [];
        Pick(12, 1, joint: false);
        Pick(12, 0, joint: false);
        Pick(15, 1, joint: true);
        Pick(15, 0.5, joint: false);
        return selected;

        void Pick(double margin, double balanceWeight, bool joint)
        {
            var eligible = candidates.Where(c => !joint || (c.Pair.Adc0 != _original.Adc0 && c.Pair.Adc1 != _original.Adc1));
            foreach (var c in eligible.OrderBy(c =>
                4 * (Math.Max(0, margin - c.Headroom0) + Math.Max(0, margin - c.Headroom1))
                + balanceWeight * c.Imbalance + 0.35 * (c.Pair.Adc0 + c.Pair.Adc1))
                .ThenBy(c => c.Pair.Adc0 + c.Pair.Adc1).ThenBy(c => c.Pair.Adc0))
            {
                int difference = c.Pair.Adc0 - c.Pair.Adc1;
                if (selected.Any(p => Math.Abs(p.Adc0 - c.Pair.Adc0) + Math.Abs(p.Adc1 - c.Pair.Adc1) < 2
                    || p.Adc0 - p.Adc1 == difference)) continue;
                selected.Add(c.Pair);
                return;
            }
        }
    }

    private static Dictionary<int, double> AvailableHeadroom(Dictionary<int, (double Headroom, double Companion)> axis,
        double slope)
    {
        // A single quiet instant can overstate headroom. Check neighbouring
        // measured levels, referred to the same pad, before prioritising it.
        return axis.ToDictionary(x => x.Key, x =>
        {
            var local = axis.Where(y => Math.Abs(x.Key - y.Key) <= 2)
                .Select(y => y.Value.Headroom + (x.Key - y.Key) * slope).Order().ToArray();
            return Math.Min(x.Value.Headroom, local[(local.Length - 1) / 2]);
        });
    }

    private static double PadSlope(Dictionary<int, (double Headroom, double Companion)> axis)
    {
        // The simultaneous fixed ADC discounts common RF-level changes. Widely
        // spaced steps limit the effect of individual transient peaks on the fit.
        var slopes = new List<double>();
        foreach (var (low, a) in axis)
        foreach (var (high, b) in axis)
            if (high - low >= 6)
                slopes.Add(((b.Headroom - b.Companion) - (a.Headroom - a.Companion)) / (high - low));
        if (slopes.Count < 3) return 1;
        slopes.Sort();
        double median = slopes[slopes.Count / 2];
        double spread = slopes[3 * slopes.Count / 4] - slopes[slopes.Count / 4];
        return median is >= 0.75 and <= 1.25 && spread <= 0.4 ? median : 1;
    }
}
