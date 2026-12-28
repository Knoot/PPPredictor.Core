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
            internal static Action<Api>? Created;
            internal int CurveRequests;
            internal int TopRequests;
            internal int RecentRequests;
            internal long Id = 19;
            internal double Raw = 200;
            internal double? ProfileTotal;
            internal int ExtraRows;
            internal int RealmId = 2;
            internal bool WrongMax;
            internal Action? OnCurve;
            internal Func<string, Page<Result>>? ScorePages;

            public Api() => Created?.Invoke(this);

            public Task<T> GetV3<T>(string path, bool allowNotFound = false) where T : new()
            {
                object value;
                if (path == "realms/2")
                    value = new Realm { Id = 2, Name = "PPv3", StartDate = Epoch.AddDays(-1),
                        DecayFactor = .965, HasPP = true, IsAcceptingScores = true };
                else if (path == "players/123/basic?realmId=2")
                    value = new Player { Id = "123", Stats = new Stats { TotalPP = ProfileTotal ?? Raw, Rank = 15, CountryRank = 2, RealmId = 2 } };
                else if (ScorePages != null && path.StartsWith("players/123/scores?realmId=2&", StringComparison.Ordinal))
                    value = ScorePages(path);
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
        public async Task AdaptiveFullSyncRespectsTheHourlyTopCheckLimit()
        {
            var api = new Api();
            var now = Epoch;
            var calculator = new PPCalculatorScoreSaber<Api>(null, Config(), _ => throw new AssertFailedException(), api, () => now);
            try
            {
                await calculator.UpdateAvailableMapPools();
                calculator.SynchronizeOwners();
                var pool = calculator.GetMapPoolById(PoolId);
                Assert.IsTrue(await calculator.GetPlayerScores(pool, 100, 100,
                    forceFullRefresh: true, prepareImproveTargets: true));
                Assert.AreEqual(1, api.TopRequests);
                now = Epoch.AddMinutes(20);
                Assert.IsTrue(await calculator.GetPlayerScores(pool, 100, 100,
                    forceFullRefresh: true, prepareImproveTargets: true));
                Assert.AreEqual(1, api.TopRequests);
            }
            finally { calculator.Dispose(); }
        }

        [DataTestMethod]
        [DataRow("before top")]
        [DataRow("after top")]
        [DataRow("changed head")]
        public async Task AdaptiveFullSyncReusesValidatedTopPagesAfterGameplay(string interruption)
        {
            var rows = Enumerable.Range(0, 205).Select(i =>
            {
                var board = Rated();
                board.Id += i;
                board.Map.Hash = $"MAP{i}";
                return new Result
                {
                    Leaderboard = board,
                    Score = new Score { Id = i + 1, Player = new Player { Id = "123" },
                        PP = 300 - i, Weight = Math.Pow(.965, i), PersonalBest = true, PlayOutcome = "CLEAR",
                        CreatedAt = Epoch.AddSeconds(-i) }
                };
            }).ToArray();
            var api = new Api { ProfileTotal = rows.Sum(row => row.Score.PP * row.Score.Weight) };
            using var gameplay = new CancellationTokenSource();
            int topHead = 0, topTail = 0, recentTail = 0;
            api.ScorePages = path =>
            {
                bool top = path.Contains("&sort=top&", StringComparison.Ordinal);
                int page = int.Parse(path.Split("&page=")[1].Split('&')[0]);
                if (top && page == 1) topHead++;
                if (top && page > 1) topTail++;
                if (!top && page > 1) recentTail++;
                if (interruption == "before top" && !top && !gameplay.IsCancellationRequested)
                {
                    gameplay.Cancel();
                    NetworkUtil.RequestCancellation.ThrowIfCancellationRequested();
                }
                return new Page<Result>
                {
                    Metadata = new Metadata { TotalItems = rows.Length, TotalPages = 3, Page = page, ItemsPerPage = 100 },
                    Data = rows.Skip((page - 1) * 100).Take(100).ToList()
                };
            };
            var calculator = new PPCalculatorScoreSaber<Api>(null, Config(), _ => throw new AssertFailedException(), api, () => Epoch);
            var previousToken = NetworkUtil.RequestCancellation;
            try
            {
                await calculator.UpdateAvailableMapPools();
                calculator.SynchronizeOwners();
                var pool = calculator.GetMapPoolById(PoolId);
                NetworkUtil.RequestCancellation = gameplay.Token;
                try
                {
                    await calculator.GetPlayerScores(pool, 100, 100,
                        progressChanged: (loaded, _) => { if (loaded == 100) gameplay.Cancel(); },
                        forceFullRefresh: true, prepareImproveTargets: true);
                    Assert.Fail("Gameplay must interrupt synchronization.");
                }
                catch (OperationCanceledException) { }
                Assert.IsFalse(pool.ScoreSync.HasCompleteScores);
                Assert.AreEqual(interruption == "before top" ? 0 : 1, topHead);
                Assert.AreEqual(interruption == "before top", pool.ScoreSync.V3TopDue(Epoch));
                NetworkUtil.RequestCancellation = CancellationToken.None;
                if (interruption == "changed head")
                {
                    var replacement = new Score { Id = 1000, Player = rows[0].Score.Player, PP = rows[0].Score.PP,
                        Weight = 1, PersonalBest = true, PlayOutcome = "CLEAR", CreatedAt = Epoch };
                    rows[0] = new Result { Leaderboard = rows[0].Leaderboard, Score = replacement };
                }
                Assert.IsTrue(await calculator.GetPlayerScores(pool, 100, 100,
                    forceFullRefresh: true, prepareImproveTargets: true));
                Assert.AreEqual(1, topHead);
                Assert.AreEqual(interruption == "changed head" ? 0 : 2, topTail);
                Assert.AreEqual(interruption == "changed head" ? 2 : 0, recentTail);
                Assert.AreEqual(rows.Length, pool.LsScores.Count);
                Assert.AreEqual(rows[0].Score.Id, pool.LsScores[0].ScoreId);
            }
            finally
            {
                NetworkUtil.RequestCancellation = previousToken;
                calculator.Dispose();
            }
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

        [DataTestMethod]
        [DataRow(false)]
        [DataRow(true)]
        [DoNotParallelize]
        public async Task FullSyncRetriesAStaleProfileAndBoundsTheRetryBudget(bool staysStale)
        {
            Api api = null!;
            Api.Created = created => api = created;
            CalculatorInstance instance;
            try
            {
                instance = await CalculatorInstance.CreateAsyncMock<Api, MockBeatLeader, MockHitBloq, MockAccSaber>(
                    Config(), new(), _ => throw new AssertFailedException());
            }
            finally { Api.Created = null; }

            try
            {
                const Leaderboard board = Leaderboard.ScoreSaber;
                var map = await instance.GetBeatMapInfoAsync(board, PoolId, Selection());
                map.SelectedMapSearchString = "ABC_SOLOSTANDARD_9";
                Assert.IsNull(instance.CaptureV3ImproveGain(map, false));
                instance.RequestFullScoreSync(board, PoolId, FullScoreSyncReason.MissingCache);
                Assert.IsTrue(await instance.SynchronizeScores(board, PoolId, default));
                var old = instance.GetSaveData()["ScoreSaber"].DctMapPool[PoolId];
                api.Id++;
                api.Raw = 210;
                api.ProfileTotal = 200;
                Assert.IsFalse(await instance.GetPlayerScores(board, PoolId, 100, 100, allowFullRefresh: false));
                Assert.AreEqual(FullScoreSyncReason.TotalMismatch, instance.GetPendingFullSyncs().Single().Reason);

                var started = DateTime.UtcNow;
                Assert.IsFalse(await instance.SynchronizeScores(board, PoolId, default));
                var retry = instance.GetV3SnapshotRetryAtUtc();
                Assert.IsNotNull(retry);
                Assert.IsTrue(retry >= started.AddSeconds(10) && retry <= DateTime.UtcNow.AddSeconds(10));
                Assert.IsFalse(instance.HasScoreDataForPPGain(board, PoolId));
                Assert.IsNull(instance.CaptureV3Gain(map.SelectedMapSearchString, out _));
                var cachedGain = instance.CaptureV3ImproveGain(map, false);
                Assert.IsNotNull(cachedGain);
                Assert.AreEqual(PPGainStatus.Cached, cachedGain(201).Status);
                var retained = instance.GetSaveData()["ScoreSaber"].DctMapPool[PoolId];
                Assert.AreEqual(old.CurrentPlayer.Pp, retained.CurrentPlayer.Pp);
                Assert.AreEqual(old.LsScores.Single().ScoreId, retained.LsScores.Single().ScoreId);
                int requests = api.RecentRequests;
                Assert.IsFalse(await instance.SynchronizeScores(board, PoolId, default));
                Assert.AreEqual(requests, api.RecentRequests);
                Assert.AreEqual(0, instance.GetPendingFullSyncs().Count);

                var owner = instance.GetCalculator(board).GetMapPoolById(PoolId).ScoreSync;
                owner.RetryAfterUtc = DateTime.UtcNow;
                if (staysStale)
                {
                    started = DateTime.UtcNow;
                    Assert.IsFalse(await instance.SynchronizeScores(board, PoolId, default));
                    retry = instance.GetV3SnapshotRetryAtUtc();
                    Assert.IsTrue(retry >= started.AddSeconds(30) && retry <= DateTime.UtcNow.AddSeconds(30));
                    owner.RetryAfterUtc = DateTime.UtcNow;
                    Assert.IsFalse(await instance.SynchronizeScores(board, PoolId, default));
                    Assert.IsNull(instance.GetV3SnapshotRetryAtUtc());
                    Assert.IsTrue(owner.RetryAfterUtc > DateTime.UtcNow.AddMinutes(14));
                    Assert.IsFalse(instance.HasScoreDataForPPGain(board, PoolId));
                    owner.RetryAfterUtc = DateTime.UtcNow;
                }

                api.ProfileTotal = null;
                Assert.IsTrue(await instance.SynchronizeScores(board, PoolId, default));
                Assert.IsNull(instance.GetV3SnapshotRetryAtUtc());
                Assert.AreEqual(0, instance.GetPendingFullSyncs().Count);
                Assert.IsTrue(instance.HasScoreDataForPPGain(board, PoolId));
                var freshGain = instance.CaptureV3ImproveGain(map, false);
                Assert.IsNotNull(freshGain);
                Assert.AreEqual(PPGainStatus.Available, freshGain(211).Status);
                var loadingGain = instance.CaptureV3ImproveGain(map, true);
                Assert.IsNotNull(loadingGain);
                Assert.AreEqual(PPGainStatus.Cached, loadingGain(211).Status);
                foreach (double target in new[] { 1d, 10d })
                {
                    double? cachedRaw = ImproveTargetSearch.FindRawPP(pp => cachedGain(pp).PpGainWeighted,
                        target, 500);
                    Assert.IsNotNull(cachedRaw);
                    Assert.AreEqual(200 + target, cachedRaw.Value, 0.001);
                    double? raw = ImproveTargetSearch.FindRawPP(pp => freshGain(pp).PpGainWeighted,
                        target, 500);
                    Assert.IsNotNull(raw);
                    Assert.AreEqual(210 + target, raw.Value, 0.001);
                }
                api.Raw = 190;
                Assert.IsFalse(await instance.GetPlayerScores(board, PoolId, 100, 100, allowFullRefresh: false));
                Assert.IsNull(instance.CaptureV3ImproveGain(map, false));
                var newCurve = await instance.GetBeatMapInfoAsync(board, PoolId, Selection());
                newCurve.SelectedMapSearchString = map.SelectedMapSearchString;
                Assert.IsTrue(instance.IsV3MapCurrent(newCurve));
                Assert.IsNull(instance.CaptureV3ImproveGain(newCurve, false));
                Assert.IsTrue(instance.GetSaveData()["ScoreSaber"].DctMapPool[PoolId].ScoreSync.V3CacheInvalidated);
                Assert.AreEqual(0, api.TopRequests);
            }
            finally { await instance.ShutdownAsync(); }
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
                map.SelectedMapSearchString = "ABC_SOLOSTANDARD_9";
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
                Assert.IsNull(instance.CaptureV3ImproveGain(map, false));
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
