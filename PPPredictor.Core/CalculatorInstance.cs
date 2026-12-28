using PPPredictor.Core.API;
using PPPredictor.Core.Calculator;
using PPPredictor.Core.DataType;
using PPPredictor.Core.DataType.LeaderBoard;
using PPPredictor.Core.DataType.MapPool;
using PPPredictor.Core.Interface;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using static PPPredictor.Core.DataType.Enums;

namespace PPPredictor.Core
{
    public class CalculatorInstance : IDisposable
    {
        Dictionary<Leaderboard, PPCalculator> dctCalculator = new Dictionary<Leaderboard, PPCalculator> ();
        public event EventHandler<LoggingMessage> OnMessage;
        private volatile Settings settings;
        private readonly CancellationTokenSource lifetime = new CancellationTokenSource();
        private readonly CancellationToken lifetimeToken;
        private int disposed;
        private readonly object lifetimeGate = new object();
        private Task shutdown;
        private readonly SemaphoreSlim fullSyncGate = new SemaphoreSlim(1, 1);
        public bool IsDisposed => Volatile.Read(ref disposed) != 0;

        public CalculatorInstance(Settings settings)
        {
            this.settings = settings;
            lifetimeToken = lifetime.Token;
            Logging.OnMessage += ForwardMessage;
        }

        private void ForwardMessage(object sender, LoggingMessage message)
        {
            if (!IsDisposed) OnMessage?.Invoke(this, message);
        }

        public void Dispose()
        {
            lock (lifetimeGate)
            {
                if (Interlocked.Exchange(ref disposed, 1) != 0) return;
                Logging.OnMessage -= ForwardMessage;
                OnMessage = null;
                lifetime.Cancel();
            }
        }

        public Task ShutdownAsync()
        {
            lock (lifetimeGate) return shutdown ?? (shutdown = ShutdownCoreAsync());
        }

        private async Task ShutdownCoreAsync()
        {
            Dispose();
            await fullSyncGate.WaitAsync().ConfigureAwait(false);
            fullSyncGate.Release();
            foreach (var calculator in dctCalculator.Values)
            {
                await calculator.Semaphore.WaitAsync().ConfigureAwait(false);
                calculator.Semaphore.Release();
                await calculator.MapLookupSemaphore.WaitAsync().ConfigureAwait(false);
            }
            foreach (var calculator in dctCalculator.Values) calculator.Dispose();
            fullSyncGate.Dispose();
            lifetime.Dispose();
        }

        public DateTime LastSessionReset
        {
            get => settings.LastSessionReset;
        }

        public static async Task<CalculatorInstance> CreateAsync(Settings settings, Dictionary<string, LeaderboardData> dctLeaderboardData, Func<PPPBeatMapInfo, PPPBeatMapInfo> scoreSaberLookUpFunction, CancellationToken cancellationToken = default)
        {
            var instance = new CalculatorInstance(settings);
            try
            {
                using (cancellationToken.Register(instance.Dispose))
                {
                    await instance.InitializeOwnedAsync<ScoresaberAPI, BeatleaderAPI, HitbloqAPI, AccSaberApi>(settings, dctLeaderboardData, scoreSaberLookUpFunction);
                    return instance;
                }
            }
            catch { await instance.ShutdownAsync(); throw; }
        }

        internal static async Task<CalculatorInstance> CreateAsyncMock<SSAPI, BLAPI, HBAPI, ASAPI>(Settings settings, Dictionary<string, LeaderboardData> dctLeaderboardData, Func<PPPBeatMapInfo, PPPBeatMapInfo> scoreSaberLookUpFunction) where SSAPI : IScoresaberAPI, new() where BLAPI : IBeatLeaderAPI, new() where HBAPI : IHitBloqAPI, new() where ASAPI : IAccSaberAPI, new()
        {
            var instance = new CalculatorInstance(settings);
            try
            {
                await instance.InitializeOwnedAsync<SSAPI, BLAPI, HBAPI, ASAPI>(settings, dctLeaderboardData, scoreSaberLookUpFunction);
                return instance;
            }
            catch { await instance.ShutdownAsync(); throw; }
        }

        private async Task InitializeOwnedAsync<SSAPI, BLAPI, HBAPI, ASAPI>(Settings settings, Dictionary<string, LeaderboardData> data, Func<PPPBeatMapInfo, PPPBeatMapInfo> lookup)
            where SSAPI : IScoresaberAPI, new() where BLAPI : IBeatLeaderAPI, new() where HBAPI : IHitBloqAPI, new() where ASAPI : IAccSaberAPI, new()
        {
            var previous = NetworkUtil.RequestCancellation;
            NetworkUtil.RequestCancellation = lifetimeToken;
            try
            {
                lifetimeToken.ThrowIfCancellationRequested();
                await InitializeAsync<SSAPI, BLAPI, HBAPI, ASAPI>(settings, data, lookup);
                lifetimeToken.ThrowIfCancellationRequested();
            }
            finally { NetworkUtil.RequestCancellation = previous; }
        }

        private async Task InitializeAsync<SSAPI, BLAPI, HBAPI, ASAPI>(Settings settings, Dictionary<string, LeaderboardData> dctLeaderboardData, Func<PPPBeatMapInfo, PPPBeatMapInfo> scoreSaberLookUpFunction) where SSAPI : IScoresaberAPI, new() where BLAPI : IBeatLeaderAPI, new() where HBAPI : IHitBloqAPI, new() where ASAPI : IAccSaberAPI, new()
        {
            var savedOwners = dctLeaderboardData.Values.Where(x => x?.DctMapPool != null).SelectMany(x => x.DctMapPool.Values)
                .Select(x => x?.ScoreSync?.PlatformOwnerId).Where(x => !string.IsNullOrEmpty(x)).Distinct().ToList();
            if (savedOwners.Count > 0 && !savedOwners.Contains(settings.PlatformAccountId))
                settings.LastSessionReset = DateTime.MinValue;

            if (settings.IsScoreSaberEnabled)
            {
                if (scoreSaberLookUpFunction == null) throw new Exception("ScoreSaberLookUpFunction is missing");
                var v = new PPCalculatorScoreSaber<SSAPI>(dctLeaderboardData.TryGetValue(Leaderboard.ScoreSaber.ToString(), out var result) ? result.DctMapPool : null, settings, scoreSaberLookUpFunction);
                dctCalculator.Add(Leaderboard.ScoreSaber, v);
            }
            if(settings.IsBeatLeaderEnabled)
            {
                var v = new PPCalculatorBeatLeader<BLAPI>(dctLeaderboardData.TryGetValue(Leaderboard.BeatLeader.ToString(), out var result) ? result.DctMapPool : null, settings);
                dctCalculator.Add(Leaderboard.BeatLeader, v);
            }
            if (settings.IsHitbloqEnabled)
            {
                var v = new PPCalculatorHitBloq<HBAPI>(dctLeaderboardData.TryGetValue(Leaderboard.HitBloq.ToString(), out var result) ? result.DctMapPool : null, settings);
                dctCalculator.Add(Leaderboard.HitBloq, v);
            }
            if (settings.IsAccSaberEnabled)
            {
                var v = new PPCalculatorAccSaber<ASAPI>(dctLeaderboardData.TryGetValue(Leaderboard.AccSaber.ToString(), out var result) ? result.DctMapPool : null, settings);
                dctCalculator.Add(Leaderboard.AccSaber, v);
            }
            if(dctCalculator.Count == 0)
            {
                var v = new PPCalculatorNoLeaderboard(null, settings);
                dctCalculator.Add(Leaderboard.NoLeaderboard, v);
            }

            var updateAvailableMapPoolsTask = dctCalculator.Values.Select(item => item.UpdateAvailableMapPools());
            await Task.WhenAll(updateAvailableMapPoolsTask);
            foreach (var calculator in dctCalculator.Values) calculator.SynchronizeOwners();
        }

        public void AssignSettings(Settings settings)
        {
            if (PlatformAccountId != settings.PlatformAccountId) settings.LastSessionReset = DateTime.MinValue;
            this.settings = settings;
            foreach (var item in dctCalculator.Values)
            {
                item.AssignSettings(settings);
                item.SynchronizeOwners();
            }
        }

        internal PPCalculator GetCalculator(Leaderboard leaderboard)
        {
            if(dctCalculator.TryGetValue(leaderboard, out PPCalculator calculator)){
                return calculator;
            }
            else
            {
                throw new Exception($"PPCalculator not found for {leaderboard}");
            }
        }

        public double CalculatePPatPercentage(Leaderboard leaderBoard, string mapPoolId, PPPBeatMapInfo _currentBeatMapInfo, double percentage, bool failed, bool paused)
        {
            (PPCalculator calculator, PPPMapPool mapPool) = GetCalculatorAndMapPool(leaderBoard, mapPoolId);
            return calculator.CalculatePPatPercentage(_currentBeatMapInfo, mapPool, percentage, failed, paused);
        }

        internal double? CalculateRawPPForPrediction(Leaderboard board, string poolId, PPPBeatMapInfo map, double percentage, bool failed, bool paused)
        {
            var (calculator, pool) = GetCalculatorAndMapPool(board, poolId);
            return calculator.CalculateRawPPForPrediction(map, pool, percentage, failed, paused);
        }

        public PPPBeatMapInfo ApplyModifiersToBeatmapInfo(Leaderboard leaderBoard, string mapPoolId, PPPBeatMapInfo beatMapInfo, DataType.BeatSaberEncapsulation.GameplayModifiers gameplayModifiers, bool levelFailed = false, bool levelPaused = false)
        {
            (PPCalculator calculator, PPPMapPool mapPool) = GetCalculatorAndMapPool(leaderBoard, mapPoolId);
            var snapshot = beatMapInfo.Copy();
            snapshot.MaxPP = -1;
            snapshot.CalculationBlockReason = PPCalculationBlockReason.None;
            return calculator.ApplyModifiersToBeatmapInfo(snapshot, mapPool, gameplayModifiers, levelFailed, levelPaused);
        }

        public double CalculateMaxPP(Leaderboard leaderBoard, string mapPoolId, PPPBeatMapInfo currentBeatMapInfo)
        {
            try
            {
                (PPCalculator calculator, PPPMapPool mapPool) = GetCalculatorAndMapPool(leaderBoard, mapPoolId);
                return calculator.CalculateMaxPP(currentBeatMapInfo, mapPool);
            }
            catch (Exception ex)
            {

                throw new Exception($"Error in CalculateMaxPP {ex.Message}");
            }
        }

        public Task<RankGainResult> GetPlayerRankGain(Leaderboard leaderBoard, string mapPoolId, double pp) =>
            GetPlayerRankGain(leaderBoard, mapPoolId, pp, null);

        public Task<RankGainResult> GetPlayerRankGain(Leaderboard leaderBoard, string mapPoolId, PPGainResult prediction) =>
            GetPlayerRankGain(leaderBoard, mapPoolId, prediction.PpTotal, prediction);

        private Task<RankGainResult> GetPlayerRankGain(Leaderboard board, string poolId, double pp, PPGainResult prediction)
        {
            var (calculator, pool) = GetCalculatorAndMapPool(board, poolId);
            var owner = GetOwner(calculator, pool);
            return SemaphoreFunction(calculator.Semaphore, () => Task.Run(() =>
                calculator.GetPlayerRankGain(pp, pool, prediction, owner)));
        }

        public PPGainResult GetPlayerScorePPGain(Leaderboard leaderBoard, string mapPoolId, string mapSearchString, double pp)
        {
            (PPCalculator calculator, PPPMapPool mapPool) = GetCalculatorAndMapPool(leaderBoard, mapPoolId);
            lock (mapPool.DataLock)
            {
                calculator.EnsureOwner(mapPool);
                return calculator.GetPlayerScorePPGain(mapSearchString, pp, mapPool);
            }
        }

        internal bool IsV3TopDue()
        {
            var (calculator, pool) = GetCalculatorAndMapPool(Leaderboard.ScoreSaber, ScoreSaberV3Api.PoolId);
            lock (pool.DataLock) return calculator.EnsureOwner(pool).V3TopDue(DateTime.UtcNow);
        }

        internal DateTime? GetV3SnapshotRetryAtUtc()
        {
            if (!dctCalculator.TryGetValue(Leaderboard.ScoreSaber, out var calculator)
                || !calculator._dctMapPool.TryGetValue(ScoreSaberV3Api.PoolId, out var pool)) return null;
            lock (pool.DataLock) return calculator.EnsureOwner(pool).V3SnapshotRetryAtUtc;
        }

        internal bool IsV3MapCurrent(PPPBeatMapInfo map)
        {
            if (map?.V3Map == null) return false;
            var pool = GetCalculator(Leaderboard.ScoreSaber).GetMapPoolById(ScoreSaberV3Api.PoolId);
            lock (pool.DataLock) return IsV3MapCurrent(map, pool);
        }

        private bool IsV3MapCurrent(PPPBeatMapInfo map, PPPMapPool pool)
        {
            if (map.V3Map == null) return false;
            var age = DateTime.UtcNow - map.V3Map.FetchedUtc;
            return pool.ScoreSaberCacheGeneration == map.V3Map.Generation
                && age >= TimeSpan.Zero && age < settings.ScoreSaberV3CacheDuration;
        }

        internal Func<double, PPGainResult> CaptureV3Gain(string key, out double? best) =>
            CaptureV3Gain(key, out best, null, false);

        internal Func<double, PPGainResult> CaptureV3ImproveGain(PPPBeatMapInfo map, bool loadingScores) =>
            CaptureV3Gain(map.SelectedMapSearchString, out _, map, loadingScores);

        private ImproveScorePreview FindImprovePreview(PPCalculator calculator, PPPMapPool pool, PPPBeatMapInfo map)
        {
            if (pool.ImprovePreviews == null ||
                (pool.Id == ScoreSaberV3Api.PoolId && (pool.ScoreSync.V3CacheInvalidated || !IsV3MapCurrent(map, pool)))) return null;
            return pool.ImprovePreviews.TryGetValue(calculator.ImprovePreviewKey(map, pool), out var preview) ? preview : null;
        }

        internal bool HasImprovePreview(Leaderboard board, string poolId)
        {
            var (calculator, pool) = GetCalculatorAndMapPool(board, poolId);
            lock (pool.DataLock)
            {
                calculator.EnsureOwner(pool);
                return pool.ImprovePreviews != null;
            }
        }

        internal (ImproveScorePreview Snapshot, Func<double, double> Gain, bool BestKnown) CaptureImprovePreview(
            Leaderboard board, string poolId, PPPBeatMapInfo map)
        {
            if (string.IsNullOrEmpty(map?.SelectedMapSearchString)) return default;
            var (calculator, pool) = GetCalculatorAndMapPool(board, poolId);
            lock (pool.DataLock)
            {
                calculator.EnsureOwner(pool);
                var preview = FindImprovePreview(calculator, pool, map);
                return (preview, preview?.CaptureGain(map.SelectedMapSearchString), preview?.HasBest(map.SelectedMapSearchString) == true);
            }
        }

        internal Task FetchImprovePersonalBest(Leaderboard board, string poolId, PPPBeatMapInfo map,
            ImproveScorePreview expected, CancellationToken cancellation)
        {
            var (calculator, pool) = GetCalculatorAndMapPool(board, poolId);
            return SemaphoreFunction(calculator.MapLookupSemaphore, async () =>
            {
                using (var linked = CancellationTokenSource.CreateLinkedTokenSource(lifetimeToken, cancellation))
                {
                    linked.Token.ThrowIfCancellationRequested();
                    var previousToken = NetworkUtil.RequestCancellation;
                    NetworkUtil.RequestCancellation = linked.Token;
                    try
                    {
                        ScoreSyncState owner;
                        lock (pool.DataLock)
                        {
                            owner = calculator.EnsureOwner(pool);
                            if (!ReferenceEquals(FindImprovePreview(calculator, pool, map), expected)
                                || expected.HasBest(map.SelectedMapSearchString)) return;
                        }
                        double? best = await calculator.GetImprovePersonalBest(owner.OwnerId, map, pool);
                        linked.Token.ThrowIfCancellationRequested();
                        lock (pool.DataLock)
                            if (best.HasValue && calculator.IsCurrentOwner(pool, owner)
                                && ReferenceEquals(FindImprovePreview(calculator, pool, map), expected))
                                expected.SetBest(map.SelectedMapSearchString, best.Value);
                    }
                    finally { NetworkUtil.RequestCancellation = previousToken; }
                }
            });
        }

        private Func<double, PPGainResult> CaptureV3Gain(string key, out double? best, PPPBeatMapInfo improveMap, bool loadingScores)
        {
            best = null;
            if (string.IsNullOrEmpty(key)) return null;
            var (calculator, pool) = GetCalculatorAndMapPool(Leaderboard.ScoreSaber, ScoreSaberV3Api.PoolId);
            lock (pool.DataLock)
            {
                var owner = calculator.EnsureOwner(pool);
                if (improveMap != null && (owner.V3CacheInvalidated || !IsV3MapCurrent(improveMap, pool))) return null;
                bool hasCurrentScores = calculator.HasScoreDataForPPGain(pool);
                if (!hasCurrentScores && (improveMap == null || !pool.HasConsistentV3History)) return null;
                var history = pool.V3History;
                var total = pool.CurrentPlayer.Pp;
                var type = settings.PpGainCalculationType;
                var status = !hasCurrentScores || loadingScores || pool.HasRefreshFailure ? PPGainStatus.Cached : PPGainStatus.Available;
                best = history.Best(key);
                return raw => history.Gain(key, raw, total, type, status);
            }
        }

        public bool HasScoreDataForPPGain(Leaderboard leaderBoard, string mapPoolId)
        {
            (PPCalculator calculator, PPPMapPool mapPool) = GetCalculatorAndMapPool(leaderBoard, mapPoolId);
            lock (mapPool.DataLock)
            {
                calculator.EnsureOwner(mapPool);
                return calculator.HasScoreDataForPPGain(mapPool);
            }
        }

        public PPPMapPoolShort FindPoolWithPlayListId(Leaderboard leaderBoard, string playListId)
        {
            PPCalculator calculator = GetCalculator(leaderBoard);
            return calculator.FindPoolWithPlayListId(playListId);
        }
        public PPPMapPoolShort FindPoolWithSyncURL(Leaderboard leaderBoard, string syncUrl)
        {
            PPCalculator calculator = GetCalculator(leaderBoard);
            return calculator.FindPoolWithSyncURL(syncUrl);
        }

        public PPPMapPoolShort FindMapPoolForBeatMapInfo(Leaderboard leaderBoard, PPPBeatMapInfo beatMapInfo)
        {
            PPCalculator calculator = GetCalculator(leaderBoard);
            return calculator.FindMapPoolForBeatMapInfo(beatMapInfo);
        }

        public async Task<PPPMapPoolShort> FindMapPoolForBeatMapInfoAsync(Leaderboard leaderBoard, PPPBeatMapInfo beatMapInfo)
        {
            PPCalculator calculator = GetCalculator(leaderBoard);
            var gate = leaderBoard == Leaderboard.AccSaber ? calculator.MapLookupSemaphore : calculator.Semaphore;
            return await SemaphoreFunction(gate,
                () => Task.Run(() => calculator.FindMapPoolForBeatMapInfoAsync(beatMapInfo)));
        }

        public List<PPPMapPoolShort> GetMapPools(Leaderboard leaderBoard)
        {
            PPCalculator calculator = GetCalculator(leaderBoard);
            return calculator.GetMapPools();
        }
        


        public double? GetPersonalBest(Leaderboard leaderBoard, string mapPoolId, string mapSearchString)
        {
            (PPCalculator calculator, PPPMapPool mapPool) = GetCalculatorAndMapPool(leaderBoard, mapPoolId);
            lock (mapPool.DataLock)
            {
                calculator.EnsureOwner(mapPool);
                return calculator.GetPersonalBest(mapSearchString, mapPool);
            }
        }

        
        public async Task<(PPPPlayer, PPPPlayer)> UpdatePlayer(Leaderboard leaderBoard, string mapPoolId, bool doResetSession)
        {
            var (calculator, pool) = GetCalculatorAndMapPool(leaderBoard, mapPoolId);
            var requestedOwner = GetOwner(calculator, pool);
            return await SemaphoreFunction(calculator.Semaphore, () => Task.Run(async () =>
            {
                var owner = await ResolveOwner(calculator, pool, requestedOwner);
                return owner == null ? (null, new PPPPlayer(true)) : await calculator.UpdatePlayer(pool, doResetSession, owner);
            }));
        }

        public bool IsScoreSetOnCurrentMapPool(Leaderboard leaderBoard, string mapPoolId, PPPScoreSetData data)
        {
            if (!IsCurrentScoreEvent(data)) return false;
            (PPCalculator calculator, PPPMapPool mapPool) = GetCalculatorAndMapPool(leaderBoard, mapPoolId);
            lock (mapPool.DataLock) return calculator.IsScoreSetOnCurrentMapPool(mapPool, data);
        }

        internal string PlatformAccountId => settings.PlatformAccountId;

        private bool IsCurrentScoreEvent(PPPScoreSetData data) =>
            string.IsNullOrEmpty(data?.userId) || data.userId == PlatformAccountId;

        public async Task<PPPBeatMapInfo> GetBeatMapInfoAsync(Leaderboard leaderBoard, string mapPoolId, PPPBeatMapInfo beatMapInfo)
        {
            (PPCalculator calculator, PPPMapPool mapPool) = GetCalculatorAndMapPool(leaderBoard, mapPoolId);
            var gate = leaderBoard == Leaderboard.ScoreSaber || leaderBoard == Leaderboard.BeatLeader || leaderBoard == Leaderboard.AccSaber
                ? calculator.MapLookupSemaphore : calculator.Semaphore;
            var i = await SemaphoreFunction(gate,
                () => Task.Run(() => calculator.GetBeatMapInfoAsync(beatMapInfo, mapPool))
            );
            return i;
        }

        public async Task UpdateMapPoolDetails(Leaderboard leaderBoard, string mapPoolId)
        {
            (PPCalculator calculator, PPPMapPool mapPool) = GetCalculatorAndMapPool(leaderBoard, mapPoolId);
            await SemaphoreFunction(calculator.Semaphore,
                () => Task.Run(() => calculator.UpdateMapPoolDetails(mapPool))
            );
        }

        public async Task<bool> GetPlayerScores(Leaderboard leaderBoard, string mapPoolId, int pageSize, int largePageSize, bool fetchOnePage = false, Action<int, int> progressChanged = null, PPPScoreSetData expectedScore = null, bool forceFullRefresh = false, bool allowFullRefresh = true)
        {
            var (calculator, pool) = GetCalculatorAndMapPool(leaderBoard, mapPoolId);
            var requestedOwner = GetOwner(calculator, pool);
            return await SemaphoreFunction(calculator.Semaphore, () => Task.Run(async () =>
            {
                if (!IsCurrentScoreEvent(expectedScore)) return false;
                var owner = await ResolveOwner(calculator, pool, requestedOwner);
                return owner != null && await calculator.GetPlayerScores(pool, pageSize, largePageSize, fetchOnePage,
                    progressChanged, expectedScore, forceFullRefresh, allowFullRefresh, requiredOwner: owner);
            }));
        }

        private static ScoreSyncState GetOwner(PPCalculator calculator, PPPMapPool pool)
        {
            lock (pool.DataLock) return calculator.EnsureOwner(pool);
        }

        private static async Task<ScoreSyncState> ResolveOwner(PPCalculator calculator, PPPMapPool pool, ScoreSyncState requestedOwner)
        {
            lock (pool.DataLock)
                if (!calculator.IsCurrentOwner(pool, requestedOwner)) return null;

            await calculator.ResolveUserIdAsync();
            lock (pool.DataLock)
            {
                var owner = calculator.EnsureOwner(pool);
                // HitBloq can resolve a new provider ID during this operation for the same platform account.
                if (ReferenceEquals(owner, requestedOwner)
                    || (calculator._leaderboardInfo.Leaderboard == Leaderboard.HitBloq && owner.PlatformOwnerId == requestedOwner.PlatformOwnerId))
                    return owner;
                return null;
            }
        }

        public bool HasDataRefreshFailed(Leaderboard leaderBoard, string mapPoolId)
        {
            var (calculator, mapPool) = GetCalculatorAndMapPool(leaderBoard, mapPoolId);
            lock (mapPool.DataLock)
            {
                calculator.EnsureOwner(mapPool);
                return mapPool.HasRefreshFailure;
            }
        }

        public bool RequiresScoreRefresh(Leaderboard leaderBoard, string mapPoolId)
        {
            var (calculator, pool) = GetCalculatorAndMapPool(leaderBoard, mapPoolId);
            lock (pool.DataLock)
            {
                calculator.EnsureOwner(pool);
                return pool.ScoresRequireRefresh;
            }
        }

        private static bool CanSync(Leaderboard board, string poolId) => board != Leaderboard.NoLeaderboard
            && !((board == Leaderboard.HitBloq || board == Leaderboard.AccSaber) && poolId == "-1");

        internal List<string> GetScoreRefreshPoolIds(Leaderboard board, string selectedPoolId)
        {
            var calculator = GetCalculator(board);
            var ids = new List<string>();
            foreach (var pool in calculator._dctMapPool.Values)
            {
                if (!CanSync(board, pool.Id)) continue;
                lock (pool.DataLock)
                {
                    var owner = calculator.EnsureOwner(pool);
                    // A refresh flag alone can come from first owner assignment in older saves.
                    if (pool.Id == selectedPoolId || pool.HasScoreDataFetched || owner.PendingReason != FullScoreSyncReason.None
                        || owner.ExpectedScores.Count > 0)
                        ids.Add(pool.Id);
                }
            }
            return ids;
        }

        public FullScoreSyncReason GetRequiredFullSync(Leaderboard board, string poolId, bool afterScore = false)
        {
            if (!CanSync(board, poolId)) return FullScoreSyncReason.None;
            var (calculator, pool) = GetCalculatorAndMapPool(board, poolId);
            lock (pool.DataLock)
            {
                var owner = calculator.EnsureOwner(pool);
                if (!pool.HasScoreDataFetched || !owner.HasCompleteScores)
                {
                    pool.ScoresRequireRefresh = true;
                    return FullScoreSyncReason.MissingCache;
                }
                if (pool.ScoresRequireRefresh) return FullScoreSyncReason.RatingChanged;
                // AccSaber Overall needs the category lists as well as the saved combined scores.
                if (board == Leaderboard.AccSaber && pool.MapPoolType == MapPoolType.Default && !calculator.HasScoreDataForPPGain(pool))
                    return FullScoreSyncReason.MissingCache;
                return afterScore && !calculator._leaderboardInfo.HasGetRecentScoresFunctionality
                    ? FullScoreSyncReason.ScoreSubmitted : FullScoreSyncReason.None;
            }
        }

        public void RequestFullScoreSync(Leaderboard board, string poolId, FullScoreSyncReason reason)
        {
            if (!CanSync(board, poolId)) return;
            var (calculator, pool) = GetCalculatorAndMapPool(board, poolId);
            lock (pool.DataLock)
            {
                calculator.EnsureOwner(pool).Request(reason);
            }
        }

        public void ScheduleStartupSyncs()
        {
            foreach (var entry in dctCalculator)
                foreach (var pool in entry.Value._dctMapPool.Values)
                    if (CanSync(entry.Key, pool.Id))
                        lock (pool.DataLock)
                        {
                            entry.Value.EnsureOwner(pool).CheckStartup(DateTime.UtcNow, pool.HasScoreDataFetched);
                        }
        }

        public List<(Leaderboard Board, string PoolId, FullScoreSyncReason Reason)> GetPendingFullSyncs()
        {
            var now = DateTime.UtcNow;
            var requests = new List<(Leaderboard, string, FullScoreSyncReason)>();
            foreach (var entry in dctCalculator)
                foreach (var pool in entry.Value._dctMapPool.Values)
                    if (CanSync(entry.Key, pool.Id))
                        lock (pool.DataLock)
                        {
                            var owner = entry.Value.EnsureOwner(pool);
                            if (owner.ExpectedScores.Values.Any(score => ScoreSyncState.IsExpectationExpired(score, now)))
                                owner.Request(FullScoreSyncReason.ScoreSubmitted);
                            if (owner.CanRun(now)) requests.Add((entry.Key, pool.Id, owner.PendingReason));
                        }
            return requests.OrderByDescending(x => x.Item3).ToList();
        }

        public void RegisterExpectedScore(Leaderboard board, string poolId, PPPScoreSetData score)
        {
            if (string.IsNullOrEmpty(score.hash) || !CanSync(board, poolId)
                || (board == Leaderboard.ScoreSaber && poolId == ScoreSaberV3Api.PoolId)) return;
            var (calculator, pool) = GetCalculatorAndMapPool(board, poolId);
            lock (pool.DataLock)
            {
                if (!IsCurrentScoreEvent(score)) return;
                var owner = calculator.EnsureOwner(pool);
                if (string.IsNullOrEmpty(owner.OwnerId)) return;
                owner.ExpectedScores.TryGetValue(score.hash, out var previous);
                bool hasId = score.scoreId > 0;
                if (hasId && previous?.scoreId == score.scoreId && previous.score == score.score) return;
                var now = DateTime.UtcNow;
                double? pp = score.pp;
                long? value = score.score;
                if (!hasId && previous != null && !(previous.scoreId > 0))
                {
                    // A duplicate must not extend the window, even while a full fetch is in flight.
                    if (!ScoreSyncState.IsExpectationExpired(previous, now))
                    {
                        if (!pp.HasValue || previous.pp > pp) pp = previous.pp;
                        if (!value.HasValue || previous.score > value) value = previous.score;
                    }
                    if (previous.pp == pp && previous.score == value) return;
                }
                owner.ExpectedScores[score.hash] = new PPPScoreSetData
                {
                    hash = score.hash,
                    pp = pp,
                    score = value,
                    scoreId = hasId ? score.scoreId : null,
                    RegisteredAtUtc = now
                };
                owner.DiscardInterruptedPages();
                owner.ResetMismatch();
            }
        }

        public void SuppressMismatchAfterGameplay()
        {
            foreach (var calculator in dctCalculator.Values)
                foreach (var pool in calculator._dctMapPool.Values)
                    lock (pool.DataLock)
                    {
                        pool.ScoreSync.SuppressMismatchUntilUtc = DateTime.UtcNow.AddSeconds(60);
                        pool.ScoreSync.ResetMismatch();
                    }
        }

        public void ObserveScoreRefresh(Leaderboard board, string poolId, bool inMenu)
        {
            var (calculator, pool) = GetCalculatorAndMapPool(board, poolId);
            lock (pool.DataLock)
            {
                var owner = calculator.EnsureOwner(pool);
                owner.Observe(DateTime.UtcNow,
                    inMenu && pool.HasScoreDataFetched && owner.HasCompleteScores && !pool.ScoreRefreshFailed && !pool.ProfileRefreshFailed
                        && !pool.ScoresRequireRefresh,
                    calculator.GetComparableTotal(pool), pool.CurrentPlayer.Pp);
            }
        }

        public List<string> GetDueConfirmationPools(Leaderboard board)
        {
            var result = new List<string>();
            var calculator = GetCalculator(board);
            foreach (var pool in calculator._dctMapPool.Values)
                lock (pool.DataLock)
                {
                    var owner = calculator.EnsureOwner(pool);
                    if (owner.PendingReason == FullScoreSyncReason.None && owner.NeedsConfirmation(DateTime.UtcNow)) result.Add(pool.Id);
                }
            return result;
        }

        public (PPPPlayer Session, PPPPlayer Current) GetCachedPlayers(Leaderboard board, string poolId)
        {
            var (calculator, pool) = GetCalculatorAndMapPool(board, poolId);
            lock (pool.DataLock)
            {
                calculator.EnsureOwner(pool);
                return (pool.SessionPlayer, pool.CurrentPlayer);
            }
        }

        public Task<bool> SynchronizeScores(Leaderboard board, string poolId, CancellationToken cancellationToken,
            Action<int, int> progress = null, bool prepareImproveTargets = false)
        {
            var (calculator, pool) = GetCalculatorAndMapPool(board, poolId);
            var requestedOwner = GetOwner(calculator, pool);
            return SemaphoreFunction(fullSyncGate, () => SemaphoreFunction(calculator.Semaphore, () => Task.Run(async () =>
            {
                using (var linked = CancellationTokenSource.CreateLinkedTokenSource(lifetimeToken, cancellationToken))
                {
                    var previous = NetworkUtil.RequestCancellation;
                    NetworkUtil.RequestCancellation = linked.Token;
                    var owner = requestedOwner;
                    try
                    {
                        linked.Token.ThrowIfCancellationRequested();
                        lock (pool.DataLock)
                            if (!owner.CanRun(DateTime.UtcNow)) return false;
                        owner = await ResolveOwner(calculator, pool, requestedOwner);
                        if (owner == null) return false;
                        int attempts;
                        lock (pool.DataLock)
                        {
                            if (!calculator.IsCurrentOwner(pool, owner)) return false;
                            if (!ReferenceEquals(owner, requestedOwner)) owner.Request(FullScoreSyncReason.MissingCache);
                            if (!owner.CanRun(DateTime.UtcNow)) return false;
                            attempts = owner.ExpectedScores.Count > 0 ? 3 : 1;
                        }
                        for (int attempt = 0; attempt < attempts; attempt++)
                        {
                            lock (pool.DataLock)
                            {
                                if (!calculator.IsCurrentOwner(pool, owner)) return false;
                                owner.LastV3SnapshotMismatch = false;
                            }
                            var player = await calculator.GetProfile(pool, owner.OwnerId);
                            linked.Token.ThrowIfCancellationRequested();
                            lock (pool.DataLock)
                            {
                                if (!calculator.IsCurrentOwner(pool, owner)) return false;
                                if (player == null || player.IsErrorUser || double.IsNaN(player.Pp) || double.IsInfinity(player.Pp) || player.Pp < 0)
                                {
                                    pool.ProfileRefreshFailed = true;
                                    break;
                                }
                            }
                            bool scores = await calculator.GetPlayerScores(pool, calculator._leaderboardInfo.LargePageSize,
                                calculator._leaderboardInfo.LargePageSize, progressChanged: progress, forceFullRefresh: true,
                                requireAllExpected: true, onCommitted: () =>
                                {
                                    calculator.CommitPlayer(pool, player, false);
                                    owner.Complete(DateTime.UtcNow);
                                }, requiredOwner: owner, initialProfile: player, prepareImproveTargets: prepareImproveTargets);
                            if (scores) return true;
                            linked.Token.ThrowIfCancellationRequested();
                            lock (pool.DataLock)
                                if (!calculator.IsCurrentOwner(pool, owner) || !owner.LastFetchUnconfirmed) break;
                            if (attempt + 1 < attempts) await Task.Delay(1500 * (attempt + 1), linked.Token);
                        }
                        lock (pool.DataLock)
                        {
                            if (calculator.IsCurrentOwner(pool, owner))
                            {
                                owner.Fail(DateTime.UtcNow, owner.LastV3SnapshotMismatch);
                                pool.ScoreRefreshFailed = true;
                            }
                        }
                        return false;
                    }
                    catch (OperationCanceledException) when (linked.IsCancellationRequested) { throw; }
                    catch (Exception ex)
                    {
                        lock (pool.DataLock)
                            if (owner != null && calculator.IsCurrentOwner(pool, owner)) owner.Fail(DateTime.UtcNow);
                        Logging.ErrorPrint($"Full score sync failed for {board}/{poolId}: {ex.Message}");
                        return false;
                    }
                    finally { NetworkUtil.RequestCancellation = previous; }
                }
            })));
        }

        public Dictionary<string, LeaderboardData> GetSaveData()
        {
            Dictionary<string, LeaderboardData> dctLeaderboardData = new Dictionary<string, LeaderboardData>();
            foreach (var calculator in dctCalculator.Values)
            {
                LeaderboardData data = new LeaderboardData()
                {
                    DctMapPool = calculator._dctMapPool.ToDictionary(x => x.Key, x => CopyMapPool(calculator, x.Value))
                };
            dctLeaderboardData.Add(calculator._leaderboardInfo.LeaderboardName, data);
            }
            return dctLeaderboardData;
        }

        private static PPPMapPool CopyMapPool(PPCalculator calculator, PPPMapPool pool)
        {
            lock (pool.DataLock)
            {
                calculator.EnsureOwner(pool);
                return Newtonsoft.Json.JsonConvert.DeserializeObject<PPPMapPool>(Newtonsoft.Json.JsonConvert.SerializeObject(pool,
                    new Newtonsoft.Json.JsonSerializerSettings { NullValueHandling = Newtonsoft.Json.NullValueHandling.Ignore }));
            }
        }

        private (PPCalculator, PPPMapPool) GetCalculatorAndMapPool(Leaderboard leaderBoard, string mapPoolId)
        {
            var calculator = GetCalculator(leaderBoard);
            var mapPool = calculator.GetMapPoolById(mapPoolId);
            return (calculator, mapPool);
        }

        internal string GetStarDisplayForCalculator(Leaderboard leaderboardName, string mapPoolId, PPPBeatMapInfo beatMapInfo)
        {
            (PPCalculator calculator, PPPMapPool mapPool) = GetCalculatorAndMapPool(leaderboardName, mapPoolId);
            return calculator.GetStarDisplay(beatMapInfo);
        }

        private async Task<T> SemaphoreFunction<T>(SemaphoreSlim sem, Func<Task<T>> function)
        {
            lifetimeToken.ThrowIfCancellationRequested();
            await sem.WaitAsync(lifetimeToken);
            var previous = NetworkUtil.RequestCancellation;
            NetworkUtil.RequestCancellation = lifetimeToken;
            try
            {
                lifetimeToken.ThrowIfCancellationRequested();
                T result = await function();
                lifetimeToken.ThrowIfCancellationRequested();
                return result;
            }
            finally
            {
                NetworkUtil.RequestCancellation = previous;
                sem.Release();
            }
        }

        private Task SemaphoreFunction(SemaphoreSlim sem, Func<Task> function)
        {
            return SemaphoreFunction(sem, async () => { await function(); return true; });
        }
    }
}
