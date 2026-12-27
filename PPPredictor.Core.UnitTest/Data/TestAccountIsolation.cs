using PPPredictor.Core;
using PPPredictor.Core.DataType;
using PPPredictor.Core.DataType.Curve;
using PPPredictor.Core.DataType.LeaderBoard;
using PPPredictor.Core.DataType.MapPool;
using PPPredictor.Core.DataType.Score;
using PPPredictor.Core.Interface;
using PPPredictor.Core.UnitTest.MockService;
using UnitTests.LeaderBoard;
using static PPPredictor.Core.DataType.Enums;
using static PPPredictor.Core.DataType.LeaderBoard.AccSaberDataTypes;
using static PPPredictor.Core.DataType.LeaderBoard.HitBloqDataTypes;
using static PPPredictor.Core.DataType.LeaderBoard.ScoreSaberDataTypes;

namespace UnitTests.Data
{
    [TestClass]
    [DoNotParallelize]
    public class TestAccountIsolation
    {
        private const string PlatformA = "1001", PlatformB = "1002";
        private const string NativeA = "123", NativeB = "456";
        private const string HitBloqA = "701", HitBloqB = "702";
        private const string OldMap = "OLD_SOLOSTANDARD_9", NewMap = "NEW_SOLOSTANDARD_9";

        internal sealed class ScoreApi : MockScoreSaberApi, IScoresaberAPI
        {
            internal static Func<long, Task<ScoreSaberPlayer>> Profile = null!;
            internal static Func<string, Task<ScoreSaberPlayerScoreList>> Scores = null!;

            Task<ScoreSaberPlayer> IScoresaberAPI.GetPlayer(long id) => Profile(id);
            Task<ScoreSaberPlayerScoreList> IScoresaberAPI.GetPlayerScores(string id, int? limit, int? page) => Scores(id);
        }

        internal sealed class HitApi : MockHitBloq, IHitBloqAPI
        {
            internal static Func<string, Task<HitBloqUserId>> Resolve = null!;
            internal static readonly List<string> LookupIds = new(), ProfileIds = new(), ScoreIds = new();
            Task<List<HitBloqMapPool>> IHitBloqAPI.GetHitBloqMapPools() => Task.FromResult(new List<HitBloqMapPool>
            {
                new() { id = "existing", title = "Cached pool" }, new() { id = "new", title = "New pool" }
            });
            Task<HitBloqUserId> IHitBloqAPI.GetHitBloqUserIdByUserId(string id)
            {
                LookupIds.Add(id);
                return Resolve(id);
            }
            Task<HitBloqUser> IHitBloqAPI.GetHitBloqUserByPool(long id, string poolId)
            {
                ProfileIds.Add(id.ToString());
                return Task.FromResult(new HitBloqUser { cr = 500, rank = 11 });
            }
            Task<List<HitBloqScores>> IHitBloqAPI.GetAllScores(string id, string poolId)
            {
                ScoreIds.Add(id);
                return Task.FromResult(new List<HitBloqScores> { new() { song_id = "NEW_ep_s", cr_received = 120 } });
            }
        }

        [TestInitialize]
        public void Initialize()
        {
            ScoreApi.Profile = _ => Task.FromResult(new ScoreSaberPlayer { pp = 450, rank = 11 });
            ScoreApi.Scores = _ => Task.FromResult(Page("NEW"));
            HitApi.LookupIds.Clear();
            HitApi.ProfileIds.Clear();
            HitApi.ScoreIds.Clear();
            HitApi.Resolve = platform => Task.FromResult(new HitBloqUserId { id = platform == PlatformA ? 701 : 702 });
        }

        private static ScoreSaberPlayerScoreList Page(string hash) => new()
        {
            metadata = new ScoreSaberScoreListMetadata { page = 1, itemsPerPage = 100, total = 1 },
            playerScores = new()
            {
                new ScoreSaberPlayerScore
                {
                    score = new ScoreSaberScore { pp = 120 },
                    leaderboard = new ScoreSaberLeaderboardInfo { songHash = hash,
                        difficulty = new ScoreSaberDifficulty { difficulty = 9, gameMode = "SoloStandard" } }
                }
            }
        };

        private static Settings Active(Leaderboard board, string userId, string platformId) =>
            new(board == Leaderboard.ScoreSaber, board == Leaderboard.BeatLeader, board == Leaderboard.HitBloq, board == Leaderboard.AccSaber,
                userId, PPGainCalculationType.Weighted, MapPoolSorting.Alphabetical, platformId, -7, DateTime.Now.AddHours(-1), 12);

        private static PPPMapPool CachedPool(string id, string? platformId, string userId)
        {
            var pool = new PPPMapPool
            {
                Id = id, MapPoolType = id == "-1" || id == "overall" ? MapPoolType.Default : MapPoolType.Custom,
                CurveInfo = new CurveInfo(CurveType.ScoreSaber), AccumulationConstant = 0.965f,
                CurrentPlayer = new PPPPlayer { Pp = 900, Rank = 2, Country = "X" },
                SessionPlayer = new PPPPlayer { Pp = 800 },
                DtLastScoreSet = DateTimeOffset.UtcNow,
                LsScores = new() { new ShortScore(OldMap, 250) },
                LsLeaderboadInfo = new() { new ShortScore(OldMap, new PPPStarRating(5), DateTime.Now, "tech") },
                LsPlayerRankings = new() { new PPPPlayer { Pp = 950, Rank = 1 } },
                PlayerRankingsFetchedAtUtc = DateTime.UtcNow,
                PlayerRankingsRetryAfterUtc = DateTime.UtcNow.AddSeconds(5),
                ScoreSync = new ScoreSyncState { PlatformOwnerId = platformId, OwnerId = userId, HasCompleteScores = true,
                    LastFullSyncUtc = DateTime.UtcNow.AddDays(-1) }
            };
            return pool;
        }

        private static Task<CalculatorInstance> Create(Leaderboard board, PPPMapPool pool, string userId, string platformId) =>
            CalculatorInstance.CreateAsyncMock<ScoreApi, MockBeatLeader, HitApi, TestAccSaber.Api>(Active(board, userId, platformId),
                new() { [board.ToString()] = new LeaderboardData { DctMapPool = new() { [pool.Id] = pool } } }, _ => new PPPBeatMapInfo());

        [DataTestMethod]
        [DataRow(PlatformA, NativeA, true)]
        [DataRow(PlatformB, NativeA, false)]
        [DataRow(PlatformA, NativeB, false)]
        [DataRow(null, NativeA, false)]
        public async Task RecreatedCalculatorRequiresBothSavedOwnerIds(string? savedPlatform, string savedProvider, bool verified)
        {
            const Leaderboard board = Leaderboard.ScoreSaber;
            var source = CachedPool("-1", savedPlatform, savedProvider);
            var pool = Newtonsoft.Json.JsonConvert.DeserializeObject<PPPMapPool>(Newtonsoft.Json.JsonConvert.SerializeObject(source))!;
            var calculator = await Create(board, pool, NativeA, PlatformA);
            try
            {
                Assert.AreEqual(verified, calculator.HasScoreDataForPPGain(board, pool.Id));
                Assert.AreEqual(verified ? 250d : (double?)null, calculator.GetPersonalBest(board, pool.Id, OldMap));
                var (session, current) = calculator.GetCachedPlayers(board, pool.Id);
                Assert.AreEqual(verified ? 800d : (double?)null, session?.Pp);
                Assert.AreEqual(verified ? 900d : 0d, current.Pp);
                Assert.AreEqual(1, pool.LsLeaderboadInfo.Count);
                var savedAgain = calculator.GetSaveData()[board.ToString()].DctMapPool[pool.Id];
                Assert.AreEqual(PlatformA, savedAgain.ScoreSync.PlatformOwnerId);
                Assert.AreEqual(NativeA, savedAgain.ScoreSync.OwnerId);
            }
            finally { await calculator.ShutdownAsync(); }
        }

        [TestMethod]
        public async Task ChangingPlatformSeparatesNativeSessionEvenWhenProviderIdIsUnchanged()
        {
            const Leaderboard board = Leaderboard.ScoreSaber;
            const string poolId = "-1";
            var pool = CachedPool(poolId, PlatformA, NativeA);
            var calculator = await Create(board, pool, NativeA, PlatformA);
            try
            {
                var oldEvent = new PPPScoreSetData { userId = PlatformA, hash = OldMap, pp = 300 };
                calculator.RegisterExpectedScore(board, poolId, oldEvent);
                calculator.RequestFullScoreSync(board, poolId, FullScoreSyncReason.Manual);
                pool.ScoreSync.RetryAfterUtc = DateTime.UtcNow.AddMinutes(10);
                Assert.AreEqual(1, pool.ScoreSync.ExpectedScores.Count);

                calculator.AssignSettings(Active(board, NativeA, PlatformB));
                calculator.RegisterExpectedScore(board, poolId, oldEvent);
                Assert.IsFalse(await calculator.GetPlayerScores(board, poolId, 10, 100, expectedScore: oldEvent));
                Assert.IsNull(calculator.GetPersonalBest(board, poolId, OldMap));
                Assert.IsNull(calculator.GetCachedPlayers(board, poolId).Session);
                Assert.IsFalse(calculator.HasScoreDataForPPGain(board, poolId));
                Assert.IsFalse((await calculator.GetPlayerRankGain(board, poolId, 0)).HasGlobalRank);
                Assert.AreEqual(0, pool.LsPlayerRankings.Count);
                Assert.AreEqual(DateTime.MinValue, pool.PlayerRankingsFetchedAtUtc);
                Assert.AreEqual(DateTime.MinValue, pool.PlayerRankingsRetryAfterUtc);
                Assert.AreEqual(0, pool.ScoreSync.ExpectedScores.Count);
                Assert.AreEqual(DateTime.MinValue, pool.ScoreSync.RetryAfterUtc);
                Assert.AreEqual(0, calculator.GetPendingFullSyncs().Count);
                Assert.AreEqual(FullScoreSyncReason.MissingCache, calculator.GetRequiredFullSync(board, poolId));

                calculator.RequestFullScoreSync(board, poolId, FullScoreSyncReason.MissingCache);
                Assert.IsTrue(await calculator.SynchronizeScores(board, poolId, default));
                var (session, current) = calculator.GetCachedPlayers(board, poolId);
                Assert.AreEqual(450d, current.Pp);
                Assert.AreEqual(current.Pp, session.Pp);
                Assert.AreEqual(120d, calculator.GetPersonalBest(board, poolId, NewMap));
                Assert.IsNull(calculator.GetPersonalBest(board, poolId, OldMap));
            }
            finally { await calculator.ShutdownAsync(); }
        }

        [DataTestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public async Task OldFullSyncCannotCommitAfterAccountSwitch(bool pausedInScores)
        {
            const Leaderboard board = Leaderboard.ScoreSaber;
            const string poolId = "-1";
            var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            if (pausedInScores)
                ScoreApi.Scores = async id =>
                {
                    if (id == NativeA) { entered.TrySetResult(true); await release.Task; }
                    return Page(id == NativeA ? "OLD" : "NEW");
                };
            else
                ScoreApi.Profile = async id =>
                {
                    if (id.ToString() == NativeA) { entered.TrySetResult(true); await release.Task; }
                    return new ScoreSaberPlayer { pp = id.ToString() == NativeA ? 999 : 450, rank = 11 };
                };
            var pool = CachedPool(poolId, PlatformA, NativeA);
            var calculator = await Create(board, pool, NativeA, PlatformA);
            try
            {
                calculator.RequestFullScoreSync(board, poolId, FullScoreSyncReason.Manual);
                var fromA = calculator.SynchronizeScores(board, poolId, default);
                await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
                calculator.AssignSettings(Active(board, NativeB, PlatformB));
                calculator.RequestFullScoreSync(board, poolId, FullScoreSyncReason.Manual);
                release.TrySetResult(true);
                Assert.IsFalse(await fromA.WaitAsync(TimeSpan.FromSeconds(5)));
                Assert.IsNull(calculator.GetCachedPlayers(board, poolId).Session);
                Assert.IsNull(calculator.GetPersonalBest(board, poolId, OldMap));
                Assert.IsFalse(calculator.HasDataRefreshFailed(board, poolId));

                Assert.IsTrue(await calculator.SynchronizeScores(board, poolId, default));
                Assert.AreEqual(450d, calculator.GetCachedPlayers(board, poolId).Session.Pp);
                Assert.AreEqual(NativeB, pool.ScoreSync.OwnerId);
            }
            finally { release.TrySetResult(true); await calculator.ShutdownAsync(); }
        }

        [TestMethod]
        public async Task AccountChangeDropsBothInFlightAndQueuedPersonalProfileRequests()
        {
            const Leaderboard board = Leaderboard.ScoreSaber;
            const string poolId = "-1";
            int calls = 0;
            var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            ScoreApi.Profile = async _ =>
            {
                Interlocked.Increment(ref calls);
                entered.TrySetResult(true);
                await release.Task;
                return new ScoreSaberPlayer { pp = 500, rank = 11 };
            };
            var calculator = await Create(board, CachedPool(poolId, PlatformA, NativeA), NativeA, PlatformA);
            try
            {
                var request = calculator.UpdatePlayer(board, poolId, false);
                await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
                var queuedReset = calculator.UpdatePlayer(board, poolId, true);
                calculator.AssignSettings(Active(board, NativeB, PlatformB));
                release.TrySetResult(true);
                await Task.WhenAll(request, queuedReset).WaitAsync(TimeSpan.FromSeconds(5));
                Assert.AreEqual(1, calls);
                Assert.IsNull(calculator.GetCachedPlayers(board, poolId).Session);
                Assert.IsTrue(calculator.GetCachedPlayers(board, poolId).Current.IsErrorUser);
            }
            finally { release.TrySetResult(true); await calculator.ShutdownAsync(); }
        }

        [TestMethod]
        public async Task HitBloqReconnectSkipsUnusedPoolsAfterOwnerAssignmentAndRestore()
        {
            const Leaderboard board = Leaderboard.HitBloq;
            var pool = CachedPool("existing", PlatformA, HitBloqA);
            var calculator = await Create(board, pool, NativeA, PlatformA);
            try
            {
                Assert.IsFalse(calculator.RequiresScoreRefresh(board, "new"));
                CollectionAssert.AreEquivalent(new[] { "existing", "new" }, calculator.GetScoreRefreshPoolIds(board, "new"));
                calculator.AssignSettings(Active(board, NativeB, PlatformB));
                CollectionAssert.AreEqual(new[] { "existing" }, calculator.GetScoreRefreshPoolIds(board, "existing"));
                var unused = calculator.GetCalculator(board).GetMapPoolById("new");
                unused.ScoresRequireRefresh = true; // Old saves marked every pool on first assignment.
                foreach (string id in calculator.GetScoreRefreshPoolIds(board, "existing"))
                    calculator.RequestFullScoreSync(board, id, calculator.GetRequiredFullSync(board, id));
                Assert.AreEqual("existing", calculator.GetPendingFullSyncs().Single().PoolId);
                Assert.IsTrue(await calculator.SynchronizeScores(board, "existing", default));
                Assert.AreEqual(1, HitApi.ProfileIds.Count);
                Assert.AreEqual(1, HitApi.ScoreIds.Count);
                CollectionAssert.AreEqual(new[] { "existing" }, calculator.GetScoreRefreshPoolIds(board, "-1"));
            }
            finally { await calculator.ShutdownAsync(); }
        }

        [TestMethod]
        public async Task HitBloqReplacesSavedMappingInEveryPoolAndUsesProviderIdForPersonalRequests()
        {
            const Leaderboard board = Leaderboard.HitBloq;
            var pool = CachedPool("existing", PlatformA, HitBloqA);
            pool.CustomLeaderboardUserId = HitBloqA;
            var calculator = await Create(board, pool, NativeA, PlatformA);
            try
            {
                Assert.IsTrue(calculator.HasScoreDataForPPGain(board, pool.Id));
                calculator.AssignSettings(Active(board, NativeB, PlatformB));
                Assert.IsFalse(calculator.HasScoreDataForPPGain(board, pool.Id));
                Assert.IsNull(calculator.GetCachedPlayers(board, pool.Id).Session);
                calculator.RequestFullScoreSync(board, pool.Id, FullScoreSyncReason.MissingCache);
                Assert.IsTrue(await calculator.SynchronizeScores(board, pool.Id, default));
                CollectionAssert.AreEqual(new[] { PlatformA, PlatformB }, HitApi.LookupIds.ToArray());
                CollectionAssert.AreEqual(new[] { HitBloqB }, HitApi.ProfileIds.ToArray());
                CollectionAssert.AreEqual(new[] { HitBloqB }, HitApi.ScoreIds.ToArray());
                var saved = calculator.GetSaveData()[board.ToString()].DctMapPool;
                foreach (string id in new[] { "existing", "new" })
                {
                    Assert.AreEqual(HitBloqB, saved[id].CustomLeaderboardUserId);
                    Assert.AreEqual(HitBloqB, saved[id].ScoreSync.OwnerId);
                    Assert.AreEqual(PlatformB, saved[id].ScoreSync.PlatformOwnerId);
                }
                Assert.IsNull(calculator.GetPersonalBest(board, pool.Id, OldMap));
                Assert.AreEqual(120d, calculator.GetPersonalBest(board, pool.Id, NewMap));
                Assert.AreEqual(500d, calculator.GetCachedPlayers(board, pool.Id).Session.Pp);

                HitApi.Resolve = _ => Task.FromResult(new HitBloqUserId { id = 703 });
                calculator.AssignSettings(Active(board, NativeA, PlatformA));
                calculator.RequestFullScoreSync(board, pool.Id, FullScoreSyncReason.MissingCache);
                Assert.IsTrue(await calculator.SynchronizeScores(board, pool.Id, default));
                CollectionAssert.AreEqual(new[] { PlatformA, PlatformB, PlatformA }, HitApi.LookupIds.ToArray());
                Assert.AreEqual("703", HitApi.ProfileIds.Last());
                Assert.AreEqual("703", HitApi.ScoreIds.Last());
            }
            finally { await calculator.ShutdownAsync(); }
        }

        [TestMethod]
        public async Task ChangingHitBloqLinkForSamePlatformInvalidatesPreviousProviderSnapshot()
        {
            const Leaderboard board = Leaderboard.HitBloq;
            var pool = CachedPool("existing", PlatformA, HitBloqA);
            pool.CustomLeaderboardUserId = HitBloqA;
            HitApi.Resolve = _ => Task.FromResult(new HitBloqUserId { id = 702 });
            var calculator = await Create(board, pool, NativeA, PlatformA);
            try
            {
                Assert.IsFalse(calculator.HasScoreDataForPPGain(board, pool.Id));
                Assert.IsNull(calculator.GetCachedPlayers(board, pool.Id).Session);
                Assert.AreEqual(HitBloqB, pool.ScoreSync.OwnerId);
                Assert.AreEqual(PlatformA, pool.ScoreSync.PlatformOwnerId);
                Assert.AreEqual(FullScoreSyncReason.MissingCache, calculator.GetRequiredFullSync(board, pool.Id));
            }
            finally { await calculator.ShutdownAsync(); }
        }

        [DataTestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public async Task MissingHitBloqMappingNeverFallsBackToPlatformOrCachedProviderId(bool lookupFailed)
        {
            const Leaderboard board = Leaderboard.HitBloq;
            var pool = CachedPool("existing", PlatformA, HitBloqA);
            pool.CustomLeaderboardUserId = HitBloqA;
            HitApi.Resolve = _ => lookupFailed
                ? Task.FromException<HitBloqUserId>(new IOException("offline"))
                : Task.FromResult(new HitBloqUserId { id = 0 });
            var calculator = await Create(board, pool, NativeB, PlatformB);
            try
            {
                calculator.RequestFullScoreSync(board, pool.Id, FullScoreSyncReason.Manual);
                Assert.IsFalse(await calculator.SynchronizeScores(board, pool.Id, default));
                Assert.IsFalse(await calculator.GetPlayerScores(board, pool.Id, 10, 100));
                await calculator.UpdatePlayer(board, pool.Id, false);
                CollectionAssert.AreEqual(new[] { PlatformB }, HitApi.LookupIds.ToArray());
                Assert.AreEqual(0, HitApi.ProfileIds.Count);
                Assert.AreEqual(0, HitApi.ScoreIds.Count);
                Assert.AreEqual(string.Empty, pool.CustomLeaderboardUserId);
                Assert.IsNull(pool.ScoreSync.OwnerId);
                Assert.IsFalse(calculator.HasScoreDataForPPGain(board, pool.Id));
                Assert.IsNull(calculator.GetPersonalBest(board, pool.Id, OldMap));
                Assert.IsNull(calculator.GetCachedPlayers(board, pool.Id).Session);
                Assert.AreEqual(1, pool.LsLeaderboadInfo.Count);
            }
            finally { await calculator.ShutdownAsync(); }
        }

        [TestMethod]
        public async Task AccSaberOverallCategoryReadinessIsDiscardedWithItsOwner()
        {
            const Leaderboard board = Leaderboard.AccSaber;
            const string overall = "overall";
            var pool = CachedPool(overall, PlatformA, NativeA);
            var calculator = await CalculatorInstance.CreateAsyncMock<ScoreApi, MockBeatLeader, HitApi, TestAccSaber.RestoreApi>(
                Active(board, NativeA, PlatformA), new() { ["AccSaber"] = new() { DctMapPool = new() { [overall] = pool } } },
                _ => new PPPBeatMapInfo());
            try
            {
                TestAccSaber.RestoreApi.Latest.Scores = new() { new AccSaberScores
                    { songHash = "OLD", difficulty = "EXPERT_PLUS", ap = 250, categoryDisplayName = "Tech", timeSet = DateTime.UtcNow } };
                calculator.RequestFullScoreSync(board, overall, FullScoreSyncReason.Manual);
                Assert.IsTrue(await calculator.SynchronizeScores(board, overall, default));
                Assert.IsTrue(calculator.HasScoreDataForPPGain(board, overall));

                calculator.AssignSettings(Active(board, NativeB, PlatformB));
                Assert.IsFalse(calculator.HasScoreDataForPPGain(board, overall));
                Assert.AreEqual(FullScoreSyncReason.MissingCache, calculator.GetRequiredFullSync(board, overall));
                TestAccSaber.RestoreApi.Latest.Scores.Clear();
                calculator.RequestFullScoreSync(board, overall, FullScoreSyncReason.MissingCache);
                Assert.IsTrue(await calculator.SynchronizeScores(board, overall, default));
                Assert.IsTrue(calculator.HasScoreDataForPPGain(board, overall));
                Assert.AreEqual(100d, calculator.GetPlayerScorePPGain(board, overall, OldMap, 100).PpGainWeighted);
            }
            finally { await calculator.ShutdownAsync(); }
        }
    }
}
