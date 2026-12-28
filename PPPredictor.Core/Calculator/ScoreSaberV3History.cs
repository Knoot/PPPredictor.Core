using PPPredictor.Core.DataType;
using PPPredictor.Core.DataType.Score;
using System;
using System.Collections.Generic;
using static PPPredictor.Core.DataType.Enums;

namespace PPPredictor.Core.Calculator
{
    // The same immutable prefix sums serve target searches and the entire song.
    internal sealed class ScoreSaberV3History
    {
        private readonly Dictionary<string, int> positions = new Dictionary<string, int>();
        private readonly double[] scores, prefix;
        internal const double TotalTolerance = 0.001;
        internal double Total => prefix[scores.Length];
        internal bool MatchesTotal(double total) => Math.Abs(Total - total) <= TotalTolerance;

        internal ScoreSaberV3History(List<ShortScore> sorted)
        {
            scores = new double[sorted.Count];
            prefix = new double[sorted.Count + 1];
            for (int i = 0; i < scores.Length; i++)
            {
                positions.Add(sorted[i].Searchstring, i);
                scores[i] = sorted[i].Pp;
                prefix[i + 1] = prefix[i] + scores[i] * Math.Pow(ScoreSaberV3.Decay, i);
            }
        }

        internal double? Best(string key) => positions.TryGetValue(key, out int i) ? scores[i] : (double?)null;

        internal PPGainResult Gain(string key, double raw, double total, PPGainCalculationType type, PPGainStatus status)
        {
            if (string.IsNullOrEmpty(key) || !(raw >= 0) || double.IsInfinity(raw)) return PPGainResult.Unknown;
            if (!positions.TryGetValue(key, out int old)) old = scores.Length;
            double best = old < scores.Length ? scores[old] : 0;
            if (raw <= best) return new PPGainResult(total, 0, raw - best, type, status);
            int left = 0, right = old;
            while (left < right)
            {
                int mid = (left + right) / 2;
                if (scores[mid] > raw) left = mid + 1;
                else right = mid;
            }
            const double decay = ScoreSaberV3.Decay;
            double gain = Math.Max(0, raw * Math.Pow(decay, left) - (1 - decay) * (prefix[old] - prefix[left])
                - best * Math.Pow(decay, old));
            return new PPGainResult(total + gain, gain, raw - best, type, status);
        }
    }
}
