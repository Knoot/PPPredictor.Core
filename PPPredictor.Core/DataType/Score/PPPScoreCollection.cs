using System.Collections.Generic;
using System;
using static PPPredictor.Core.DataType.LeaderBoard.BeatLeaderDataTypes;
using static PPPredictor.Core.DataType.LeaderBoard.HitBloqDataTypes;
using static PPPredictor.Core.DataType.LeaderBoard.ScoreSaberDataTypes;
using static PPPredictor.Core.DataType.LeaderBoard.AccSaberDataTypes;

namespace PPPredictor.Core.DataType.Score
{
    class PPPScoreCollection
    {
        private readonly List<PPPScore> lsPPPScore = new List<PPPScore>();
        private readonly double page;
        private readonly double itemsPerPage;
        private readonly double total;

        public List<PPPScore> LsPPPScore { get => lsPPPScore; }
        public double Page { get => page; }
        public double ItemsPerPage { get => itemsPerPage; }
        public double Total { get => total; }
        public bool HasPageMetadata { get; }
        public bool IsError { get; private set; }

        internal static PPPScoreCollection Failed() => new PPPScoreCollection { IsError = true };

        private void ValidatePage(int count)
        {
            double offset = (page - 1) * itemsPerPage;
            if (!IsInteger(page, 1) || !IsInteger(itemsPerPage, 1) || !IsInteger(total, 0)
                || (page > 1 && offset >= total) || count != Math.Min(itemsPerPage, total - offset))
                throw new InvalidOperationException($"Invalid scores page {page}: returned {count} records, page size {itemsPerPage}, total {total}.");
        }

        private static bool IsInteger(double value, int minimum) =>
            value >= minimum && value <= int.MaxValue && value == Math.Truncate(value);

        public PPPScoreCollection()
        {
            lsPPPScore = new List<PPPScore>();
            page = -1;
            itemsPerPage = -1;
            total = -1;
        }

        public PPPScoreCollection(ScoreSaberPlayerScoreList scoreSaberPlayerScoreList)
        {
            page = scoreSaberPlayerScoreList.metadata.page;
            itemsPerPage = scoreSaberPlayerScoreList.metadata.itemsPerPage;
            total = scoreSaberPlayerScoreList.metadata.total;
            ValidatePage(scoreSaberPlayerScoreList.playerScores.Count);
            foreach (var playerScore in scoreSaberPlayerScoreList.playerScores)
            {
                var leaderboard = playerScore?.leaderboard;
                if (string.IsNullOrWhiteSpace(leaderboard?.songHash) || string.IsNullOrWhiteSpace(leaderboard.difficulty?.gameMode)
                    || !IsInteger(leaderboard.difficulty.difficulty, 1))
                    throw new InvalidOperationException("ScoreSaber returned a score without a valid map key.");
                lsPPPScore.Add(new PPPScore(playerScore));
            }
            HasPageMetadata = true;
        }

        public PPPScoreCollection(BeatLeaderPlayerScoreList beatLeaderPlayerScoreList)
        {
            page = beatLeaderPlayerScoreList.metadata.page;
            itemsPerPage = beatLeaderPlayerScoreList.metadata.itemsPerPage;
            total = beatLeaderPlayerScoreList.metadata.total;
            ValidatePage(beatLeaderPlayerScoreList.data.Count);
            foreach (var playerScore in beatLeaderPlayerScoreList.data)
            {
                var leaderboard = playerScore?.leaderboard;
                if (string.IsNullOrWhiteSpace(leaderboard?.song?.hash) || string.IsNullOrWhiteSpace(leaderboard.difficulty?.modeName)
                    || leaderboard.difficulty.value <= 0 || !leaderboard.difficulty.status.HasValue)
                    throw new InvalidOperationException("BeatLeader returned a score without a valid map key or ranking status.");
                lsPPPScore.Add(new PPPScore(playerScore));
            }
            HasPageMetadata = true;
        }

        public PPPScoreCollection(List<HitBloqScores> lsHitBloqScores, int page)
        {
            this.page = page;
            itemsPerPage = 10;
            total = lsHitBloqScores.Count > 0 ? page * itemsPerPage + 1 : 0;
            foreach (var playerScore in lsHitBloqScores)
            {
                lsPPPScore.Add(new PPPScore(playerScore));
            }
        }

        public PPPScoreCollection(List<AccSaberScores> lsHitBloqScores, int page)
        {
            this.page = page;
            itemsPerPage = 10;
            total = lsHitBloqScores.Count > 0 ? page * itemsPerPage + 1 : 0;
            foreach (var playerScore in lsHitBloqScores)
            {
                lsPPPScore.Add(new PPPScore(playerScore));
            }
        }


    }
}
