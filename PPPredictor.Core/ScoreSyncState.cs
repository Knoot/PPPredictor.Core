using System;
using System.Collections.Generic;
using Newtonsoft.Json;
using PPPredictor.Core.Calculator;
using PPPredictor.Core.DataType;
using PPPredictor.Core.DataType.Score;
using static PPPredictor.Core.DataType.LeaderBoard.AccSaberDataTypes;

namespace PPPredictor.Core
{
    public enum FullScoreSyncReason { None, ScoreSubmitted, Overdue, TotalMismatch, MissingCache, RatingChanged, Manual }

    public sealed class ScoreSyncState
    {
        private static readonly TimeSpan ScoreConfirmationWindow = TimeSpan.FromMinutes(15);

        public DateTime LastFullSyncUtc { get; set; }
        public DateTime RetryAfterUtc { get; set; }
        public bool HasCompleteScores { get; set; }
        public string OwnerId { get; set; }
        public string PlatformOwnerId { get; set; }
        public FullScoreSyncReason PendingReason { get; set; }

        internal long ScoreRevision, ProfileRevision, ObservedScoreRevision, ObservedProfileRevision;
        internal long RatingRevision;
        internal ScorePageCheckpoint<PPPScoreCollection> BeatLeaderTopPages;
        internal ScorePageCheckpoint<AccSaberScorePage> AccSaberPages;
        internal bool LastFetchWasComplete;
        internal bool LastFetchUnconfirmed;
        internal bool LastV3SnapshotMismatch;
        [JsonProperty(DefaultValueHandling = DefaultValueHandling.Ignore)]
        internal bool V3CacheInvalidated;
        [JsonProperty(DefaultValueHandling = DefaultValueHandling.Ignore)]
        internal DateTime V3LastTopCheckUtc;
        [JsonProperty(DefaultValueHandling = DefaultValueHandling.Ignore)]
        private int V3SnapshotRetryCount;

        internal bool V3TopDue(DateTime now) => now - V3LastTopCheckUtc >= TimeSpan.FromHours(1);
        internal DateTime? V3SnapshotRetryAtUtc => V3SnapshotRetryCount > 0 ? RetryAfterUtc : (DateTime?)null;
        internal DateTime? FirstMismatchUtc;
        internal int MismatchDirection;
        internal DateTime SuppressMismatchUntilUtc;
        [JsonProperty]
        internal readonly Dictionary<string, PPPScoreSetData> ExpectedScores = new Dictionary<string, PPPScoreSetData>(StringComparer.OrdinalIgnoreCase);

        internal ScoreSyncState ForOwner(string platformId, string ownerId)
        {
            if (PlatformOwnerId == platformId && OwnerId == ownerId) return this;
            bool resolvedForSameAccount = PlatformOwnerId == platformId && OwnerId == null;
            return new ScoreSyncState
            {
                PlatformOwnerId = platformId,
                OwnerId = ownerId,
                PendingReason = resolvedForSameAccount ? PendingReason : FullScoreSyncReason.None,
                RetryAfterUtc = resolvedForSameAccount ? RetryAfterUtc : DateTime.MinValue
            };
        }

        internal void Request(FullScoreSyncReason reason)
        {
            if (reason > PendingReason) PendingReason = reason;
        }

        internal void CheckStartup(DateTime now, bool loaded)
        {
            if (loaded && (LastFullSyncUtc == DateTime.MinValue || now - LastFullSyncUtc >= TimeSpan.FromDays(7)))
                Request(FullScoreSyncReason.Overdue);
        }

        internal bool CanRun(DateTime now) => PendingReason != FullScoreSyncReason.None && now >= RetryAfterUtc;
        internal static bool IsExpectationExpired(PPPScoreSetData expected, DateTime now) =>
            expected.RegisteredAtUtc != DateTime.MinValue && now - expected.RegisteredAtUtc >= ScoreConfirmationWindow;

        internal bool NeedsConfirmation(DateTime now) => FirstMismatchUtc.HasValue
            && now - FirstMismatchUtc.Value >= TimeSpan.FromSeconds(60) && ExpectedScores.Count == 0
            && now >= SuppressMismatchUntilUtc;

        internal void ResetMismatch(bool cancelRequest = false)
        {
            FirstMismatchUtc = null;
            MismatchDirection = 0;
            if (cancelRequest && PendingReason == FullScoreSyncReason.TotalMismatch && RetryAfterUtc == DateTime.MinValue)
                PendingReason = FullScoreSyncReason.None;
        }

        internal void Observe(DateTime now, bool successful, double? localTotal, double serverTotal)
        {
            if (!successful || ExpectedScores.Count != 0 || now < SuppressMismatchUntilUtc)
            {
                ResetMismatch(true);
                return;
            }
            if (ScoreRevision <= ObservedScoreRevision || ProfileRevision <= ObservedProfileRevision) return;
            ObservedScoreRevision = ScoreRevision;
            ObservedProfileRevision = ProfileRevision;
            if (LastFetchWasComplete)
            {
                Complete(now);
                return;
            }
            if (!localTotal.HasValue || !Finite(localTotal.Value) || !Finite(serverTotal)
                || Math.Abs(serverTotal - localTotal.Value) <= 1 || (LastFullSyncUtc != DateTime.MinValue && now - LastFullSyncUtc < TimeSpan.FromDays(1)))
            {
                ResetMismatch(true);
                return;
            }
            int direction = Math.Sign(serverTotal - localTotal.Value);
            if (!FirstMismatchUtc.HasValue || direction != MismatchDirection)
            {
                FirstMismatchUtc = now;
                MismatchDirection = direction;
            }
            else if (now - FirstMismatchUtc.Value >= TimeSpan.FromSeconds(60)) Request(FullScoreSyncReason.TotalMismatch);
        }

        internal void Complete(DateTime now)
        {
            LastFullSyncUtc = now;
            RetryAfterUtc = DateTime.MinValue;
            PendingReason = FullScoreSyncReason.None;
            V3SnapshotRetryCount = 0;
            ResetMismatch();
        }

        internal void DiscardInterruptedPages()
        {
            BeatLeaderTopPages = null;
            AccSaberPages = null;
        }

        internal void Fail(DateTime now, bool v3SnapshotMismatch = false)
        {
            if (v3SnapshotMismatch && V3SnapshotRetryCount < 2)
            {
                V3SnapshotRetryCount++;
                RetryAfterUtc = now.AddSeconds(V3SnapshotRetryCount == 1 ? 10 : 30);
            }
            else
            {
                V3SnapshotRetryCount = 0;
                RetryAfterUtc = now.AddMinutes(15);
            }
            ResetMismatch();
        }
        private static bool Finite(double value) => !double.IsNaN(value) && !double.IsInfinity(value);
    }
}
