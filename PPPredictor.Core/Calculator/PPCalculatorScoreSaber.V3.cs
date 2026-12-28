using PPPredictor.Core.API;
using PPPredictor.Core.DataType;
using PPPredictor.Core.DataType.MapPool;
using PPPredictor.Core.DataType.Score;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using static PPPredictor.Core.API.ScoreSaberV3Api;

namespace PPPredictor.Core.Calculator
{
    partial class PPCalculatorScoreSaber<SSAPI>
    {
        private readonly ScoreSaberV3 v3;
        private V3TopPaging topPaging;

        private sealed class V3TopPaging
        {
            internal readonly ScoreSyncState Owner;
            internal readonly double TotalPP;
            internal readonly Page<Result> RecentHead;
            internal readonly List<Page<Result>> Pages = new List<Page<Result>>();

            internal V3TopPaging(ScoreSyncState owner, double totalPP, Page<Result> recentHead)
            {
                Owner = owner;
                TotalPP = totalPP;
                RecentHead = recentHead;
            }
        }

        private sealed class InconsistentV3SnapshotException : Exception
        {
            internal InconsistentV3SnapshotException(string message) : base(message) { }
        }

        internal override bool HasScoreDataForPPGain(PPPMapPool pool)
            => base.HasScoreDataForPPGain(pool) && (pool.Id != PoolId || pool.HasConsistentV3History);

        internal override PPGainResult GetPlayerScorePPGain(string key, double pp, PPPMapPool pool)
        {
            if (pool.Id != PoolId) return base.GetPlayerScorePPGain(key, pp, pool);
            lock (pool.DataLock)
                return HasScoreDataForPPGain(pool)
                    ? pool.V3History.Gain(key, pp, pool.CurrentPlayer.Pp, _settings.PpGainCalculationType, GetGainStatus(pool))
                    : PPGainResult.Unknown;
        }

        protected override void OnOwnerChanged(PPPMapPool pool)
        {
            pool.V3History = null;
            if (pool.Id == PoolId) topPaging = null;
        }

        internal override async Task<bool> GetPlayerScores(PPPMapPool mapPool, int pageSize, int largePageSize,
            bool fetchOnePage = false, Action<int, int> progressChanged = null, PPPScoreSetData expectedScore = null,
            bool forceFullRefresh = false, bool allowFullRefresh = true, bool requireAllExpected = false,
            Action onCommitted = null, ScoreSyncState requiredOwner = null, PPPPlayer initialProfile = null,
            bool prepareImproveTargets = false)
        {
            if (mapPool.Id != PoolId)
                return await base.GetPlayerScores(mapPool, pageSize, largePageSize, fetchOnePage, progressChanged,
                    expectedScore, forceFullRefresh, allowFullRefresh, requireAllExpected, onCommitted, requiredOwner,
                    initialProfile, prepareImproveTargets);

            ScoreSyncState owner;
            Dictionary<string, ShortScore> previous;
            double previousTotal;
            lock (mapPool.DataLock)
            {
                owner = requiredOwner ?? mapPool.ScoreSync;
                if (!IsCurrentOwner(mapPool, owner) || !long.TryParse(owner.OwnerId, out _)) return false;
                forceFullRefresh |= mapPool.ScoresRequireRefresh || !owner.HasCompleteScores;
                if (forceFullRefresh && !allowFullRefresh) return false;
                previousTotal = mapPool.CurrentPlayer.Pp;
                previous = mapPool.LsScores.ToDictionary(x => x.Searchstring);
            }

            try
            {
                var id = owner.OwnerId;
                var profile = initialProfile ?? await v3.Profile(id);
                bool requestTop;
                V3TopPaging paging;
                lock (mapPool.DataLock)
                {
                    if (!IsCurrentOwner(mapPool, owner)) return false;
                    requestTop = (!forceFullRefresh || prepareImproveTargets) && owner.V3TopDue(v3.UtcNow);
                    paging = forceFullRefresh && prepareImproveTargets && !requestTop && topPaging?.Owner == owner
                        && topPaging.Pages.Count > 0 && topPaging.TotalPP == profile.Pp ? topPaging : null;
                }
                var recentBefore = forceFullRefresh && (requestTop || paging != null) ? await v3.Scores(id, 1) : null;
                if (paging != null && !SameScorePage(paging.RecentHead, recentBefore)) paging = null;
                bool checkTop = requestTop || paging != null;
                bool sortedFull = forceFullRefresh && checkTop;
                Page<Result> first;
                if (paging != null)
                {
                    first = paging.Pages[0];
                    Logging.InfoPrint($"PPv3 continuing sorted score sync with {paging.Pages.Count} downloaded pages.");
                }
                else
                {
                    if (forceFullRefresh && !sortedFull)
                    {
                        lock (mapPool.DataLock)
                            if (IsCurrentOwner(mapPool, owner)) topPaging = null;
                        if (prepareImproveTargets && !owner.V3TopDue(v3.UtcNow))
                            Logging.InfoPrint("PPv3 loading recent history; no reusable top pages within the hourly interval.");
                    }
                    if (requestTop) first = await FetchV3TopHead(id, mapPool, owner);
                    else first = recentBefore ?? await v3.Scores(id, 1);
                    if (sortedFull)
                    {
                        paging = new V3TopPaging(owner, profile.Pp, recentBefore);
                        paging.Pages.Add(first);
                        lock (mapPool.DataLock)
                            if (IsCurrentOwner(mapPool, owner)) topPaging = paging;
                    }
                }
                var candidate = new Dictionary<string, ShortScore>();
                var ids = new HashSet<long>();
                var boards = new HashSet<long>();
                double lastPP = double.MaxValue;
                DateTimeOffset lastTime = DateTimeOffset.MaxValue;
                var weights = new List<(double PP, double Weight)>();
                bool reweighted = false;
                bool previewPublished = false;
                int pages = forceFullRefresh ? Math.Max(1, first.Metadata.TotalPages) : 1;
                if (sortedFull && recentBefore.Metadata.TotalItems != first.Metadata.TotalItems)
                    throw new InconsistentV3SnapshotException("PPv3 recent and top histories disagree on the number of results.");
                for (int page = 1; page <= pages; page++)
                {
                    NetworkUtil.RequestCancellation.ThrowIfCancellationRequested();
                    var batch = page == 1 ? first : paging != null && paging.Pages.Count >= page
                        ? paging.Pages[page - 1] : await v3.Scores(id, page, checkTop ? "top" : "recent");
                    if (batch.Metadata.TotalItems != first.Metadata.TotalItems)
                        throw new InconsistentV3SnapshotException("PPv3 history changed while paging.");
                    foreach (var row in batch.Data)
                    {
                        var score = ParseScore(row, id);
                        if (!ids.Add(row.Score.Id) || !boards.Add(row.Leaderboard.Id)
                            || (checkTop ? row.Score.PP > lastPP : row.Score.CreatedAt > lastTime))
                            throw new InvalidOperationException("Inconsistent PPv3 score order or duplicate result.");
                        lastPP = row.Score.PP;
                        lastTime = row.Score.CreatedAt;
                        if (score == null) continue;
                        if (score.Pp > 0) weights.Add((score.Pp, row.Score.Weight));
                        candidate.Add(score.Searchstring, score);
                        reweighted |= Changed(previous, score);
                    }
                    if (paging != null && paging.Pages.Count < page) paging.Pages.Add(batch);
                    if (sortedFull && page < pages && lastPP > 0 && !previewPublished && !reweighted
                        && ImproveScorePreview.GeometricTail(lastPP, weights.Count, ScoreSaberV3.Decay) <= ScoreSaberV3History.TotalTolerance)
                    {
                        ValidateV3Weights(weights);
                        double prefix = candidate.Values.Select(x => x.Pp).OrderByDescending(x => x)
                            .Select((pp, index) => pp * Math.Pow(ScoreSaberV3.Decay, index)).Sum();
                        var tail = ImproveScorePreview.GeometricTail(lastPP, weights.Count, ScoreSaberV3.Decay);
                        double difference = profile.Pp - prefix;
                        if (difference >= -ScoreSaberV3History.TotalTolerance && difference <= tail + ScoreSaberV3History.TotalTolerance)
                        {
                            previewPublished = PublishImprovePreviews(mapPool, owner, new Dictionary<string, ImproveScorePreview>
                            {
                                [mapPool.Id] = new ImproveScorePreview(candidate.Values, i => Math.Pow(ScoreSaberV3.Decay, i), lastPP)
                            });
                        }
                    }
                    if (forceFullRefresh)
                        progressChanged?.Invoke(Math.Min(page * 100, first.Metadata.TotalItems), first.Metadata.TotalItems);
                    if (sortedFull && lastPP == 0) break;
                }

                if (forceFullRefresh || checkTop)
                    ValidateV3Weights(weights);

                if (!forceFullRefresh)
                {
                    // Top alone cannot reveal a new personal best below position 100.
                    if (checkTop && !reweighted && first.Metadata.TotalPages > 1
                        && (expectedScore != null || !fetchOnePage || profile.Pp != previousTotal))
                    {
                        var recent = await v3.Scores(id, 1);
                        foreach (var row in recent.Data)
                        {
                            var score = ParseScore(row, id);
                            if (score == null) continue;
                            reweighted |= Changed(previous, score);
                            if (candidate.TryGetValue(score.Searchstring, out var top) &&
                                (top.ScoreId != score.ScoreId || top.Pp != score.Pp))
                                throw new InvalidOperationException("Conflicting PPv3 top and recent scores.");
                            candidate[score.Searchstring] = score;
                        }
                    }
                    foreach (var item in previous)
                        if (!candidate.ContainsKey(item.Key)) candidate.Add(item.Key, item.Value);
                }
                else
                {
                    var check = await v3.Profile(id);
                    var head = await v3.Scores(id, 1);
                    if (profile.Pp != check.Pp || !SameScorePage(recentBefore ?? first, head))
                        throw new InconsistentV3SnapshotException("PPv3 profile or latest results changed while paging.");
                }

                var scores = candidate.Values.Where(x => x.Pp > 0).OrderByDescending(x => x.Pp).ToList();
                var history = new ScoreSaberV3History(scores);
                bool mismatch = !history.MatchesTotal(profile.Pp);
                lock (mapPool.DataLock)
                {
                    NetworkUtil.RequestCancellation.ThrowIfCancellationRequested();
                    if (!IsCurrentOwner(mapPool, owner)) return false;
                    if (reweighted && !owner.V3CacheInvalidated)
                    {
                        v3.Invalidate(mapPool);
                        owner.V3CacheInvalidated = true;
                    }
                    if (!forceFullRefresh && (reweighted || mismatch))
                    {
                        mapPool.ScoresRequireRefresh = true;
                        owner.Request(reweighted ? FullScoreSyncReason.RatingChanged : FullScoreSyncReason.TotalMismatch);
                        return false;
                    }
                    if (mismatch)
                        throw new InconsistentV3SnapshotException(FormattableString.Invariant(
                            $"PPv3 weighted total disagrees with profile (history minus profile: {history.Total - profile.Pp:G9} PP; ranked scores: {scores.Count})."));
                    // A complete snapshot already covers every top score.
                    if (forceFullRefresh)
                    {
                        owner.V3LastTopCheckUtc = v3.UtcNow;
                        topPaging = null;
                    }
                    owner.V3CacheInvalidated = false;
                    mapPool.V3History = history;
                    mapPool.ImprovePreviews = null;
                    mapPool.LsScores = scores;
                    RecalculateScoreWeightedSum(mapPool);
                    mapPool.HasScoreDataFetched = owner.HasCompleteScores = true;
                    mapPool.ScoresRequireRefresh = mapPool.ScoreRefreshFailed = false;
                    owner.LastFetchWasComplete = forceFullRefresh;
                    owner.ScoreRevision++;
                    if (onCommitted != null) onCommitted();
                    else
                    {
                        CommitPlayer(mapPool, profile, false);
                        if (forceFullRefresh) owner.Complete(DateTime.UtcNow);
                    }
                    return true;
                }
            }
            catch (OperationCanceledException) when (NetworkUtil.RequestCancellation.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                lock (mapPool.DataLock)
                {
                    if (IsCurrentOwner(mapPool, owner))
                    {
                        owner.LastV3SnapshotMismatch = ex is InconsistentV3SnapshotException;
                        mapPool.ScoreRefreshFailed = true;
                        if (prepareImproveTargets)
                        {
                            mapPool.ImprovePreviews = null;
                            topPaging = null;
                        }
                        if (owner.LastV3SnapshotMismatch)
                        {
                            mapPool.ScoresRequireRefresh = true;
                            owner.Request(FullScoreSyncReason.TotalMismatch);
                        }
                    }
                }
                Logging.ErrorPrint($"PPv3 scores retained: {ex.Message}");
                return false;
            }
        }

        private async Task<Page<Result>> FetchV3TopHead(string id, PPPMapPool pool, ScoreSyncState owner)
        {
            bool sent = false;
            try
            {
                return await v3.Scores(id, 1, "top", () =>
                {
                    lock (pool.DataLock)
                    {
                        if (!IsCurrentOwner(pool, owner)) throw new InvalidOperationException("PPv3 score owner changed.");
                        owner.V3LastTopCheckUtc = v3.UtcNow;
                        sent = true;
                    }
                });
            }
            finally
            {
                // Throttling before HTTP does not spend the hourly check. Once sent,
                // the interval starts after the request even if gameplay cancels it.
                if (sent)
                    lock (pool.DataLock)
                        owner.V3LastTopCheckUtc = v3.UtcNow;
            }
        }

        private static bool SameScorePage(Page<Result> left, Page<Result> right) =>
            left.Metadata.TotalItems == right.Metadata.TotalItems
            && left.Data.Select(x => (x.Score.Id, x.Score.PP, x.Score.Weight, x.Leaderboard.Id))
                .SequenceEqual(right.Data.Select(x => (x.Score.Id, x.Score.PP, x.Score.Weight, x.Leaderboard.Id)));

        private static void ValidateV3Weights(List<(double PP, double Weight)> weights)
        {
            int index = 0;
            foreach (var item in weights.OrderByDescending(x => x.PP).ThenByDescending(x => x.Weight))
                if (Math.Abs(item.Weight - Math.Pow(ScoreSaberV3.Decay, index++)) > 1e-10)
                    throw new InvalidOperationException("Invalid PPv3 weight.");
        }

        private static bool Changed(Dictionary<string, ShortScore> previous, ShortScore current)
        {
            return previous.TryGetValue(current.Searchstring, out var old) && old.ScoreId == current.ScoreId
                && old.LeaderboardId == current.LeaderboardId && old.Pp != current.Pp;
        }

        private static ShortScore ParseScore(Result row, string id)
        {
            var s = row.Score;
            var board = row.Leaderboard;
            if (s == null || s.Player?.Id != id || s.Id <= 0 || !s.PersonalBest || s.PlayOutcome != "CLEAR"
                || s.CreatedAt == default || !(s.PP >= 0) || double.IsInfinity(s.PP) || !(s.Weight >= 0 && s.Weight <= 1))
                throw new InvalidOperationException("Invalid PPv3 personal best.");
            string key = board.Key();
            if (board.Realm.RealmId != 2 || board.Realm.LeaderboardStatus != "RANKED")
            {
                // The API includes Default unranked rows in PPv3 page counts.
                if (s.PP == 0 && (board.Realm.RealmId == 1 || board.Realm.RealmId == 2)
                    && board.Realm.LeaderboardStatus != "RANKED") return null;
                throw new InvalidOperationException("Unexpected PPv3 score realm.");
            }
            return new ShortScore(key, s.PP) { ScoreId = s.Id, LeaderboardId = board.Id };
        }
    }
}
