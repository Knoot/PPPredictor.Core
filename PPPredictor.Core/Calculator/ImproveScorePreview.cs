using System;
using System.Collections.Generic;
using System.Linq;
using PPPredictor.Core.DataType.Score;

namespace PPPredictor.Core.Calculator
{
    // Owned by one pool and score snapshot. Only the +1/+10 panel reads it.
    internal sealed class ImproveScorePreview
    {
        internal const double MaxTail = 0.01;
        private readonly double[] points, weights;
        private readonly double maxMissingPoints;
        private readonly Dictionary<string, int> positions = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, double> addressedBest = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);

        internal ImproveScorePreview(IEnumerable<ShortScore> scores, Func<int, double> weight, double maxMissingPoints)
        {
            this.maxMissingPoints = maxMissingPoints;
            var ordered = scores.Where(x => x.Pp > 0).OrderByDescending(x => x.Pp).ToArray();
            points = new double[ordered.Length];
            weights = new double[ordered.Length + 1];
            for (int i = 0; i < ordered.Length; i++)
            {
                positions.Add(ordered[i].Searchstring, i);
                points[i] = ordered[i].Pp;
                weights[i] = weight(i);
            }
            weights[ordered.Length] = weight(ordered.Length);
        }

        internal static double GeometricTail(double lastPoints, int count, double decay) =>
            lastPoints * Math.Pow(decay, count) / (1 - decay);

        internal bool HasBest(string key) => positions.ContainsKey(key) || addressedBest.ContainsKey(key);

        internal void SetBest(string key, double best) => addressedBest[key] = best;

        internal Func<double, double> CaptureGain(string key)
        {
            bool inPrefix = positions.TryGetValue(key, out int oldPosition);
            if (!inPrefix && !addressedBest.TryGetValue(key, out _)) return null;
            double best = inPrefix ? points[oldPosition] : addressedBest[key];
            int end = inPrefix ? oldPosition : points.Length;
            // An addressed PB above the prefix boundary contradicts the snapshot.
            if (!inPrefix && best > maxMissingPoints) return null;
            return raw =>
            {
                if (raw <= best) return 0;
                int left = 0, right = end;
                while (left < right)
                {
                    int mid = (left + right) / 2;
                    if (points[mid] > raw) left = mid + 1;
                    else right = mid;
                }
                double gain = raw * weights[left];
                for (int i = left; i < end; i++) gain -= points[i] * (weights[i] - weights[i + 1]);
                if (inPrefix) gain -= best * weights[end];
                return Math.Max(0, gain);
            };
        }
    }
}
