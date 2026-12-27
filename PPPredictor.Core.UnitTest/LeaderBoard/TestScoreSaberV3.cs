using Newtonsoft.Json;
using PPPredictor.Core.API;
using PPPredictor.Core.Calculator;
using PPPredictor.Core.DataType;
using PPPredictor.Core.DataType.BeatSaberEncapsulation;
using PPPredictor.Core.DataType.Curve;
using PPPredictor.Core.DataType.MapPool;
using PPPredictor.Core.DataType.Score;
using PPPredictor.Core.UnitTest.MockService;
using static PPPredictor.Core.API.ScoreSaberV3Api;
using static PPPredictor.Core.DataType.Enums;

namespace PPPredictor.Core.UnitTest.LeaderBoard
{
    [TestClass]
    public class TestScoreSaberV3
    {
        private static readonly DateTime Epoch = new DateTime(2026, 12, 25, 0, 0, 0, DateTimeKind.Utc);
        private static Settings Config() => new Settings(true, false, false, false, "123",
            PPGainCalculationType.Weighted, MapPoolSorting.Alphabetical, "123", 7, DateTime.Now, 12);

        private static Board Rated() => new Board
        {
            Id = 42, Map = new Map { Hash = "ABC" }, MaxScore = 100000,
            Difficulty = new DifficultyInfo { GameMode = "SoloStandard", Difficulty = 9 },
            Realm = new Rating { RealmId = 2, Stars = 9.2, PositiveModifiers = false, LeaderboardStatus = "RANKED" }
        };

        private static CurveData Points() => new CurveData
        {
            MaxPP = 100, MaxScore = 100000,
            Curve = new[] { new[] { 1d, 5d }, new[] { .95, 1d }, new[] { 0d, 0d } }
        };

        private static PPPBeatMapInfo Selection() => new PPPBeatMapInfo("abc",
            new BeatmapKey { difficulty = BeatMapDifficulty.ExpertPlus, serializedName = "Standard" });

        private sealed class Api : MockScoreSaberApi, IScoreSaberV3Api
        {
            internal int CurveRequests;
            internal int TopRequests;
            internal int RecentRequests;
            internal long Id = 19;
            internal double Raw = 200;
            internal int ExtraRows;
            internal int RealmId = 2;
            internal bool WrongMax;
            internal Action? OnCurve;

            public Task<T> GetV3<T>(string path, bool allowNotFound = false) where T : new()
            {
                object value;
                if (path == "realms/2")
                    value = new Realm { Id = 2, Name = "PPv3", StartDate = Epoch.AddDays(-1),
                        DecayFactor = .965, HasPP = true, IsAcceptingScores = true };
                else if (path == "players/123/basic?realmId=2")
                    value = new Player { Id = "123", Stats = new Stats { TotalPP = Raw, Rank = 15, CountryRank = 2, RealmId = 2 } };
                else if (path == "players/123/scores?realmId=2&sort=top&personalBest=true&page=1&limit=100"
                    || path == "players/123/scores?realmId=2&sort=recent&personalBest=true&page=1&limit=100")
                {
                    if (path.Contains("sort=top")) TopRequests++;
                    else RecentRequests++;
                    var board = Rated();
                    board.Realm.RealmId = RealmId;
                    var other = Rated();
                    other.Id = 43;
                    other.Map.Hash = "DEF";
                    other.Realm.RealmId = 1;
                    other.Realm.LeaderboardStatus = "UNRANKED";
                    value = new Page<Result>
                    {
                        Metadata = new Metadata { TotalItems = 2 + ExtraRows, ItemsPerPage = 100, TotalPages = 1, Page = 1 },
                        Data = new List<Result> { Row(board, Id, Raw), Row(other, 18, 0) }
                    };
                }
                else if (path == "leaderboards/hash/abc/SoloStandard/9?realmId=2") value = Rated();
                else if (path == "realms/2/pp-curve?leaderboardId=42")
                {
                    CurveRequests++;
                    OnCurve?.Invoke();
                    var curve = Points();
                    if (WrongMax) curve.MaxScore++;
                    value = curve;
                }
                else throw new InvalidOperationException(path);
                return Task.FromResult((T)value);
            }

            private static Result Row(Board board, long id, double pp) => new Result
            {
                Leaderboard = board,
                Score = new Score { Player = new Player { Id = "123" }, PP = pp, Id = id, PlayOutcome = "CLEAR",
                    PersonalBest = true, CreatedAt = Epoch.AddYears(-1), Weight = pp > 0 ? 1 : 0 }
            };
        }

        [TestMethod]
        public void InterpolationCeilingAndModifiersUseTheSelectedCurve()
        {
            var map = new PPPBeatMapInfo(Selection(), new PPPStarRating(9.2))
            {
                V3Map = new ScoreSaberV3Map(Rated(), Points(), Guid.NewGuid(), Epoch)
            };
            var pool = new PPPMapPool(PoolId, MapPoolType.Custom, "PPv3", .965f, -1, new ScoreSaberV3Curve());
            var calculator = new PPCalculatorScoreSaber<Api>(null, Config(), _ => throw new AssertFailedException());
            Assert.AreEqual(500, calculator.CalculateMaxPP(map, pool));
            Assert.AreEqual(100, calculator.CalculateRawPPForPrediction(map, pool, 95, false, false));
            Assert.AreEqual(300, calculator.CalculateRawPPForPrediction(map, pool, 97.5, false, false)!.Value, 1e-9);
            Assert.AreEqual(0, calculator.CalculateRawPPForPrediction(map, pool, 99, true, false));
            Assert.IsNull(calculator.CalculateRawPPForPrediction(map, pool, 101, false, false));
            Assert.IsNull(calculator.CalculateRawPPForPrediction(new PPPBeatMapInfo(Selection(), new PPPStarRating(10)), pool, 95, false, false));
            var modified = calculator.ApplyModifiersToBeatmapInfo(map.Copy(), pool, new GameplayModifiers { noBombs = true });
            Assert.AreEqual(0, calculator.CalculateMaxPP(modified, pool));
            Assert.AreEqual(500, calculator.CalculateMaxPP(map, pool));
            modified = calculator.ApplyModifiersToBeatmapInfo(modified, pool, new GameplayModifiers { noFailOn0Energy = true, disappearingArrows = true });
            Assert.AreEqual(500, calculator.CalculateMaxPP(modified, pool));
            calculator.Dispose();
        }

        [TestMethod]
        public void MalformedCurvesAreRejected()
        {
            var data = Points();
            data.Curve[1][0] = 1;
            Assert.ThrowsException<InvalidOperationException>(() => new ScoreSaberV3Map(Rated(), data, Guid.Empty, Epoch));
            data = Points();
            data.Curve[1][1] = double.NaN;
            Assert.ThrowsException<InvalidOperationException>(() => new ScoreSaberV3Map(Rated(), data, Guid.Empty, Epoch));
            var board = Rated();
            board.Realm.PositiveModifiers = true;
            Assert.ThrowsException<InvalidOperationException>(() => new ScoreSaberV3Map(board, Points(), Guid.Empty, Epoch));
        }

        [TestMethod]
        public void WeightedReplacementMatchesFullRecalculationWithDoubleDecay()
        {
            var list = Enumerable.Range(1, 700).Select(i => new ShortScore(i.ToString(), 701 - i)).ToList();
            var history = new ScoreSaberV3History(list);
            foreach (string key in new[] { "1", "28", "699", "NEW" })
                foreach (double raw in new[] { 0, 25.3, 674, 801 })
                {
                    var expected = list.Where(x => x.Searchstring != key).Select(x => x.Pp)
                        .Append(Math.Max(raw, history.Best(key) ?? 0)).OrderByDescending(x => x)
                        .Select((x, i) => x * Math.Pow(.965, i)).Sum();
                    var gain = history.Gain(key, raw, history.Total, PPGainCalculationType.Weighted, PPGainStatus.Available);
                    Assert.AreEqual(expected, gain.PpTotal, 1e-9);
                }
        }

        [TestMethod]
        public async Task HourlyTopLimitSurvivesReloadAndFailedChecksWithoutBlockingRecentScores()
        {
            var api = new Api();
            DateTime now = Epoch;
            var calculator = new PPCalculatorScoreSaber<Api>(null, Config(), _ => throw new AssertFailedException(), api, () => now);
            await calculator.UpdateAvailableMapPools();
            calculator.SynchronizeOwners();
            var pool = calculator.GetMapPoolById(PoolId);
            Assert.IsTrue(await calculator.GetPlayerScores(pool, 100, 100));
            Assert.AreEqual(0, api.TopRequests);
            Assert.AreEqual(2, api.RecentRequests);
            now = Epoch.AddHours(1);
            Assert.IsTrue(await calculator.GetPlayerScores(pool, 100, 100, fetchOnePage: true));
            Assert.AreEqual(1, api.TopRequests);
            var saved = JsonConvert.DeserializeObject<PPPMapPool>(JsonConvert.SerializeObject(pool))!;
            calculator.Dispose();

            var pools = new Dictionary<string, PPPMapPool> { [PoolId] = saved };
            calculator = new PPCalculatorScoreSaber<Api>(pools, Config(), _ => throw new AssertFailedException(), api, () => now);
            await calculator.UpdateAvailableMapPools();
            calculator.SynchronizeOwners();
            now = Epoch.AddHours(2).AddTicks(-1);
            api.Id++;
            api.Raw = 213;
            Assert.IsTrue(await calculator.GetPlayerScores(saved, 100, 100));
            Assert.AreEqual(213, saved.CurrentPlayer.Pp);
            Assert.AreEqual(1, api.TopRequests);
            now = Epoch.AddHours(2);
            api.ExtraRows = 1;
            Assert.IsFalse(await calculator.GetPlayerScores(saved, 100, 100));
            Assert.AreEqual(2, api.TopRequests);
            api.ExtraRows = 0;
            Assert.IsTrue(await calculator.GetPlayerScores(saved, 100, 100));
            Assert.AreEqual(2, api.TopRequests);
            Assert.IsTrue(await calculator.GetPlayerScores(saved, 100, 100, forceFullRefresh: true));
            Assert.AreEqual(2, api.TopRequests);
            calculator.Dispose();
        }

        [TestMethod]
        public async Task ReweightInvalidatesOnlyV3AndRequiresCompleteSync()
        {
            var api = new Api();
            var now = Epoch;
            var calculator = new PPCalculatorScoreSaber<Api>(null, Config(), _ => throw new AssertFailedException(), api, () => now);
            await calculator.UpdateAvailableMapPools();
            calculator.SynchronizeOwners();
            var pool = calculator.GetMapPoolById(PoolId);
            var legacy = calculator.GetMapPoolById("-1");
            Assert.AreEqual(2, calculator.GetMapPools().Count);
            Assert.IsTrue(await calculator.GetPlayerScores(pool, 100, 100));
            Assert.AreEqual(1, pool.LsScores.Count);
            Assert.AreEqual(19L, pool.LsScores.Single().ScoreId);
            var map = await calculator.GetBeatMapInfoAsync(Selection(), pool);
            var oldGeneration = pool.ScoreSaberCacheGeneration;
            api.Id++;
            api.Raw = 210;
            Assert.IsTrue(await calculator.GetPlayerScores(pool, 100, 100));
            Assert.AreEqual(oldGeneration, pool.ScoreSaberCacheGeneration);
            now = now.AddHours(1);
            api.Raw = 190;
            Assert.IsFalse(await calculator.GetPlayerScores(pool, 100, 100));
            Assert.AreNotEqual(oldGeneration, pool.ScoreSaberCacheGeneration);
            Assert.AreEqual(FullScoreSyncReason.RatingChanged, pool.ScoreSync.PendingReason);
            Assert.IsFalse(calculator.HasScoreDataForPPGain(pool));
            Assert.IsFalse(legacy.ScoresRequireRefresh);
            Assert.AreEqual(0, legacy.LsScores.Count);
            Assert.AreEqual(210, pool.LsScores.Single().Pp);
            Assert.AreEqual(1, api.CurveRequests);
            Assert.IsTrue(await calculator.GetPlayerScores(pool, 100, 100, forceFullRefresh: true));
            Assert.AreEqual(190, pool.CurrentPlayer.Pp);
            Assert.AreEqual(1, api.TopRequests);
            var fresh = await calculator.GetBeatMapInfoAsync(Selection(), pool);
            Assert.AreNotEqual(map.V3Map.Generation, fresh.V3Map.Generation);
            Assert.AreEqual(2, api.CurveRequests);
            var saved = JsonConvert.DeserializeObject<PPPMapPool>(JsonConvert.SerializeObject(pool))!;
            Assert.AreEqual(pool.ScoreSaberCacheGeneration, saved.ScoreSaberCacheGeneration);
            Assert.AreEqual(api.Id, saved.LsScores.Single().ScoreId);
            Assert.IsInstanceOfType<ScoreSaberV3Curve>(saved.Curve);
            api.ExtraRows = 1;
            Assert.IsFalse(await calculator.GetPlayerScores(pool, 100, 100, forceFullRefresh: true));
            api.ExtraRows = 0;
            api.RealmId = 1;
            Assert.IsFalse(await calculator.GetPlayerScores(pool, 100, 100, forceFullRefresh: true));
            Assert.AreEqual(190, pool.LsScores.Single().Pp);
            calculator.Dispose();
        }

        [TestMethod]
        public async Task FullSyncAndGameplaySnapshotRemainIsolatedFromOwnerAndPoolChanges()
        {
            var config = Config();
            var instance = await CalculatorInstance.CreateAsyncMock<Api, MockBeatLeader, MockHitBloq, MockAccSaber>(
                config, new(), m => throw new AssertFailedException());
            try
            {
                instance.RequestFullScoreSync(Leaderboard.ScoreSaber, PoolId, FullScoreSyncReason.MissingCache);
                Assert.IsTrue(await instance.SynchronizeScores(Leaderboard.ScoreSaber, PoolId, CancellationToken.None));
                var map = await instance.GetBeatMapInfoAsync(Leaderboard.ScoreSaber, PoolId, Selection());
                Assert.IsTrue(instance.IsV3MapCurrent(map));
                var capture = instance.CaptureV3Gain("ABC_SOLOSTANDARD_9", out var best);
                Assert.AreEqual(200, best);
                Assert.AreEqual(10, capture(210).PpGainWeighted);
                Assert.IsFalse(instance.HasScoreDataForPPGain(Leaderboard.ScoreSaber, "-1"));
                var saved = instance.GetSaveData()["ScoreSaber"].DctMapPool;
                Assert.AreEqual(1, saved[PoolId].LsScores.Count);
                Assert.AreEqual(0, saved["-1"].LsScores.Count);
                config = Config();
                config.UserId = config.PlatformUserId = "456";
                instance.AssignSettings(config);
                Assert.IsFalse(instance.HasScoreDataForPPGain(Leaderboard.ScoreSaber, PoolId));
                Assert.IsNull(instance.CaptureV3Gain("ABC_SOLOSTANDARD_9", out _));
                Assert.AreEqual(10, capture(210).PpGainWeighted);
            }
            finally { await instance.ShutdownAsync(); }
        }

        [TestMethod]
        public async Task CacheRetainsOriginalUtcAcrossRestartAndRejectsLateResponses()
        {
            var config = Config();
            string path = Path.Combine(Path.GetTempPath(), "PPPredictorV3-" + Guid.NewGuid());
            config.ScoreSaberV3CachePath = path;
            var time = Epoch;
            var api = new Api();
            var pool = new PPPMapPool { ScoreSaberCacheGeneration = Guid.NewGuid() };
            try
            {
                using (var first = new ScoreSaberV3(api, config, () => time))
                {
                    var maps = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => first.MapInfo(Selection(), pool)));
                    Assert.IsTrue(maps.All(x => x.V3Map != null));
                    Assert.AreEqual(1, api.CurveRequests);
                }
                time = Epoch.AddHours(23);
                using var next = new ScoreSaberV3(api, config, () => time);
                var cached = await next.MapInfo(Selection(), pool);
                Assert.AreEqual(Epoch, cached.V3Map.FetchedUtc);
                Assert.AreEqual(1, api.CurveRequests);
                time = Epoch.AddHours(24);
                api.WrongMax = true;
                Assert.IsTrue((await next.MapInfo(Selection(), pool)).MapInfoRefreshFailed);
                Assert.AreEqual(2, api.CurveRequests);
                time = time.AddMinutes(1);
                api.WrongMax = false;
                api.OnCurve = () => next.Invalidate(pool);
                Assert.IsTrue((await next.MapInfo(Selection(), pool)).MapInfoRefreshFailed);
                Assert.AreEqual(100, cached.V3Map.Evaluate(.95));
            }
            finally { if (Directory.Exists(path)) Directory.Delete(path, true); }
        }
    }
}
