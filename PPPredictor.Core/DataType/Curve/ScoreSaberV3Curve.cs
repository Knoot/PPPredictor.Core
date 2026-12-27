using System;
using static PPPredictor.Core.DataType.Enums;
using static PPPredictor.Core.API.ScoreSaberV3Api;

namespace PPPredictor.Core.DataType.Curve
{
    // Immutable after validation. Copies of the selected map share the same points.
    internal sealed class ScoreSaberV3Map
    {
        private readonly double[][] points;
        private readonly double scale;
        internal int MaxScore { get; }
        internal double Stars { get; }
        internal Guid Generation { get; }
        internal DateTime FetchedUtc { get; }

        internal ScoreSaberV3Map(Board board, CurveData data, Guid generation, DateTime fetchedUtc)
        {
            if (board.Realm.RealmId != 2 || board.Realm.LeaderboardStatus != "RANKED"
                || board.Realm.PositiveModifiers != false || !(board.Realm.Stars > 0) || double.IsInfinity(board.Realm.Stars)
                || board.MaxScore <= 0 || data?.MaxScore != board.MaxScore || !(data.MaxPP > 0)
                || data.Curve == null || data.Curve.Length < 2 || data.Curve.Length > 16384)
                throw new InvalidOperationException("Unsupported PPv3 map or curve.");
            points = data.Curve;
            for (int i = 0; i < points.Length; i++)
            {
                var p = points[i];
                if (p?.Length != 2 || !(p[0] >= 0 && p[0] <= 1 && p[1] >= 0)
                    || double.IsInfinity(p[1] * data.MaxPP)
                    || (i > 0 && (points[i - 1][0] <= p[0] || points[i - 1][1] < p[1])))
                    throw new InvalidOperationException("Invalid PPv3 point.");
            }
            if (points[0][0] != 1 || points[points.Length - 1][0] != 0 || points[0][1] <= 0)
                throw new InvalidOperationException("Incomplete PPv3 curve.");
            scale = data.MaxPP;
            MaxScore = board.MaxScore;
            Stars = board.Realm.Stars;
            Generation = generation;
            FetchedUtc = fetchedUtc;
        }

        internal double Evaluate(double accuracy)
        {
            if (!(accuracy >= 0 && accuracy <= 1)) return double.NaN;
            int high = 0, low = points.Length - 1;
            while (low - high > 1)
            {
                int mid = (high + low) / 2;
                if (points[mid][0] > accuracy) high = mid;
                else low = mid;
            }
            var a = points[low];
            var b = points[high];
            if (accuracy == b[0]) return scale * b[1];
            double t = (accuracy - a[0]) / (b[0] - a[0]);
            return scale * (a[1] + t * (b[1] - a[1]));
        }
    }

    internal sealed class ScoreSaberV3Curve : IPPPCurve
    {
        public bool IsDummy => false;
        public CurveInfo ToCurveInfo() => new CurveInfo(CurveType.ScoreSaberPPv3);

        public double CalculatePPatPercentage(PPPBeatMapInfo map, double percentage, bool failed, bool paused,
            LeaderboardContext leaderboardContext = LeaderboardContext.None)
        {
            return Calculate(map, percentage, failed);
        }

        internal static double Calculate(PPPBeatMapInfo map, double percentage, bool failed)
        {
            if (map?.V3Map == null || map.OldDotsEnabled) return double.NaN;
            return failed || map.V3NoPP ? 0 : map.V3Map.Evaluate(percentage / 100);
        }

        public double CalculateMaxPP(PPPBeatMapInfo map, LeaderboardContext leaderboardContext = LeaderboardContext.None)
            => CalculatePPatPercentage(map, 100, false, false);
    }
}
