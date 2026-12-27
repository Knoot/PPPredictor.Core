using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using PPPredictor.Core.DataType;

namespace PPPredictor.Core.API
{
    internal interface IScoreSaberV3Api
    {
        Task<T> GetV3<T>(string path, bool allowNotFound = false) where T : new();
    }

    internal static class ScoreSaberV3Api
    {
        internal const string PoolId = "ss:realm:2";

        internal sealed class Realm
        {
            public int Id { get; set; }
            public string Name { get; set; }
            public bool HasPP { get; set; }
            public bool IsAcceptingScores { get; set; }
            public DateTimeOffset? StartDate { get; set; }
            public DateTimeOffset? EndDate { get; set; }
            public double DecayFactor { get; set; }
        }

        internal sealed class Page<T>
        {
            public List<T> Data { get; set; }
            public Metadata Metadata { get; set; }

            internal void Validate(int page, int limit)
            {
                var m = Metadata;
                if (m == null || m.Page != page || m.ItemsPerPage != limit || m.TotalItems < 0
                    || m.TotalPages != Math.Ceiling((double)m.TotalItems / limit)
                    || page > Math.Max(1, m.TotalPages)
                    || Data?.Count != Math.Min(limit, m.TotalItems - (page - 1) * limit))
                    throw new InvalidOperationException("Incomplete PPv3 page.");
            }
        }

        internal sealed class Metadata
        {
            public int Page { get; set; }
            public int ItemsPerPage { get; set; }
            public int TotalItems { get; set; } = -1;
            public int TotalPages { get; set; } = -1;
        }

        internal sealed class Player
        {
            public string Id { get; set; }
            public string Country { get; set; }
            public Stats Stats { get; set; }

            internal PPPPlayer ToPlayer(string expectedId = null)
            {
                if (string.IsNullOrEmpty(Id) || (expectedId != null && Id != expectedId)
                    || Stats?.RealmId != 2 || !(Stats.TotalPP >= 0) || double.IsInfinity(Stats.TotalPP)
                    || Stats.Rank < 0 || Stats.CountryRank < 0)
                    throw new InvalidOperationException("Invalid PPv3 profile.");
                return new PPPPlayer { Pp = Stats.TotalPP, Rank = Stats.Rank, CountryRank = Stats.CountryRank, Country = Country };
            }
        }

        internal sealed class Stats
        {
            public int RealmId { get; set; }
            public double TotalPP { get; set; } = -1;
            public int Rank { get; set; } = -1;
            public int CountryRank { get; set; } = -1;
        }

        internal sealed class Board
        {
            public long Id { get; set; }
            public Map Map { get; set; }
            public DifficultyInfo Difficulty { get; set; }
            public Rating Realm { get; set; }
            public int MaxScore { get; set; }

            internal string Key()
            {
                if (Id <= 0 || string.IsNullOrWhiteSpace(Map?.Hash) || string.IsNullOrWhiteSpace(Difficulty?.GameMode)
                    || !Enum.IsDefined(typeof(Enums.BeatMapDifficulty), Difficulty.Difficulty)
                    || string.IsNullOrEmpty(Realm?.LeaderboardStatus))
                    throw new InvalidOperationException("Invalid PPv3 leaderboard.");
                return Calculator.PPCalculator.CreateSeachString(Map.Hash, Difficulty.GameMode, Difficulty.Difficulty);
            }
        }

        internal sealed class Map { public string Hash { get; set; } }
        internal sealed class DifficultyInfo
        {
            public string GameMode { get; set; }
            public int Difficulty { get; set; }
        }

        internal sealed class Rating
        {
            public int RealmId { get; set; }
            public string LeaderboardStatus { get; set; }
            public bool? PositiveModifiers { get; set; }
            public double Stars { get; set; }
        }

        internal sealed class Result
        {
            public Score Score { get; set; }
            public Board Leaderboard { get; set; }
        }

        internal sealed class Score
        {
            public long Id { get; set; }
            public Player Player { get; set; }
            public double PP { get; set; } = -1;
            public double Weight { get; set; } = -1;
            public bool PersonalBest { get; set; }
            public string PlayOutcome { get; set; }
            public DateTimeOffset CreatedAt { get; set; }
        }

        internal sealed class CurveData
        {
            public double[][] Curve { get; set; }
            public double MaxPP { get; set; }
            public int MaxScore { get; set; }
        }
    }
}
