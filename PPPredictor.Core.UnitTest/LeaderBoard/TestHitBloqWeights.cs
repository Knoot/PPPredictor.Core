using PPPredictor.Core;
using PPPredictor.Core.DataType;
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
