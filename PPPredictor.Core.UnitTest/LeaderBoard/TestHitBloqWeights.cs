using PPPredictor.Core;
using PPPredictor.Core.DataType;
using PPPredictor.Core.DataType.Curve;
using PPPredictor.Core.DataType.LeaderBoard;
using PPPredictor.Core.DataType.MapPool;
using PPPredictor.Core.DataType.Score;
using PPPredictor.Core.Interface;
using PPPredictor.Core.UnitTest.MockService;
using static PPPredictor.Core.DataType.Enums;
using static PPPredictor.Core.DataType.LeaderBoard.HitBloqDataTypes;

namespace UnitTests.LeaderBoard
{
    [TestClass]
    [DoNotParallelize]
    public class TestHitBloqWeights
    {
        private const Leaderboard Board = Leaderboard.HitBloq;
        private const string PoolId = "test";
        private const string LowScore = "LOW_SOLOSTANDARD_9";
        private const string NewScore = "NEW_SOLOSTANDARD_9";

        internal sealed class Api : MockHitBloq, IHitBloqAPI
        {
            internal static Func<Task<HitBloqMapPoolDetails>> Details = null!;
            internal static string Scores = "[]";
            Task<HitBloqUser> IHitBloqAPI.GetHitBloqUserByPool(long id, string poolId) =>
                Task.FromResult(new HitBloqUser { cr = 200, rank = 10 });
            Task<List<HitBloqScores>> IHitBloqAPI.GetAllScores(string id, string poolId) =>
                Task.FromResult(Newtonsoft.Json.JsonConvert.DeserializeObject<List<HitBloqScores>>(Scores)!);
            Task<List<HitBloqScores>> IHitBloqAPI.GetRecentScores(string id, string poolId, int page) =>
                Task.FromResult(Newtonsoft.Json.JsonConvert.DeserializeObject<List<HitBloqScores>>(page == 0 ? Scores : "[]")!);
            Task<List<HitBloqMapPool>> IHitBloqAPI.GetHitBloqMapPools() => Task.FromResult(new List<HitBloqMapPool>());
            Task<HitBloqUserId> IHitBloqAPI.GetHitBloqUserIdByUserId(string id) => Task.FromResult(new HitBloqUserId { id = 701 });
            Task<HitBloqMapPoolDetails> IHitBloqAPI.GetHitBloqMapPoolDetails(string poolId, int page) => Details();
        }

        private static PPPMapPool Pool(float decay) => new()
        {
            Id = PoolId,
            AccumulationConstant = decay,
            LsScores = new() { new ShortScore("TOP_SOLOSTANDARD_9", 100), new ShortScore(LowScore, 80) },
            CurrentPlayer = new PPPPlayer { Pp = 500 },
            SessionPlayer = new PPPPlayer { Pp = 450 },
            ScoreSync = new ScoreSyncState { PlatformOwnerId = "123", OwnerId = "701", HasCompleteScores = true }
        };

        private static Task<CalculatorInstance> Create(PPPMapPool pool) =>
            CalculatorInstance.CreateAsyncMock<MockScoreSaberApi, MockBeatLeader, Api, MockAccSaber>(
                new Settings(false, false, true, false, "123", PPGainCalculationType.Weighted,
                    MapPoolSorting.Alphabetical, "", -7, DateTime.Now.AddHours(-1), 12),
                new() { ["HitBloq"] = new LeaderboardData { DctMapPool = new() { [pool.Id] = pool } } }, _ => new PPPBeatMapInfo());

        [DataTestMethod]
        [DataRow("""[{"song_id":"LOW_ep_s","time":123}]""")]
        [DataRow("""[{"song_id":"LOW_ep_s","cr_received":null}]""")]
        [DataRow("""[{"song_id":"broken","cr_received":20}]""")]
        [DataRow("""[{"cr_received":20}]""")]
        public async Task InvalidHitBloqRowPreservesHistoryAndPendingScore(string json)
        {
            var pool = Pool(0.95f);
            var calculator = await Create(pool);
            try
            {
                Api.Scores = json;
                var snapshot = pool.LsScores;
                calculator.RegisterExpectedScore(Board, PoolId, new PPPScoreSetData { hash = LowScore });
                Assert.IsFalse(await calculator.GetPlayerScores(Board, PoolId, 10, 10, allowFullRefresh: false));
                Assert.AreSame(snapshot, pool.LsScores);
                calculator.RequestFullScoreSync(Board, PoolId, FullScoreSyncReason.Manual);
                Assert.IsFalse(await calculator.SynchronizeScores(Board, PoolId, default));
                Assert.AreSame(snapshot, pool.LsScores);
                Assert.AreEqual(80d, calculator.GetPersonalBest(Board, PoolId, LowScore));
                Assert.IsTrue(pool.ScoreSync.ExpectedScores.ContainsKey(LowScore));
                Assert.AreEqual(500d, pool.CurrentPlayer.Pp);

                Api.Scores = """[{"song_id":"LOW_ep_s","cr_received":0}]""";
                pool.ScoreSync.RetryAfterUtc = DateTime.MinValue;
                Assert.IsTrue(await calculator.SynchronizeScores(Board, PoolId, default));
                Assert.IsNull(calculator.GetPersonalBest(Board, PoolId, LowScore));
                Assert.AreEqual(0, pool.ScoreSync.ExpectedScores.Count);
            }
            finally { await calculator.ShutdownAsync(); }
        }

        [DataTestMethod]
        [DataRow(0.90f, 0.95f)]
        [DataRow(0.95f, 0.90f)]
        public async Task DecayRefreshRebuildsBothCachedWeightsAndScorePrefixes(float previousDecay, float newDecay)
        {
            var pool = Pool(previousDecay);
            var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var response = new TaskCompletionSource<HitBloqMapPoolDetails>(TaskCreationOptions.RunContinuationsAsynchronously);
            Api.Details = () => { entered.TrySetResult(true); return response.Task; };
            var calculator = await Create(pool);
            var update = calculator.UpdateMapPoolDetails(Board, PoolId);
            try
            {
                await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
                double expectedOldGain = 60 * Math.Pow(previousDecay, 2);
                Assert.AreEqual(expectedOldGain, calculator.GetPlayerScorePPGain(Board, PoolId, NewScore, 60).PpGainWeighted, 1e-9);
                Assert.IsTrue(pool.DctWeightLookup.ContainsKey(3));

                response.SetResult(new HitBloqMapPoolDetails { accumulation_constant = newDecay });
                await update.WaitAsync(TimeSpan.FromSeconds(5));

                Assert.AreEqual(100 + 80 * (double)newDecay, pool.LsScores.Last().WeightedSum, 1e-9);
                Assert.IsFalse(pool.DctWeightLookup.ContainsKey(3));
                double expectedGain = 60 * Math.Pow(newDecay, 2);
                var gain = calculator.GetPlayerScorePPGain(Board, PoolId, NewScore, 60);
                Assert.AreEqual(expectedGain, gain.PpGainWeighted, 1e-9);
                Assert.AreEqual(500 + expectedGain, gain.PpTotal, 1e-9);
                Assert.AreEqual(10 + 20 * (double)newDecay,
                    calculator.GetPlayerScorePPGain(Board, PoolId, LowScore, 110).PpGainWeighted, 1e-9);
                Assert.AreEqual(80d, calculator.GetPersonalBest(Board, PoolId, LowScore));
                Assert.AreEqual(450d, calculator.GetCachedPlayers(Board, PoolId).Session.Pp);
                Assert.AreEqual(FullScoreSyncReason.None, calculator.GetRequiredFullSync(Board, PoolId));
            }
            finally
            {
                response.TrySetResult(new HitBloqMapPoolDetails { accumulation_constant = newDecay });
                await calculator.ShutdownAsync();
            }
        }

        [TestMethod]
        public async Task UnchangedDecayKeepsExistingWeightsAndScorePrefixes()
        {
            const float decay = 0.95f;
            var pool = Pool(decay);
            Api.Details = () => Task.FromResult(new HitBloqMapPoolDetails { accumulation_constant = decay });
            var calculator = await Create(pool);
            try
            {
                calculator.GetPlayerScorePPGain(Board, PoolId, NewScore, 60);
                var scores = pool.LsScores;
                double thirdWeight = pool.DctWeightLookup[3];

                await calculator.UpdateMapPoolDetails(Board, PoolId);

                Assert.AreSame(scores, pool.LsScores);
                Assert.AreEqual(thirdWeight, pool.DctWeightLookup[3]);
            }
            finally { await calculator.ShutdownAsync(); }
        }

        private static HitBloqCrCurve Linear(double factor) => new()
        {
            type = "linear", points = new() { new[] { 0d, 0d }, new[] { 1d, factor } }
        };

        [TestMethod]
        public async Task ChangedCurveBlocksOldPersonalDataUntilFullSyncEvenAfterRestart()
        {
            var pool = Pool(0.95f);
            pool.Curve = new CustomPPPCurve(Linear(0.5));
            var map = new PPPBeatMapInfo(new PPPBeatMapInfo(), new PPPStarRating(5));
            var calculator = await Create(pool);
            try
            {
                Assert.AreEqual(100d, calculator.CalculateRawPPForPrediction(Board, PoolId, map, 80, false, false));
                Api.Details = () => Task.FromResult(new HitBloqMapPoolDetails { accumulation_constant = 0.95f, cr_curve = Linear(1) });
                await calculator.UpdateMapPoolDetails(Board, PoolId);
                Assert.AreEqual(200d, calculator.CalculateRawPPForPrediction(Board, PoolId, map, 80, false, false));
                Assert.AreEqual(FullScoreSyncReason.RatingChanged, calculator.GetRequiredFullSync(Board, PoolId));
                Assert.AreEqual(FullScoreSyncReason.RatingChanged, calculator.GetPendingFullSyncs().Single().Reason);
                Assert.IsFalse(calculator.GetPlayerScorePPGain(Board, PoolId, "TOP_SOLOSTANDARD_9", 200).HasGain);
                Assert.IsNull(calculator.GetPersonalBest(Board, PoolId, "TOP_SOLOSTANDARD_9"));
                Api.Scores = """[{"song_id":"TOP_ep_s"}]""";
                Assert.IsFalse(await calculator.SynchronizeScores(Board, PoolId, default));
                pool = calculator.GetSaveData()[Board.ToString()].DctMapPool[PoolId];
                Assert.AreEqual(2, pool.LsScores.Count);
            }
            finally { await calculator.ShutdownAsync(); }

            calculator = await Create(pool);
            try
            {
                Assert.IsFalse(calculator.HasScoreDataForPPGain(Board, PoolId));
                Assert.IsNull(calculator.GetPersonalBest(Board, PoolId, "TOP_SOLOSTANDARD_9"));
                pool.ScoreSync.RetryAfterUtc = DateTime.MinValue;
                Api.Scores = """[{"song_id":"TOP_ep_s","cr_received":200}]""";
                Assert.IsTrue(await calculator.SynchronizeScores(Board, PoolId, default));
                Assert.AreEqual(200d, calculator.GetPersonalBest(Board, PoolId, "TOP_SOLOSTANDARD_9"));
                var gain = calculator.GetPlayerScorePPGain(Board, PoolId, "TOP_SOLOSTANDARD_9", 200);
                Assert.AreEqual(PPGainStatus.Available, gain.Status);
                Assert.AreEqual(0d, gain.PpGainWeighted);
                Assert.AreEqual(0, calculator.GetPendingFullSyncs().Count);
            }
            finally { await calculator.ShutdownAsync(); }
        }

        [DataTestMethod]
        [DataRow(true)]
        [DataRow(false)]
        public async Task EquivalentCurveAfterRestoreAllowsDecayOnlyRefresh(bool linear)
        {
            var pool = Pool(0.90f);
            pool.CurveInfo = new CustomPPPCurve(linear ? Linear(1) : new HitBloqCrCurve { type = "basic" }).ToCurveInfo();
            var calculator = await Create(pool);
            try
            {
                var same = linear ? Linear(1) : new HitBloqCrCurve { type = "basic", baseline = 0.78, cutoff = 0.5, exponential = 2.5 };
                Api.Details = () => Task.FromResult(new HitBloqMapPoolDetails { accumulation_constant = 0.95f, cr_curve = same });
                await calculator.UpdateMapPoolDetails(Board, PoolId);
                Assert.AreEqual(54.15, calculator.GetPlayerScorePPGain(Board, PoolId, NewScore, 60).PpGainWeighted, 0.00001);
                Assert.AreEqual(0, calculator.GetPendingFullSyncs().Count);
                pool.DtUtcLastRefresh = DateTime.MinValue;
                Api.Details = () => Task.FromResult(new HitBloqMapPoolDetails { accumulation_constant = 0.90f,
                    cr_curve = new HitBloqCrCurve { type = "basic", baseline = 0.8 } });
                await calculator.UpdateMapPoolDetails(Board, PoolId);
                Assert.IsFalse(calculator.HasScoreDataForPPGain(Board, PoolId));
            }
            finally { await calculator.ShutdownAsync(); }
        }

        [TestMethod]
        public async Task EmptyLinearCurveCannotBecomeANumericPredictionOrDelayRecovery()
        {
            var pool = Pool(0.90f);
            pool.CurveInfo = new CurveInfo(CurveType.Linear, new(), 50);
            pool.DtUtcLastRefresh = DateTime.UtcNow;
            var calculator = await Create(pool);
            var map = new PPPBeatMapInfo(new PPPBeatMapInfo(), new PPPStarRating(5));
            try
            {
                Assert.IsNull(calculator.CalculateRawPPForPrediction(Board, PoolId, map, 95, false, false));
                Api.Details = () => Task.FromResult(new HitBloqMapPoolDetails { accumulation_constant = 0.95f,
                    cr_curve = new HitBloqCrCurve { type = "linear", points = new() } });
                await Assert.ThrowsExceptionAsync<InvalidOperationException>(() => calculator.UpdateMapPoolDetails(Board, PoolId));
                Assert.AreEqual(0.90f, pool.AccumulationConstant);
                Assert.IsNull(calculator.CalculateRawPPForPrediction(Board, PoolId, map, 95, false, false));
                Api.Details = () => Task.FromResult(new HitBloqMapPoolDetails { accumulation_constant = 0.95f, cr_curve = Linear(1) });
                await calculator.UpdateMapPoolDetails(Board, PoolId);
                Assert.AreEqual(237.5d, calculator.CalculateRawPPForPrediction(Board, PoolId, map, 95, false, false));
                Assert.AreEqual(0d, calculator.CalculateRawPPForPrediction(Board, PoolId, map, 0, false, false));
            }
            finally { await calculator.ShutdownAsync(); }
        }

        [TestMethod]
        public async Task InvalidDecayPreservesPreviousWeights()
        {
            const float decay = 0.95f;
            var pool = Pool(decay);
            Api.Details = () => Task.FromResult(new HitBloqMapPoolDetails { accumulation_constant = float.NaN });
            var calculator = await Create(pool);
            try
            {
                var before = calculator.GetPlayerScorePPGain(Board, PoolId, NewScore, 60).PpGainWeighted;
                var lastRefresh = pool.DtUtcLastRefresh;
                await Assert.ThrowsExceptionAsync<InvalidOperationException>(() => calculator.UpdateMapPoolDetails(Board, PoolId));

                Assert.AreEqual(lastRefresh, pool.DtUtcLastRefresh);
                Assert.AreEqual(decay, pool.AccumulationConstant);
                Assert.AreEqual(before, calculator.GetPlayerScorePPGain(Board, PoolId, NewScore, 60).PpGainWeighted);
            }
            finally { await calculator.ShutdownAsync(); }
        }

        [TestMethod]
        public void MissingDecayIsNotDeserializedAsZero()
        {
            Assert.ThrowsException<Newtonsoft.Json.JsonSerializationException>(() =>
                Newtonsoft.Json.JsonConvert.DeserializeObject<HitBloqMapPoolDetails>("{}"));
        }
    }
}
