using PPPredictor.Core;
using PPPredictor.Core.DataType;
using PPPredictor.Core.DataType.Curve;
using PPPredictor.Core.DataType.LeaderBoard;
using PPPredictor.Core.DataType.MapPool;
using PPPredictor.Core.DataType.Score;
using PPPredictor.Core.Interface;
using PPPredictor.Core.UnitTest.MockService;
using static PPPredictor.Core.DataType.Enums;
using static PPPredictor.Core.DataType.LeaderBoard.ScoreSaberDataTypes;
using static PPPredictor.Core.DataType.LeaderBoard.BeatLeaderDataTypes;

namespace UnitTests.Data
{
    [TestClass]
    [DoNotParallelize]
    public class TestFullScoreSync
    {
        internal sealed class Api : MockScoreSaberApi, IScoresaberAPI
        {
            internal static Func<int, Task<ScoreSaberPlayerScoreList>> Fetch = page => Task.FromResult(Page(page));
            internal static bool FailProfile;
            internal static int Calls;
            internal static int? LastLimit;
            Task<ScoreSaberPlayerScoreList> IScoresaberAPI.GetPlayerScores(string id, int? limit, int? page)
            { Interlocked.Increment(ref Calls); LastLimit = limit; return Fetch(page ?? 1); }
            Task<ScoreSaberPlayer> IScoresaberAPI.GetPlayer(long id) => FailProfile
                ? throw new IOException("profile offline") : Task.FromResult(new ScoreSaberPlayer { pp = 500, rank = 10 });
        }

        internal sealed class BeatApi : MockBeatLeader, IBeatLeaderAPI
        {
            internal static readonly TaskCompletionSource<bool> Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Task<BeatLeaderPlayer> IBeatLeaderAPI.GetPlayer(long id, long context) => Task.FromResult(new BeatLeaderPlayer { pp = 0 });
            Task<BeatLeaderPlayerScoreList> IBeatLeaderAPI.GetPlayerScores(string id, string sort, string order, int page, int count, long context, long? eventId)
            {
                Entered.TrySetResult(true);
                return Task.FromResult(new BeatLeaderPlayerScoreList
                    { metadata = new BeatLeaderPlayerScoreListMetaData { page = page, itemsPerPage = count, total = 0 } });
            }
        }

        [TestInitialize]
        public void Initialize() { Api.Calls = 0; Api.LastLimit = null; Api.FailProfile = false; Api.Fetch = page => Task.FromResult(Page(page)); }

        private static ScoreSaberPlayerScoreList Page(int page) => new()
        {
            metadata = new ScoreSaberScoreListMetadata { page = page, itemsPerPage = 1, total = 2 },
            playerScores = new()
            {
                new ScoreSaberPlayerScore
                {
                    score = new ScoreSaberScore { pp = page == 1 ? 100 : 150, timeSet = new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero) },
                    leaderboard = new ScoreSaberLeaderboardInfo { songHash = page == 1 ? "OLD" : "NEW",
                        difficulty = new ScoreSaberDifficulty { gameMode = "SoloStandard", difficulty = 9 } }
                }
            }
        };

        private static PPPMapPool Pool()
        {
            var pool = new PPPMapPool { AccumulationConstant = 0.965f,
                CurrentPlayer = new PPPPlayer { Pp = 999 }, SessionPlayer = new PPPPlayer { Pp = 800 },
                DtLastScoreSet = DateTimeOffset.UtcNow.AddDays(1) };
            pool.CurveInfo = new CurveInfo(CurveType.ScoreSaber);
            pool.LsScores.AddRange(new[] { new ShortScore("OLD_SOLOSTANDARD_9", 200), new ShortScore("DELETED_SOLOSTANDARD_9", 300) });
            pool.ScoreSync.HasCompleteScores = true;
            pool.ScoreSync.OwnerId = "123";
            pool.ScoreSync.PlatformOwnerId = "123";
            pool.ScoreSync.LastFullSyncUtc = DateTime.UtcNow.AddDays(-8);
            return pool;
        }

        private static Task<CalculatorInstance> Create(PPPMapPool pool, bool beatLeader = false) =>
            CalculatorInstance.CreateAsyncMock<Api, BeatApi, MockHitBloq, MockAccSaber>(
                new Settings(true, beatLeader, false, false, "123", PPGainCalculationType.Weighted,
                    MapPoolSorting.Alphabetical, "", -7, DateTime.Now.AddHours(-1), 12),
                new() { ["ScoreSaber"] = new LeaderboardData { DctMapPool = new() { [pool.Id] = pool } } }, _ => new PPPBeatMapInfo());

        [TestMethod]
        public async Task ScoreSaberFullSyncUsesHundredItemPagesAndStopsOnPartialLastPage()
        {
            var pool = Pool();
            var calculator = await Create(pool);
            var progress = new List<(int Loaded, int Total)>();
            Api.Fetch = page => Task.FromResult(new ScoreSaberPlayerScoreList
            {
                metadata = new ScoreSaberScoreListMetadata { page = page, itemsPerPage = 100, total = 201 },
                playerScores = Enumerable.Range((page - 1) * 100, Math.Min(100, 201 - (page - 1) * 100))
                    .Select(index => new ScoreSaberPlayerScore
                    {
                        score = new ScoreSaberScore { pp = 100, timeSet = DateTimeOffset.UtcNow.AddDays(-index) },
                        leaderboard = new ScoreSaberLeaderboardInfo { songHash = "MAP" + index,
                            difficulty = new ScoreSaberDifficulty { gameMode = "SoloStandard", difficulty = 9 } }
                    }).ToList()
            });
            try
            {
                calculator.RequestFullScoreSync(Leaderboard.ScoreSaber, "-1", FullScoreSyncReason.Overdue);
                Assert.IsTrue(await calculator.SynchronizeScores(Leaderboard.ScoreSaber, "-1", default,
                    (loaded, total) => progress.Add((loaded, total))));
                Assert.AreEqual(100, Api.LastLimit);
                Assert.AreEqual(3, Api.Calls);
                Assert.AreEqual(201, pool.LsScores.Count);
                CollectionAssert.AreEqual(new[] { (100, 201), (200, 201), (201, 201) }, progress.ToArray());
                Assert.AreEqual(FullScoreSyncReason.None, pool.ScoreSync.PendingReason);
            }
            finally { await calculator.ShutdownAsync(); }
        }

        [TestMethod]
        public async Task FullSyncReplacesSnapshotAndDuplicateRequestsDoNotReloadIt()
        {
            var pool = Pool();
            var calculator = await Create(pool);
            try
            {
                calculator.RequestFullScoreSync(Leaderboard.ScoreSaber, "-1", FullScoreSyncReason.Manual);
                var first = calculator.SynchronizeScores(Leaderboard.ScoreSaber, "-1", default);
                var duplicate = calculator.SynchronizeScores(Leaderboard.ScoreSaber, "-1", default);
                Assert.IsTrue(await first);
                Assert.IsFalse(await duplicate);
                Assert.AreEqual(2, Api.Calls);
                Assert.AreEqual(2, pool.LsScores.Count);
                Assert.AreEqual(100, pool.LsScores.Single(x => x.Searchstring == "OLD_SOLOSTANDARD_9").Pp);
                Assert.IsFalse(pool.LsScores.Any(x => x.Searchstring == "DELETED_SOLOSTANDARD_9"));
                Assert.AreEqual(500, pool.CurrentPlayer.Pp);
                Assert.AreEqual(800, pool.SessionPlayer.Pp);
                Assert.AreEqual(2020, pool.DtLastScoreSet.Year);
                Assert.IsTrue(pool.ScoreSync.LastFullSyncUtc > DateTime.UtcNow.AddMinutes(-1));
                Assert.AreEqual(FullScoreSyncReason.None, pool.ScoreSync.PendingReason);
            }
            finally { await calculator.ShutdownAsync(); }
        }

        [DataTestMethod]
        [DataRow(true)]
        [DataRow(false)]
        public async Task ProfileOrNextPageFailurePreservesOldCacheAndSetsRetry(bool profileFailure)
        {
            var pool = Pool();
            var calculator = await Create(pool);
            try
            {
                var original = pool.LsScores;
                var profile = pool.CurrentPlayer;
                var previousFull = pool.ScoreSync.LastFullSyncUtc;
                var pending = new PPPScoreSetData { hash = "DELETED_SOLOSTANDARD_9", RegisteredAtUtc = DateTime.UtcNow.AddMinutes(-16) };
                pool.ScoreSync.ExpectedScores.Add(pending.hash, pending);
                Api.FailProfile = profileFailure;
                Api.Fetch = page => page == 1 ? Task.FromResult(Page(1)) : throw new IOException("scores offline");
                calculator.RequestFullScoreSync(Leaderboard.ScoreSaber, "-1", FullScoreSyncReason.Manual);
                Assert.IsFalse(await calculator.SynchronizeScores(Leaderboard.ScoreSaber, "-1", default));
                Assert.AreSame(original, pool.LsScores);
                Assert.AreSame(profile, pool.CurrentPlayer);
                Assert.AreSame(pending, pool.ScoreSync.ExpectedScores[pending.hash]);
                Assert.AreEqual(previousFull, pool.ScoreSync.LastFullSyncUtc);
                Assert.IsTrue(pool.ScoreSync.RetryAfterUtc > DateTime.UtcNow.AddMinutes(14));
                int calls = Api.Calls;
                Assert.IsFalse(await calculator.SynchronizeScores(Leaderboard.ScoreSaber, "-1", default));
                Assert.AreEqual(calls, Api.Calls);
                pool.ScoreSync.RetryAfterUtc = DateTime.UtcNow.AddSeconds(-1);
                Api.FailProfile = false;
                Api.Fetch = page => Task.FromResult(Page(page));
                Assert.IsTrue(await calculator.SynchronizeScores(Leaderboard.ScoreSaber, "-1", default));
                Assert.AreEqual(0, pool.ScoreSync.ExpectedScores.Count);
            }
            finally { await calculator.ShutdownAsync(); }
        }

        [TestMethod]
        public async Task GameplayCancellationKeepsRequestWithoutApplyingPartialDataOrBackoff()
        {
            var pool = Pool();
            var calculator = await Create(pool);
            using var gameplay = new CancellationTokenSource();
            var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            Api.Fetch = async page =>
            {
                if (page == 1) return Page(page);
                entered.TrySetResult(true);
                await Task.Delay(Timeout.Infinite, NetworkUtil.RequestCancellation);
                return Page(page);
            };
            try
            {
                var original = pool.LsScores;
                calculator.RequestFullScoreSync(Leaderboard.ScoreSaber, "-1", FullScoreSyncReason.Manual);
                var sync = calculator.SynchronizeScores(Leaderboard.ScoreSaber, "-1", gameplay.Token);
                await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
                gameplay.Cancel();
                bool canceled = false;
                try { await sync.WaitAsync(TimeSpan.FromSeconds(5)); }
                catch (OperationCanceledException) { canceled = true; }
                Assert.IsTrue(canceled);
                Assert.AreSame(original, pool.LsScores);
                Assert.AreEqual(999, pool.CurrentPlayer.Pp);
                Assert.AreEqual(DateTime.MinValue, pool.ScoreSync.RetryAfterUtc);
                Assert.AreEqual(FullScoreSyncReason.Manual, pool.ScoreSync.PendingReason);
                Api.Fetch = page => Task.FromResult(Page(page));
                Assert.IsTrue(await calculator.SynchronizeScores(Leaderboard.ScoreSaber, "-1", default));
            }
            finally { await calculator.ShutdownAsync(); }
        }

        [TestMethod]
        public async Task DifferentLeaderboardsShareOneFullSyncQueue()
        {
            var pool = Pool();
            var calculator = await Create(pool, true);
            var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            Api.Fetch = async page => { if (page == 1) { entered.TrySetResult(true); await release.Task; } return Page(page); };
            try
            {
                calculator.RequestFullScoreSync(Leaderboard.ScoreSaber, "-1", FullScoreSyncReason.Manual);
                calculator.RequestFullScoreSync(Leaderboard.BeatLeader, "-1", FullScoreSyncReason.Manual);
                var first = calculator.SynchronizeScores(Leaderboard.ScoreSaber, "-1", default);
                await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
                var second = calculator.SynchronizeScores(Leaderboard.BeatLeader, "-1", default);
                await Task.Delay(50);
                Assert.IsFalse(BeatApi.Entered.Task.IsCompleted);
                release.TrySetResult(true);
                Assert.IsTrue(await first);
                Assert.IsTrue(await second);
                Assert.IsTrue(BeatApi.Entered.Task.IsCompleted);
            }
            finally { release.TrySetResult(true); await calculator.ShutdownAsync(); }
        }

        [DataTestMethod]
        [DataRow(270)]
        [DataRow(0)]
        public async Task FullSyncConfirmsSameScoreWithChangedPp(int serverPp)
        {
            const string key = "OLD_SOLOSTANDARD_9";
            var pool = Pool();
            var calculator = await Create(pool);
            try
            {
                calculator.RegisterExpectedScore(Leaderboard.ScoreSaber, "-1",
                    new PPPScoreSetData { hash = key, scoreId = 1234, score = 1000, pp = 300 });
                Api.Fetch = page =>
                {
                    var response = Page(page);
                    if (page == 1)
                        response.playerScores[0].score = new ScoreSaberScore { id = 1234, baseScore = 1000, pp = serverPp };
                    return Task.FromResult(response);
                };

                calculator.RequestFullScoreSync(Leaderboard.ScoreSaber, "-1", FullScoreSyncReason.Manual);
                Assert.IsTrue(await calculator.SynchronizeScores(Leaderboard.ScoreSaber, "-1", default));
                Assert.AreEqual(2, Api.Calls);
                Assert.AreEqual(0, pool.ScoreSync.ExpectedScores.Count);
                Assert.AreEqual(serverPp > 0 ? (double?)serverPp : null, pool.LsScores.SingleOrDefault(x => x.Searchstring == key)?.Pp);
            }
            finally { await calculator.ShutdownAsync(); }
        }

        [DataTestMethod]
        [DataRow("DELETED_SOLOSTANDARD_9")]
        [DataRow("OLD_SOLOSTANDARD_9")]
        public async Task ExpiredExpectationSurvivesSaveAndFullSyncAppliesProviderSnapshot(string key)
        {
            var pool = Pool();
            var previous = await Create(pool);
            PPPMapPool restored;
            var registeredAt = DateTime.UtcNow.AddMinutes(-16);
            try
            {
                pool.ScoreSync.ExpectedScores[key] = new PPPScoreSetData { hash = key, pp = 300, RegisteredAtUtc = registeredAt };
                restored = previous.GetSaveData()["ScoreSaber"].DctMapPool["-1"];
            }
            finally { await previous.ShutdownAsync(); }

            var calculator = await Create(restored);
            try
            {
                Assert.AreEqual(registeredAt, restored.ScoreSync.ExpectedScores[key].RegisteredAtUtc);
                Assert.AreEqual((Leaderboard.ScoreSaber, "-1", FullScoreSyncReason.ScoreSubmitted), calculator.GetPendingFullSyncs().Single());
                Assert.IsTrue(await calculator.SynchronizeScores(Leaderboard.ScoreSaber, "-1", default));
                Assert.AreEqual(2, Api.Calls);
                Assert.AreEqual(0, restored.ScoreSync.ExpectedScores.Count);
                Assert.AreEqual(FullScoreSyncReason.None, restored.ScoreSync.PendingReason);
                Assert.AreEqual(100d, restored.LsScores.Single(x => x.Searchstring == "OLD_SOLOSTANDARD_9").Pp);
                Assert.IsFalse(restored.LsScores.Any(x => x.Searchstring == "DELETED_SOLOSTANDARD_9"));
            }
            finally { await calculator.ShutdownAsync(); }
        }

        [DataTestMethod]
        [DataRow("short", true)]
        [DataRow("duplicate", true)]
        [DataRow("short", false)]
        [DataRow("duplicate", false)]
        [DataRow("total", false)]
        [DataRow("size", false)]
        public async Task InvalidPaginatedSnapshotPreservesCacheAndExpectations(string defect, bool hasExpectation)
        {
            var pool = Pool();
            var calculator = await Create(pool);
            try
            {
                const string key = "DELETED_SOLOSTANDARD_9";
                if (hasExpectation)
                    pool.ScoreSync.ExpectedScores[key] = new PPPScoreSetData { hash = key, RegisteredAtUtc = DateTime.UtcNow.AddMinutes(-16) };
                var original = pool.LsScores;
                var lastFullSync = pool.ScoreSync.LastFullSyncUtc;
                Api.Fetch = page =>
                {
                    var response = Page(defect == "duplicate" ? 1 : page);
                    response.metadata.page = page;
                    if (defect == "short") response.metadata.itemsPerPage = 2;
                    if (defect == "total" && page > 1) response.metadata.total = 3;
                    if (defect == "size")
                    {
                        response.metadata.total = 3;
                        if (page > 1) response.metadata.itemsPerPage = 2;
                    }
                    return Task.FromResult(response);
                };

                calculator.RequestFullScoreSync(Leaderboard.ScoreSaber, "-1", FullScoreSyncReason.Manual);
                Assert.IsFalse(await calculator.SynchronizeScores(Leaderboard.ScoreSaber, "-1", default));
                Assert.AreSame(original, pool.LsScores);
                Assert.AreEqual(hasExpectation, pool.ScoreSync.ExpectedScores.ContainsKey(key));
                Assert.AreEqual(lastFullSync, pool.ScoreSync.LastFullSyncUtc);
                Assert.AreEqual(999, pool.CurrentPlayer.Pp);
            }
            finally { await calculator.ShutdownAsync(); }
        }

        [TestMethod]
        public async Task NewExpectationIsNotRetiredByAnInFlightFullSyncForExpiredScore()
        {
            const string key = "OLD_SOLOSTANDARD_9";
            var pool = Pool();
            var calculator = await Create(pool);
            try
            {
                pool.ScoreSync.ExpectedScores[key] = new PPPScoreSetData { hash = key, pp = 300, RegisteredAtUtc = DateTime.UtcNow.AddMinutes(-16) };
                Api.Fetch = page =>
                {
                    var response = Page(page);
                    if (Api.Calls == 2)
                        calculator.RegisterExpectedScore(Leaderboard.ScoreSaber, "-1", new PPPScoreSetData { hash = key, scoreId = 1234, pp = 290 });
                    if (Api.Calls == 3)
                    {
                        Assert.AreEqual(200d, pool.LsScores.Single(x => x.Searchstring == key).Pp);
                        Assert.AreEqual(1234L, pool.ScoreSync.ExpectedScores[key].scoreId);
                        response.playerScores[0].score = new ScoreSaberScore { id = 1234, pp = 290 };
                    }
                    return Task.FromResult(response);
                };

                calculator.RequestFullScoreSync(Leaderboard.ScoreSaber, "-1", FullScoreSyncReason.Manual);
                Assert.IsTrue(await calculator.SynchronizeScores(Leaderboard.ScoreSaber, "-1", default));
                Assert.AreEqual(4, Api.Calls);
                Assert.AreEqual(290d, pool.LsScores.Single(x => x.Searchstring == key).Pp);
                Assert.AreEqual(0, pool.ScoreSync.ExpectedScores.Count);
            }
            finally { await calculator.ShutdownAsync(); }
        }

        [TestMethod]
        public async Task RecreatedCalculatorRetainsPendingScoreAndDoesNotApplyUnconfirmedSnapshot()
        {
            var pool = Pool();
            var previous = await Create(pool);
            PPPMapPool restored;
            try
            {
                const string key = "OLD_SOLOSTANDARD_9";
                pool.ScoreSync.ExpectedScores[key] = new PPPScoreSetData { hash = key, pp = 250 };
                previous.RequestFullScoreSync(Leaderboard.ScoreSaber, "-1", FullScoreSyncReason.Manual);
                restored = previous.GetSaveData()["ScoreSaber"].DctMapPool["-1"];
                Assert.AreNotSame(pool.ScoreSync.ExpectedScores, restored.ScoreSync.ExpectedScores);
                Assert.AreEqual(250d, restored.ScoreSync.ExpectedScores["old_solostandard_9"].pp);
            }
            finally { await previous.ShutdownAsync(); }

            var calculator = await Create(restored);
            try
            {
                Assert.IsTrue(restored.ScoreSync.ExpectedScores["OLD_SOLOSTANDARD_9"].RegisteredAtUtc > DateTime.UtcNow.AddMinutes(-1));
                Api.Fetch = page =>
                {
                    Assert.AreEqual(999, restored.CurrentPlayer.Pp, "Profile must not be committed before score confirmation.");
                    Assert.AreEqual(200, restored.LsScores.Single(x => x.Searchstring == "OLD_SOLOSTANDARD_9").Pp);
                    var response = Page(page);
                    if (Api.Calls >= 3 && page == 1) response.playerScores[0].score.pp = 250;
                    return Task.FromResult(response);
                };
                Assert.IsTrue(await calculator.SynchronizeScores(Leaderboard.ScoreSaber, "-1", default));
                Assert.AreEqual(4, Api.Calls, "The first full response does not confirm the expected PP, so it must be retried.");
                Assert.AreEqual(0, restored.ScoreSync.ExpectedScores.Count);
                Assert.AreEqual(250, restored.LsScores.Single(x => x.Searchstring == "OLD_SOLOSTANDARD_9").Pp);
                Assert.AreEqual(500, restored.CurrentPlayer.Pp);
            }
            finally { await calculator.ShutdownAsync(); }
        }
    }
}
