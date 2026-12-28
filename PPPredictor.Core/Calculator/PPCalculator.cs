using PPPredictor.Core.DataType;
using PPPredictor.Core.DataType.LeaderBoard;
using PPPredictor.Core.DataType.MapPool;
using PPPredictor.Core.DataType.Score;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using static PPPredictor.Core.DataType.Enums;

namespace PPPredictor.Core.Calculator
{
    internal abstract class PPCalculator
    {
        private const double SCORETHRESHOLD = 0.0000000001;
        private readonly SemaphoreSlim semaphore = new SemaphoreSlim(1, 1);
        internal readonly SemaphoreSlim MapLookupSemaphore = new SemaphoreSlim(1, 1);
        internal PPPLeaderboardInfo _leaderboardInfo;
        protected volatile Settings _settings;
        internal Dictionary<string, PPPMapPool> _dctMapPool = new Dictionary<string, PPPMapPool>();

        public SemaphoreSlim Semaphore => semaphore;
        internal virtual void Dispose()
        {
            semaphore.Dispose();
            MapLookupSemaphore.Dispose();
        }
        internal Func<DateTime> RankCacheUtcNow { get; set; } = () => DateTime.UtcNow;

        internal virtual void AssignSettings(Settings settings) => _settings = settings;
        protected string PlatformAccountId => _settings.PlatformAccountId;

        private sealed class InconsistentTopOrderException : Exception { }

        public event EventHandler OnMapPoolRefreshed;

        public PPCalculator(Dictionary<string, PPPMapPool> dctMapPool, Settings settings, Leaderboard leaderboard)
        {
            if (dctMapPool != null)
            {
                _dctMapPool = dctMapPool;
            }
            foreach (var pool in _dctMapPool.Values)
            {
                pool.ScoreSync = pool.ScoreSync ?? new ScoreSyncState();
                // Legacy saves have no timestamp. Give them one confirmation window after loading.
                var now = DateTime.UtcNow;
                foreach (var expected in pool.ScoreSync.ExpectedScores.Values)
                    if (expected.RegisteredAtUtc == DateTime.MinValue) expected.RegisteredAtUtc = now;
                RecalculateScoreWeightedSum(pool);
                if (pool.ScoreSync.HasCompleteScores || (pool.LsScores != null && pool.LsScores.Count > 0))
                {
                    pool.HasScoreDataFetched = true;
                }
            }
            _leaderboardInfo = new PPPLeaderboardInfo(leaderboard);
            _settings = settings;
        }

        internal void RecalculateScoreWeightedSum(PPPMapPool mapPool)
        {
            lock (mapPool.DataLock)
            {
                mapPool.LsScores = mapPool.LsScores; //Trigger sorting in setter
                mapPool.DctScorePositionLookup.Clear();
                if (mapPool.LsScores != null)
                {
                    double weightedSum = 0;
                    for (int i = 0; i < mapPool.LsScores.Count; i++)
                    {
                        ShortScore score = mapPool.LsScores[i];
                        weightedSum += WeightPP(score.Pp, i + 1, mapPool);
                        score.WeightedSum = weightedSum;
                        mapPool.DctScorePositionLookup[score.Searchstring] = i;
                    }
                }
            }
        }

        internal PPPMapPool GetMapPoolById(string mapPoolId)
        {
            if (_dctMapPool.TryGetValue(mapPoolId, out var mapPool))
            {
                return mapPool;
            }
            else
            {
                throw new Exception($"MapPool {mapPoolId} for leaderboard {_leaderboardInfo.LeaderboardName} not found");
            }
        }

        internal void SynchronizeOwners()
        {
            foreach (var pool in _dctMapPool.Values)
                lock (pool.DataLock) EnsureOwner(pool);
        }

        internal ScoreSyncState EnsureOwner(PPPMapPool pool)
        {
            var previous = pool.ScoreSync;
            if (_leaderboardInfo.Leaderboard == Leaderboard.NoLeaderboard) return previous;
            string platformId = PlatformAccountId;
            string userId = GetUserId();
            if (_leaderboardInfo.Leaderboard == Leaderboard.HitBloq)
                pool.CustomLeaderboardUserId = userId ?? string.Empty;

            // Older saves can contain a session from before the stored provider ID was assigned.
            var owner = previous.ForOwner(platformId, userId);
            if (ReferenceEquals(previous, owner)) return owner;
            pool.ScoreSync = owner;
            pool.ImprovePreviews = null;
            if (pool.LsScores == null || pool.LsScores.Count != 0) pool.LsScores = new List<ShortScore>();
            pool.DctScorePositionLookup.Clear();
            pool.DtLastScoreSet = new DateTimeOffset(2000, 1, 1, 0, 0, 0, TimeSpan.Zero);
            pool.HasScoreDataFetched = false;
            // Missing history is requested on demand. A new owner has no stale scores to refresh.
            pool.ScoresRequireRefresh = pool.BeatLeaderSessionRebasePending;
            pool.ScoreRefreshFailed = false;
            pool.ProfileRefreshFailed = false;
            pool.CurrentPlayer = new PPPPlayer(true);
            pool.SessionPlayer = null;
            pool.LsPlayerRankings.Clear();
            pool.PlayerRankingsFetchedAtUtc = DateTime.MinValue;
            pool.PlayerRankingsRetryAfterUtc = DateTime.MinValue;
            pool.IsPlayerFound = true;
            OnOwnerChanged(pool);
            return owner;
        }

        protected virtual void OnOwnerChanged(PPPMapPool pool) { }
        internal virtual Task ResolveUserIdAsync() => Task.CompletedTask;

        internal bool IsCurrentOwner(PPPMapPool pool, ScoreSyncState expected) =>
            ReferenceEquals(pool.ScoreSync, expected) && (expected.PlatformOwnerId == null
                || (expected.PlatformOwnerId == PlatformAccountId && expected.OwnerId == GetUserId()));

        internal async Task<(PPPPlayer, PPPPlayer)> UpdatePlayer(PPPMapPool mapPool, bool doResetSession, ScoreSyncState requiredOwner = null)
        {
            ScoreSyncState owner;
            string userId;
            lock (mapPool.DataLock)
            {
                owner = mapPool.ScoreSync;
                if ((requiredOwner != null && !ReferenceEquals(owner, requiredOwner)) || !IsCurrentOwner(mapPool, owner))
                    return (null, new PPPPlayer(true));
                userId = owner.PlatformOwnerId == null ? GetUserId() : owner.OwnerId;
            }
            PPPPlayer player;
            try
            {
                player = await GetProfile(mapPool, userId);
                NetworkUtil.RequestCancellation.ThrowIfCancellationRequested();
                if (player == null || player.IsErrorUser || double.IsNaN(player.Pp) || double.IsInfinity(player.Pp) || player.Pp < 0)
                    throw new InvalidOperationException("Profile fetch did not return a valid player.");
            }
            catch (OperationCanceledException) when (NetworkUtil.RequestCancellation.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                lock (mapPool.DataLock)
                {
                    if (!IsCurrentOwner(mapPool, owner)) return (null, new PPPPlayer(true));
                    mapPool.ProfileRefreshFailed = true;
                    owner.ResetMismatch();
                    Logging.ErrorPrint($"{_leaderboardInfo.LeaderboardName} profile refresh failed; keeping cached profile and session: {ex.Message}");
                    return (mapPool.SessionPlayer, mapPool.CurrentPlayer);
                }
            }
            lock (mapPool.DataLock)
            {
                if (!IsCurrentOwner(mapPool, owner)) return (null, new PPPPlayer(true));
                return CommitPlayer(mapPool, player, doResetSession);
            }
        }

        internal (PPPPlayer, PPPPlayer) CommitPlayer(PPPMapPool mapPool, PPPPlayer player, bool doResetSession)
        {
            lock (mapPool.DataLock)
            {
                var settings = _settings;
                if (!IsCurrentOwner(mapPool, mapPool.ScoreSync)) return (null, new PPPPlayer(true));
                mapPool.ProfileRefreshFailed = false;
                mapPool.ScoreSync.ProfileRevision++;
                if (mapPool.CurrentPlayer.Pp != player.Pp || mapPool.CurrentPlayer.Rank != player.Rank
                    || mapPool.CurrentPlayer.CountryRank != player.CountryRank || mapPool.CurrentPlayer.Country != player.Country)
                    mapPool.PlayerRankingsFetchedAtUtc = DateTime.MinValue;
                mapPool.CurrentPlayer = player;
                if (_leaderboardInfo.Leaderboard == Leaderboard.BeatLeader && mapPool.BeatLeaderSessionRebasePending)
                {
                    // A formula migration rebases only BeatLeader after the complete snapshot, not other boards' sessions.
                    if (!mapPool.ScoresRequireRefresh)
                    {
                        mapPool.SessionPlayer = player;
                        mapPool.BeatLeaderSessionRebasePending = false;
                        Logging.InfoPrint("BeatLeader PPv4.2: session baseline rebased to the refreshed profile after full score synchronization.");
                    }
                }
                else if (doResetSession || NeedsResetSession(settings))
                {
                    settings.LastSessionReset = DateTime.Now;
                    mapPool.SessionPlayer = player;
                }
                else if (mapPool.SessionPlayer == null)
                {
                    mapPool.SessionPlayer = player;
                }
                return (mapPool.SessionPlayer, mapPool.CurrentPlayer);
            }
        }

        private static bool NeedsResetSession(Settings settings)
        {
            return
                settings.ResetSessionHours > 0
                && ((DateTime.Now - settings.LastSessionReset).TotalHours > settings.ResetSessionHours
                || (DateTime.Now - settings.LastSessionReset).TotalMinutes < 1); //Parallel reset of multiple scoreboards
        }

        internal async Task<PPPPlayer> GetProfile(PPPMapPool mapPool, string userId)
        {
            if (long.TryParse(userId, out long longUserId))
            {
                var player = await GetPlayerInfo(longUserId, mapPool);
                return player;
            }
            return new PPPPlayer(true);
        }

        internal virtual string GetUserId() => _settings.UserId;

        internal virtual bool CanLoadTopScores(PPPMapPool pool) => false;

        internal virtual Task<PPPScoreCollection> GetTopScores(string userId, int page, PPPMapPool pool) =>
            throw new NotSupportedException();

        internal virtual Task<ScorePageCheckpoint<PPPScoreCollection>> PrepareTopScoreCheckpoint(string userId,
            PPPMapPool pool, ScoreSyncState owner, double profileTotal) =>
            Task.FromResult<ScorePageCheckpoint<PPPScoreCollection>>(null);

        internal virtual Task<PPPScoreCollection> GetAllScoresWithPreview(string userId, PPPMapPool pool,
            ScoreSyncState owner, double? profileTotal, Action<int, int> progress) => GetAllScores(userId, pool);

        internal virtual Task<double?> GetImprovePersonalBest(string userId, PPPBeatMapInfo map, PPPMapPool pool) =>
            Task.FromResult<double?>(null);

        internal virtual string ImprovePreviewKey(PPPBeatMapInfo map, PPPMapPool pool) => pool.Id;

        protected bool PublishImprovePreviews(PPPMapPool pool, ScoreSyncState owner, Dictionary<string, ImproveScorePreview> previews,
            long? ratingRevision = null)
        {
            lock (pool.DataLock)
            {
                NetworkUtil.RequestCancellation.ThrowIfCancellationRequested();
                if (!IsCurrentOwner(pool, owner) || (ratingRevision.HasValue && ratingRevision != owner.RatingRevision))
                    return false;
                pool.ImprovePreviews = previews;
                return true;
            }
        }

        internal virtual async Task<bool> GetPlayerScores(PPPMapPool mapPool, int pageSize, int largePageSize, bool fetchOnePage = false, Action<int, int> progressChanged = null, PPPScoreSetData expectedScore = null, bool forceFullRefresh = false, bool allowFullRefresh = true,
            bool requireAllExpected = false, Action onCommitted = null, ScoreSyncState requiredOwner = null, PPPPlayer initialProfile = null,
            bool prepareImproveTargets = false)
        {
            ScoreSyncState owner = null;
            try
            {
                string userId;
                Dictionary<string, ShortScore> cached;
                Dictionary<string, PPPScoreSetData> expected;
                DateTimeOffset lastScoreSet;
                long ratingRevision;
                bool hadCache;
                lock (mapPool.DataLock)
                {
                    owner = mapPool.ScoreSync;
                    if ((requiredOwner != null && !ReferenceEquals(owner, requiredOwner)) || !IsCurrentOwner(mapPool, owner)) return false;
                    userId = owner.PlatformOwnerId == null ? GetUserId() : owner.OwnerId;
                    if (string.IsNullOrWhiteSpace(userId)) return false;
                    mapPool.ScoreSync.LastFetchUnconfirmed = false;
                    hadCache = mapPool.HasScoreDataFetched;
                    forceFullRefresh |= mapPool.ScoresRequireRefresh || !hadCache;
                    forceFullRefresh |= !string.IsNullOrEmpty(mapPool.ScoreSync.OwnerId) && mapPool.ScoreSync.OwnerId != userId;
                    if (!allowFullRefresh && (forceFullRefresh || !_leaderboardInfo.HasGetRecentScoresFunctionality)) return false;
                    cached = (mapPool.LsScores ?? new List<ShortScore>()).GroupBy(x => x.Searchstring)
                        .ToDictionary(x => x.Key, x => new ShortScore(x.Key, x.Max(score => score.Pp)));
                    expected = new Dictionary<string, PPPScoreSetData>(mapPool.ScoreSync.ExpectedScores, StringComparer.OrdinalIgnoreCase);
                    lastScoreSet = mapPool.DtLastScoreSet;
                    ratingRevision = owner.RatingRevision;
                }
                bool useAll = _leaderboardInfo.HasGetAllScoresFunctionality
                    && (!_leaderboardInfo.HasGetRecentScoresFunctionality || cached.Count == 0 || forceFullRefresh);
                bool sorted = prepareImproveTargets && forceFullRefresh && expected.Count == 0
                    && expectedScore == null && CanLoadTopScores(mapPool);
                var checkpoint = sorted && initialProfile != null
                    ? await PrepareTopScoreCheckpoint(userId, mapPool, owner, initialProfile.Pp) : null;
                bool previewPublished = false;
                if (checkpoint?.Pages.Count > 0)
                    lock (mapPool.DataLock) previewPublished = mapPool.ImprovePreviews != null;
                int positiveCount = 0;
                double lastPoints = double.PositiveInfinity;
                bool confirmed = expectedScore == null;
                bool complete = false, more = true;
                (double Total, double ItemsPerPage)? pageMetadata = null;
                int page = 1;
                var fetched = new Dictionary<string, ShortScore>();
                var confirmedKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                DateTimeOffset newest = new DateTime(2000, 1, 1);
                while (more)
                {
                    NetworkUtil.RequestCancellation.ThrowIfCancellationRequested();
                    bool replayPage = checkpoint?.Pages.Count >= page;
                    var scores = useAll
                        ? await (prepareImproveTargets && expected.Count == 0 && expectedScore == null
                            ? GetAllScoresWithPreview(userId, mapPool, owner, initialProfile?.Pp, progressChanged)
                            : GetAllScores(userId, mapPool))
                        : replayPage ? checkpoint.Pages[page - 1]
                        : sorted ? await GetTopScores(userId, page, mapPool)
                        : await GetRecentScores(userId, forceFullRefresh || cached.Count == 0 ? largePageSize : pageSize, page, mapPool);
                    NetworkUtil.RequestCancellation.ThrowIfCancellationRequested();
                    if (scores == null || scores.IsError) throw new InvalidOperationException("Score fetch failed.");
                    if (!useAll && scores.Page != page) throw new InvalidOperationException("API returned an unexpected scores page.");
                    if (scores.HasPageMetadata)
                    {
                        var metadata = (scores.Total, scores.ItemsPerPage);
                        if (pageMetadata.HasValue && !pageMetadata.Value.Equals(metadata))
                            throw new InvalidOperationException("Scores page size or total changed during the fetch.");
                        pageMetadata = metadata;
                    }
                    bool reachedEnd = scores.Page * scores.ItemsPerPage >= scores.Total;
                    complete = useAll || (scores.HasPageMetadata && reachedEnd);
                    more = !useAll && !reachedEnd;
                    foreach (PPPScore score in scores.LsPPPScore)
                    {
                        if (double.IsNaN(score.Pp) || double.IsInfinity(score.Pp) || score.Pp < 0)
                            throw new InvalidOperationException("API returned invalid score PP.");
                        if (sorted)
                        {
                            if (score.Pp > lastPoints) throw new InconsistentTopOrderException();
                            lastPoints = score.Pp;
                            if (score.Pp > 0) positiveCount++;
                        }
                        string key = CreateSeachString(score.SongHash, score.GameMode, (int)score.Difficulty1);
                        if (fetched.TryGetValue(key, out var duplicate) && !useAll && (scores.HasPageMetadata || duplicate.Pp != score.Pp))
                            throw new InvalidOperationException("API returned duplicate or conflicting scores; refusing an inconsistent snapshot.");
                        fetched[key] = new ShortScore(key, duplicate == null ? score.Pp : Math.Max(duplicate.Pp, score.Pp));
                        if (MatchesExpected(key, score, expectedScore)) confirmed = true;
                        if (expected.TryGetValue(key, out var pending) && MatchesExpected(key, score, pending)) confirmedKeys.Add(key);
                        // The timestamp stops pagination, not application of authoritative values already returned.
                        if (!forceFullRefresh && !useAll && cached.ContainsKey(key) && lastScoreSet >= score.TimeSet
                            && (expectedScore == null || confirmed)) more = false;
                        if (score.TimeSet > newest) newest = score.TimeSet;
                    }
                    if (sorted && more && lastPoints > 0 && !previewPublished
                        && ImproveScorePreview.GeometricTail(lastPoints, positiveCount, mapPool.AccumulationConstant) <= ImproveScorePreview.MaxTail)
                    {
                        previewPublished = PublishImprovePreviews(mapPool, owner, new Dictionary<string, ImproveScorePreview>
                        {
                            [mapPool.Id] = new ImproveScorePreview(fetched.Values, i => CalculateWeightMulitplier(i + 1, mapPool.AccumulationConstant), lastPoints)
                        }, ratingRevision);
                    }
                    if (sorted && lastPoints == 0)
                    {
                        complete = true;
                        more = false;
                    }
                    if (checkpoint != null && !replayPage) checkpoint.Pages.Add(scores);
                    if (!useAll && scores.Total > 0 && scores.ItemsPerPage > 0)
                        progressChanged?.Invoke((int)Math.Min(scores.Page * scores.ItemsPerPage, scores.Total), (int)scores.Total);
                    if (!forceFullRefresh && !useAll && hadCache)
                    {
                        if (fetchOnePage && expectedScore == null) more = false;
                        if (expectedScore != null && (confirmed || page >= 3)) more = false;
                    }
                    page++;
                    if (!replayPage) await Task.Delay(_leaderboardInfo.TaskDelayValue, NetworkUtil.RequestCancellation);
                }
                NetworkUtil.RequestCancellation.ThrowIfCancellationRequested();
                lock (mapPool.DataLock)
                {
                    NetworkUtil.RequestCancellation.ThrowIfCancellationRequested();
                    if (!IsCurrentOwner(mapPool, owner)) return false;
                    if (ratingRevision != owner.RatingRevision)
                        throw new InvalidOperationException("Ratings changed while loading scores.");
                    List<string> expiredKeys = null;
                    if (requireAllExpected)
                    {
                        var now = DateTime.UtcNow;
                        foreach (var pending in mapPool.ScoreSync.ExpectedScores)
                        {
                            bool isConfirmed = confirmedKeys.Contains(pending.Key);
                            if (!expected.TryGetValue(pending.Key, out var captured) || !ReferenceEquals(pending.Value, captured)
                                || (!isConfirmed && (!complete || !ScoreSyncState.IsExpectationExpired(captured, now))))
                            {
                                mapPool.ScoreSync.LastFetchUnconfirmed = true;
                                return false;
                            }
                            if (!isConfirmed)
                            {
                                if (expiredKeys == null) expiredKeys = new List<string>();
                                expiredKeys.Add(pending.Key);
                            }
                        }
                    }
                    if (complete || mapPool.LsScores == null) mapPool.LsScores = new List<ShortScore>();
                    foreach (var score in fetched.Values)
                    {
                        var previous = mapPool.LsScores.Find(x => x.Searchstring == score.Searchstring);
                        if (score.Pp == 0) { if (previous != null) mapPool.LsScores.Remove(previous); }
                        else if (previous == null) mapPool.LsScores.Add(score);
                        else previous.Pp = score.Pp;
                    }
                    RecalculateScoreWeightedSum(mapPool);
                    mapPool.DtLastScoreSet = complete ? newest : (newest > lastScoreSet ? newest : lastScoreSet);
                    mapPool.HasScoreDataFetched = hadCache || complete;
                    mapPool.ScoreRefreshFailed = !confirmed;
                    mapPool.ScoreSync.HasCompleteScores |= complete;
                    mapPool.ScoreSync.OwnerId = userId;
                    mapPool.ScoreSync.LastFetchWasComplete = complete;
                    mapPool.ScoreSync.ScoreRevision++;
                    owner.DiscardInterruptedPages();
                    if (complete)
                    {
                        mapPool.ScoresRequireRefresh = false;
                        mapPool.ImprovePreviews = null;
                    }
                    foreach (var key in confirmedKeys)
                        if (mapPool.ScoreSync.ExpectedScores.TryGetValue(key, out var current) && ReferenceEquals(current, expected[key]))
                        {
                            mapPool.ScoreSync.ExpectedScores.Remove(key);
                            if (fetched[key].Pp == 0)
                                Logging.InfoPrint($"{_leaderboardInfo.LeaderboardName}/{mapPool.Id}: confirmed score for {key} has no ranking PP.");
                        }
                    if (expiredKeys != null)
                    {
                        foreach (var key in expiredKeys)
                        {
                            mapPool.ScoreSync.ExpectedScores.Remove(key);
                            string evidence = fetched.TryGetValue(key, out var current)
                                ? $"API returned {current.Pp} PP for the map without confirming the expected score"
                                : "map score absent from the full response";
                            Logging.InfoPrint($"{_leaderboardInfo.LeaderboardName}/{mapPool.Id}: score confirmation expired for {key}; {evidence}.");
                        }
                    }
                    OnScoresCommitted(mapPool);
                    onCommitted?.Invoke();
                }
                return confirmed;
            }
            catch (OperationCanceledException) when (NetworkUtil.RequestCancellation.IsCancellationRequested) { throw; }
            catch (InconsistentTopOrderException)
            {
                lock (mapPool.DataLock)
                {
                    if (!IsCurrentOwner(mapPool, owner)) return false;
                    mapPool.ImprovePreviews = null;
                    owner.DiscardInterruptedPages();
                }
                Logging.InfoPrint($"{_leaderboardInfo.LeaderboardName}/{mapPool.Id}: top scores are out of order; loading recent history.");
                return await GetPlayerScores(mapPool, pageSize, largePageSize, fetchOnePage, progressChanged, expectedScore,
                    forceFullRefresh, allowFullRefresh, requireAllExpected, onCommitted, owner, initialProfile);
            }
            catch (Exception ex)
            {
                lock (mapPool.DataLock)
                    if (owner != null && IsCurrentOwner(mapPool, owner))
                    {
                        mapPool.ScoreRefreshFailed = true;
                        if (prepareImproveTargets) mapPool.ImprovePreviews = null;
                        owner.DiscardInterruptedPages();
                        owner.ResetMismatch();
                    }
                Logging.ErrorPrint($"PPPredictor getPlayerScores Error; keeping cached scores: {ex.Message}");
                return false;
            }
        }

        private static bool MatchesExpected(string key, PPPScore score, PPPScoreSetData expected)
        {
            if (expected == null || !string.Equals(key, expected.hash, StringComparison.OrdinalIgnoreCase)) return false;
            if (expected.scoreId > 0)
                return expected.scoreId == score.ScoreId && (!expected.score.HasValue || expected.score == score.ScoreValue);
            return (!expected.pp.HasValue || score.Pp >= expected.pp.Value - 0.001)
                && (!expected.score.HasValue || score.ScoreValue >= expected.score.Value);
        }

        internal virtual double? GetComparableTotal(PPPMapPool pool)
        {
            bool comparable = _leaderboardInfo.Leaderboard == Leaderboard.ScoreSaber
                || (_leaderboardInfo.Leaderboard == Leaderboard.BeatLeader && pool.MapPoolType == MapPoolType.Default
                    && pool.LeaderboardContext == LeaderboardContext.BeatLeaderDefault && pool.BeatLeaderPPVersion == 4
                    && pool.BeatLeaderFormulaRevision == DataType.Curve.BeatLeaderV4Curve.FormulaRevision);
            return comparable ? (double?)(pool.LsScores.LastOrDefault()?.WeightedSum ?? 0) : null;
        }

        protected virtual void OnScoresCommitted(PPPMapPool mapPool) { }

        protected void MarkRatingChange(string searchString, PPPStarRating previous, PPPStarRating current, bool categoryChanged = false)
        {
            if (previous == null || (previous.HasSameRatings(current) && !categoryChanged)) return;
            foreach (var pool in _dctMapPool.Values)
            {
                lock (pool.DataLock)
                {
                    if (pool.Curve is DataType.Curve.ScoreSaberV3Curve) continue;
                    pool.ImprovePreviews = null;
                    pool.ScoreSync.DiscardInterruptedPages();
                    pool.ScoreSync.RatingRevision++;
                    if (pool.LsScores?.Any(x => x.Searchstring == searchString) == true) pool.ScoresRequireRefresh = true;
                }
            }
        }

        internal virtual PPGainResult GetPlayerScorePPGain(string mapSearchString, double pp, PPPMapPool mapPool)
        {
            lock (mapPool.DataLock)
            {
                double total = mapPool.CurrentPlayer?.Pp ?? 0;
                return HasScoreDataForPPGain(mapPool)
                    ? GetPlayerScorePPGainInternal(mapPool.LsScores, mapSearchString, pp, total, mapPool)
                    : PPGainResult.Unavailable(total);
            }
        }

        internal virtual bool HasScoreDataForPPGain(PPPMapPool mapPool)
        {
            return mapPool != null && !mapPool.ScoresRequireRefresh && mapPool.ScoreSync.HasCompleteScores && mapPool.LsScores != null;
        }

        protected static PPGainStatus GetGainStatus(PPPMapPool pool) =>
            pool.HasRefreshFailure || pool.ScoreSync.ExpectedScores.Count > 0 ? PPGainStatus.Cached : PPGainStatus.Available;

        internal PPGainResult GetPlayerScorePPGainInternal(List<ShortScore> lsScores, string mapSearchString, double pp, double currentTotalPP, PPPMapPool mapPool)
        {
            if (lsScores == null || string.IsNullOrEmpty(mapSearchString) || double.IsNaN(pp) || double.IsInfinity(pp) || pp < 0)
                return PPGainResult.Unavailable(currentTotalPP);

            var status = GetGainStatus(mapPool);
            try
            {
                if (lsScores.Count > 0)
                {
                    ShortScore oldScore = null;
                    int oldIndex = -1;
                    if (mapPool.DctScorePositionLookup.TryGetValue(mapSearchString, out oldIndex))
                        if (oldIndex >= 0)
                        {
                            oldScore = lsScores[oldIndex];
                        }

                    if (pp > 0)
                    {
                        double ppAfterPlay = 0;
                        double ppBeforePlay = lsScores[lsScores.Count - 1].WeightedSum;
                        double previousPP = oldScore?.Pp ?? 0;

                        if (oldScore != null && pp <= oldScore.Pp)
                        {
                            return new PPGainResult(currentTotalPP, 0, pp - previousPP, _settings.PpGainCalculationType, status);
                        }

                        int insertionIndex = lsScores.BinarySearch(
                            new ShortScore("", pp),
                            Comparer<ShortScore>.Create((a, b) => b.Pp.CompareTo(a.Pp))
                        );
                        if (insertionIndex < 0)
                        {
                            insertionIndex = ~insertionIndex;
                        }

                        if (insertionIndex > 0)
                        {
                            ppAfterPlay = lsScores[insertionIndex - 1].WeightedSum;
                        }
                        ppAfterPlay += WeightPP(pp, insertionIndex + 1, mapPool);

                        int weightIndexAdd = 2;

                        for (int i = insertionIndex; i < lsScores.Count; i++)
                        {
                            ShortScore score = lsScores[i];
                            if (score.Searchstring == mapSearchString)
                            {
                                weightIndexAdd--;
                                continue;
                            }
                            double weightedScore = WeightPP(score.Pp, i + weightIndexAdd, mapPool);
                            if (weightedScore < SCORETHRESHOLD)
                            {
                                break;
                            }
                            ppAfterPlay += weightedScore;
                        }

                        double ppGainWeighted = Math.Max(0, ppAfterPlay - ppBeforePlay);
                        double ppTotal = currentTotalPP + ppGainWeighted;
                        return new PPGainResult(ppTotal, ppGainWeighted, pp - previousPP, _settings.PpGainCalculationType, status);
                    }
                    return new PPGainResult(currentTotalPP, 0, oldScore != null ? -oldScore.Pp : 0, _settings.PpGainCalculationType, status);
                }
                else if (currentTotalPP == 0 && mapPool.HasScoreDataFetched) //If you have not set a score yet, total is = the new pp play
                {
                    return new PPGainResult(pp, pp, pp, _settings.PpGainCalculationType, status);
                }
            }
            catch (Exception ex)
            {
                Logging.ErrorPrint($"PPPredictor {_leaderboardInfo?.LeaderboardName} GetPlayerScorePPGain Error: {ex.Message}");
            }
            return PPGainResult.Unavailable(currentTotalPP);
        }

        internal async Task<RankGainResult> GetPlayerRankGain(double pp, PPPMapPool mapPool, PPGainResult prediction = null, ScoreSyncState requiredOwner = null)
        {
            DateTime now = RankCacheUtcNow();
            ScoreSyncState owner = null;
            try
            {
                PPPPlayer player;
                List<PPPPlayer> rankings;
                DateTime fetchedAt;
                lock (mapPool.DataLock)
                {
                    owner = mapPool.ScoreSync;
                    if ((requiredOwner != null && !ReferenceEquals(owner, requiredOwner)) || !IsCurrentOwner(mapPool, owner))
                        return new RankGainResult();
                    player = mapPool.CurrentPlayer;
                    if (player.IsErrorUser) return new RankGainResult();
                    if (prediction != null)
                    {
                        if (!prediction.HasGain || mapPool.ScoresRequireRefresh)
                            return new RankGainResult();
                        if (prediction.PpGainWeighted <= 0)
                            return new RankGainResult(player.Rank, player.CountryRank, player);
                        // Do not compare a prediction based on an older profile with fresh rankings.
                        if (Math.Abs(prediction.PpTotal - prediction.PpGainWeighted - player.Pp) > 0.0000001)
                            return new RankGainResult();
                    }
                    fetchedAt = mapPool.PlayerRankingsFetchedAtUtc;
                    var age = now - fetchedAt;
                    rankings = age >= TimeSpan.Zero && age < _settings.PlayerRankingCacheDuration
                        ? new List<PPPPlayer>(mapPool.LsPlayerRankings) : new List<PPPPlayer>();
                    if (pp > player.Pp && now < mapPool.PlayerRankingsRetryAfterUtc) return new RankGainResult();
                }
                if (_leaderboardInfo.LeaderboardName == Leaderboard.NoLeaderboard.ToString())
                    return new RankGainResult(0, 0, player);
                if (pp == player.Pp || pp < player.Pp) return new RankGainResult(player.Rank, player.CountryRank, player);
                if (_leaderboardInfo.PlayerPerPages <= 0 || player.Rank <= 0) return new RankGainResult();
                // Refetch when the current profile falls outside the cached range.
                double worstRankFetched = rankings.Select(x => x.Rank).DefaultIfEmpty(Double.MaxValue).Max();
                if (!_leaderboardInfo.HasPPToRankFunctionality && player.Rank > worstRankFetched) rankings = new List<PPPPlayer>();

                double bestRankFetched = rankings.Select(x => x.Rank).DefaultIfEmpty(-1).Min();
                double fetchIndexPage = bestRankFetched > 0 ? Math.Floor((bestRankFetched - 1) / _leaderboardInfo.PlayerPerPages) + _leaderboardInfo.LeaderboardFirstPageIndex : Math.Floor((player.Rank - 1) / _leaderboardInfo.PlayerPerPages) + _leaderboardInfo.LeaderboardFirstPageIndex;
                bool needMoreData = true;
                int pageFetchCount = 0;
                while (needMoreData && pageFetchCount < _leaderboardInfo.PageFetchLimit)
                {
                    NetworkUtil.RequestCancellation.ThrowIfCancellationRequested();
                    int indexOfBetterPlayer = rankings.FindLastIndex(x => x.Pp > pp);
                    //Check if the rank before is actually the rank before, gaps can be created when using PPToRank
                    bool isNextRankActuallyNext = indexOfBetterPlayer > -1 && rankings.Count - 1 > indexOfBetterPlayer &&
                                                        rankings[indexOfBetterPlayer].Rank + 1 == rankings[indexOfBetterPlayer + 1].Rank;
                    if ((_leaderboardInfo.HasPPToRankFunctionality && ((isNextRankActuallyNext && indexOfBetterPlayer != -1) || (bestRankFetched == 1 && indexOfBetterPlayer == -1)))
                        || (!_leaderboardInfo.HasPPToRankFunctionality && (indexOfBetterPlayer != -1 || fetchIndexPage == _leaderboardInfo.LeaderboardFirstPageIndex - 1 || (bestRankFetched == 1 && indexOfBetterPlayer == -1)))) // Includes the first-place case.
                    {
                        //Found a better player or already fetched until rank 1
                        needMoreData = false;
                        continue;
                    }
                    else
                    {
                        bool isLastRankOnPage = false;
                        if (_leaderboardInfo.HasPPToRankFunctionality)
                        {
                            int newRank = await GetPPToRank(mapPool.Id, pp);
                            fetchIndexPage = ((newRank - 1) / _leaderboardInfo.PlayerPerPages);
                            isLastRankOnPage = newRank % _leaderboardInfo.PlayerPerPages == 0;
                        }
                        await FetchPlayerPageAndAddToList(fetchIndexPage, mapPool, rankings);
                        indexOfBetterPlayer = rankings.FindIndex(x => x.Pp > pp);
                        if (_leaderboardInfo.HasPPToRankFunctionality && indexOfBetterPlayer == -1 && fetchIndexPage > _leaderboardInfo.LeaderboardFirstPageIndex)
                        {
                            //Fetch one more page, when it is the first rank on the page, since i check for the index of the better player, otherwise endless loop
                            await FetchPlayerPageAndAddToList(fetchIndexPage - 1, mapPool, rankings);
                        }
                        if (isLastRankOnPage)
                        {
                            await FetchPlayerPageAndAddToList(fetchIndexPage + 1, mapPool, rankings);
                        }
                    }
                    fetchIndexPage--;
                    pageFetchCount++;
                    bestRankFetched = rankings.Select(x => x.Rank).DefaultIfEmpty(-1).Min();
                    await Task.Delay(_leaderboardInfo.TaskDelayValue, NetworkUtil.RequestCancellation);
                }
                NetworkUtil.RequestCancellation.ThrowIfCancellationRequested();
                lock (mapPool.DataLock)
                {
                    if (!ReferenceEquals(player, mapPool.CurrentPlayer) || !IsCurrentOwner(mapPool, owner)
                        || (prediction != null && mapPool.ScoresRequireRefresh)) return new RankGainResult();
                    if (pageFetchCount > 0)
                    {
                        mapPool.LsPlayerRankings = rankings;
                        mapPool.PlayerRankingsFetchedAtUtc = fetchedAt != DateTime.MinValue
                            && now >= fetchedAt && now - fetchedAt < _settings.PlayerRankingCacheDuration ? fetchedAt : now;
                        mapPool.PlayerRankingsRetryAfterUtc = DateTime.MinValue;
                    }
                }
                double rankAfterPlay = Math.Min(player.Rank, rankings.Where(x => x.Pp <= pp)
                    .Select(x => x.Rank).DefaultIfEmpty(player.Rank).Min());
                double rankCountryAfterPlay = rankAfterPlay == player.Rank ? player.CountryRank
                    : rankings.Where(x => x.Pp <= pp && !string.IsNullOrEmpty(player.Country)
                        && x.Country == player.Country && x.CountryRank > 0)
                        .Select(x => Math.Min(player.CountryRank, x.CountryRank)).DefaultIfEmpty(-1).Min();
                return new RankGainResult(rankAfterPlay, rankCountryAfterPlay, player, pageFetchCount >= _leaderboardInfo.PageFetchLimit);
            }
            catch (OperationCanceledException) when (NetworkUtil.RequestCancellation.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                lock (mapPool.DataLock)
                    if (owner != null && IsCurrentOwner(mapPool, owner)) mapPool.PlayerRankingsRetryAfterUtc = now.AddSeconds(15);
                Logging.ErrorPrint($"PPPredictor GetPlayerRankGain Error: {ex.Message}");
                return new RankGainResult();
            }
        }

        private async Task FetchPlayerPageAndAddToList(double fetchIndexPage, PPPMapPool mapPool, List<PPPPlayer> rankings)
        {
            List<PPPPlayer> players = await GetPlayers(fetchIndexPage, mapPool);
            NetworkUtil.RequestCancellation.ThrowIfCancellationRequested();
            if (players == null || players.Count == 0 || players.Any(x => x == null || x.IsErrorUser
                || x.Rank <= 0 || double.IsNaN(x.Rank) || double.IsInfinity(x.Rank)
                || x.Pp < 0 || double.IsNaN(x.Pp) || double.IsInfinity(x.Pp)))
                throw new InvalidOperationException("Player rankings fetch returned no valid range.");
            var ranks = new HashSet<double>(players.Select(x => x.Rank));
            rankings.RemoveAll(x => ranks.Contains(x.Rank));
            rankings.AddRange(players.GroupBy(x => x.Rank).Select(x => x.Last()));
            rankings.Sort((left, right) => left.Rank.CompareTo(right.Rank));
        }

        internal double? GetPersonalBest(string mapSearchString, PPPMapPool mapPool)
        {
            if (_leaderboardInfo.Leaderboard == Leaderboard.HitBloq && mapPool.ScoresRequireRefresh) return null;
            ShortScore score = mapPool.LsScores?.Find(x => x.Searchstring == mapSearchString);
            if (score != null)
            {
                return score.Pp;
            }
            return null;
        }

        internal virtual Task<int> GetPPToRank(string mappoolid, double pp)
        {
            return Task.FromResult(0);
        }

        internal double CalculatePPatPercentage(PPPBeatMapInfo _currentBeatMapInfo, PPPMapPool mapPool, double percentage, bool failed, bool paused)
        {
            return mapPool.Curve.CalculatePPatPercentage(_currentBeatMapInfo, percentage, failed, paused, mapPool.LeaderboardContext);
        }

        internal double? CalculateRawPPForPrediction(PPPBeatMapInfo map, PPPMapPool pool, double percentage, bool failed, bool paused)
        {
            var curve = pool.Curve;
            if (curve.IsDummy || map?.BaseStarRating?.IsRanked() != true || (map.OldDotsEnabled && !_leaderboardInfo.HasOldDotRanking)
                || map.CalculationBlockReason != PPCalculationBlockReason.None)
                return null;

            double pp = curve.CalculatePPatPercentage(map, percentage, failed, paused, pool.LeaderboardContext);
            return pp >= 0 && !double.IsInfinity(pp) ? pp : (double?)null;
        }

        internal double CalculateMaxPP(PPPBeatMapInfo _currentBeatMapInfo, PPPMapPool mapPool)
        {
            return mapPool.Curve.CalculateMaxPP(_currentBeatMapInfo, mapPool.LeaderboardContext);
        }

        internal double WeightPP(double rawPP, int index, PPPMapPool mapPool)
        {
            return rawPP * GetWeightMulitplier(index, mapPool);
        }

        private double GetWeightMulitplier(int index, PPPMapPool mapPool)
        {
            if (mapPool.DctWeightLookup.TryGetValue(index, out double value))
            {
                return value;
            }
            double mult = mapPool.Curve is DataType.Curve.ScoreSaberV3Curve
                ? Math.Pow(ScoreSaberV3.Decay, index - 1)
                : CalculateWeightMulitplier(index, mapPool.AccumulationConstant);
            mapPool.DctWeightLookup[index] = mult;
            return mult;
        }

        protected virtual double CalculateWeightMulitplier(int index, float accumulationConstant)
        {
            return Math.Pow(accumulationConstant, (index - 1));
        }

        public static string CreateSeachString(string hash, string gameMode, int difficulty)
        {
            return $"{hash}_{gameMode}_{difficulty}".ToUpper();
        }

        public static double Zeroizer(double pp, double limit = 0.01)
        {
            if (pp < -limit || pp > limit) return pp;
            if ((pp > -limit && pp < 0) || (pp < limit && pp > 0)) return 0;
            return pp;
        }

        protected void SendMapPoolRefreshed()
        {
            OnMapPoolRefreshed?.Invoke(this, null);
        }

        internal bool IsPlayerFound(PPPMapPool mapPool)
        {
            if (!mapPool.IsPlayerFound)
            {
                return false;
            }
            return true;
        }

        internal async Task UpdateMapPoolDetails(PPPMapPool mapPool)
        {
            if (mapPool.DtUtcLastRefresh < DateTime.UtcNow.AddDays(-1))
            {
                await InternalUpdateMapPoolDetails(mapPool);
                mapPool.DtUtcLastRefresh = DateTime.UtcNow;
            }
        }

        internal abstract List<PPPMapPoolShort> GetMapPools();

        internal abstract Task<PPPPlayer> GetPlayerInfo(long userId, PPPMapPool mapPool);

        internal abstract Task<PPPScoreCollection> GetRecentScores(string userId, int pageSize, int page, PPPMapPool mapPool);

        internal abstract Task<PPPScoreCollection> GetAllScores(string userId, PPPMapPool mapPool);

        internal abstract Task<List<PPPPlayer>> GetPlayers(double fetchIndexPage, PPPMapPool mapPool);

        internal abstract Task<PPPBeatMapInfo> GetBeatMapInfoAsync(PPPBeatMapInfo beatMapInfo, PPPMapPool mapPool);

        internal abstract PPPBeatMapInfo ApplyModifiersToBeatmapInfo(PPPBeatMapInfo beatMapInfo, PPPMapPool mapPool, DataType.BeatSaberEncapsulation.GameplayModifiers gameplayModifiers, bool levelFailed = false, bool levelPaused = false);

        public abstract string CreateSeachString(string hash, DataType.BeatSaberEncapsulation.BeatmapKey beatmapKey);

        internal abstract Task InternalUpdateMapPoolDetails(PPPMapPool mapPool);

        public abstract Task UpdateAvailableMapPools();
        internal abstract bool IsScoreSetOnCurrentMapPool(PPPMapPool mapPool, PPPScoreSetData score);
        internal virtual string GetStarDisplay(PPPBeatMapInfo beatMapInfo)
        {
            return FormatStarRating(beatMapInfo.ModifiedStarRating?.Stars);
        }
        internal string FormatStarRating(double? starRating)
        {
            if ((starRating ?? 0) < 0)
            {
                return $"{0:N2}★";
            }
            else
            {
                return $"{starRating ?? 0:N2}★";
            }
        }

        internal virtual PPPMapPoolShort FindPoolWithPlayListId(string playListId)
        {
            return null;
        }

        internal virtual PPPMapPoolShort FindMapPoolForBeatMapInfo(PPPBeatMapInfo beatMapInfo)
        {
            return null;
        }

        internal virtual Task<PPPMapPoolShort> FindMapPoolForBeatMapInfoAsync(PPPBeatMapInfo beatMapInfo)
        {
            return Task.FromResult(FindMapPoolForBeatMapInfo(beatMapInfo));
        }

        internal PPPMapPoolShort FindPoolWithSyncURL(string syncUrl)
        {
            return _dctMapPool.Values.FirstOrDefault(x => x.SyncUrl == syncUrl);
        }

    }
}
