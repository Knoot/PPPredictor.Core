using System.Net;
using System.Text;
using Newtonsoft.Json;
using PPPredictor.Core.API;
using PPPredictor.Core.DataType;
using PPPredictor.Core.DataType.BeatSaberEncapsulation;
using PPPredictor.Core.DataType.Curve;
using PPPredictor.Core.DataType.Score;
using PPPredictor.Core.UnitTest.MockService;
using static PPPredictor.Core.API.ScoreSaberV3Api;
using static PPPredictor.Core.DataType.Enums;

namespace PPPredictor.Core.UnitTest.Data
{
    [TestClass]
    public class TestAdaptiveScoreSyncScenario
    {
        private const string PlayerId = "123";
        private const int ScoreCount = 703;
        private static readonly DateTime Epoch = new(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(20);
        private static readonly string[] Categories = ["standard", "tech", "true"];
        private static readonly AsyncLocal<HistoryServer?> Server = new();

        public TestContext TestContext { get; set; } = null!;

        private sealed class ScoreSaberClient() : ScoresaberAPI(new HttpClient(Server.Value!, disposeHandler: false));
        private sealed class BeatLeaderClient() : BeatleaderAPI(new HttpClient(Server.Value!, disposeHandler: false));
        private sealed class AccSaberClient() : AccSaberApi(new HttpClient(Server.Value!, disposeHandler: false));

        private static Settings Config(Leaderboard board, string platformId = PlayerId) =>
            new(board == Leaderboard.ScoreSaber, board == Leaderboard.BeatLeader,
                false, board == Leaderboard.AccSaber, PlayerId, PPGainCalculationType.Weighted,
                MapPoolSorting.Alphabetical, platformId, 7, Epoch, 12);

        private static Task<CalculatorInstance> Create(Leaderboard board) =>
            CalculatorInstance.CreateAsyncMock<ScoreSaberClient, BeatLeaderClient, MockHitBloq, AccSaberClient>(
                Config(board), new(), _ => throw new AssertFailedException("Unexpected external lookup."));

        [DataTestMethod]
        [DataRow(Leaderboard.BeatLeader, "-1", 2, false)]
        [DataRow(Leaderboard.BeatLeader, "-2", 4, false)]
        [DataRow(Leaderboard.BeatLeader, "-3", 8, false)]
        [DataRow(Leaderboard.BeatLeader, "-4", 16, false)]
        [DataRow(Leaderboard.BeatLeader, "-5", 32, false)]
        [DataRow(Leaderboard.ScoreSaber, "-1", 0, false)]
        [DataRow(Leaderboard.ScoreSaber, PoolId, 0, false)]
        [DataRow(Leaderboard.AccSaber, "overall", 0, false)]
        [DataRow(Leaderboard.AccSaber, "standard", 0, false)]
        [DataRow(Leaderboard.AccSaber, "tech", 0, false)]
        [DataRow(Leaderboard.AccSaber, "true", 0, false)]
        [DataRow(Leaderboard.BeatLeader, "-1", 2, true)]
        [DataRow(Leaderboard.AccSaber, "overall", 0, true)]
        public async Task ColdCachePausesAndResumesBeforeAndAfterPreview(Leaderboard board, string poolId, int context,
            bool changeHistoryHead)
        {
            using var fixture = new HistoryServer(board, poolId, context);
            Server.Value = fixture;
            var predictor = await Create(board);
            try
            {
                var calculator = predictor.GetCalculator(board);
                var pool = calculator.GetMapPoolById(poolId);
                Assert.AreEqual(0, pool.LsScores.Count);
                Assert.IsFalse(predictor.HasImprovePreview(board, poolId));
                predictor.RequestFullScoreSync(board, poolId, FullScoreSyncReason.MissingCache);

                int firstPreviewAt = 0;
                Task<bool> StartSync(CancellationToken token, Action<int>? onProgress = null) =>
                    predictor.SynchronizeScores(board, poolId, token, (loaded, _) =>
                    {
                        if (firstPreviewAt == 0 && predictor.HasImprovePreview(board, poolId))
                            firstPreviewAt = loaded;
                        onProgress?.Invoke(loaded);
                    }, prepareImproveTargets: true);

                void CheckPaused()
                {
                    Assert.IsTrue(predictor.GetPendingFullSyncs().Any(x => x.Board == board && x.PoolId == poolId));
                    Assert.IsFalse(predictor.HasScoreDataForPPGain(board, poolId));
                    Assert.AreEqual(0, pool.LsScores.Count, "Partial history must not become the full cache.");
                    Assert.IsFalse(predictor.HasDataRefreshFailed(board, poolId), "Gameplay cancellation must not set a failure or backoff.");
                }

                using (var menu = new CancellationTokenSource())
                {
                    await ExpectCancellation(StartSync(menu.Token, loaded =>
                    {
                        if (loaded == fixture.PageSize) menu.Cancel();
                    }));
                }
                CollectionAssert.AreEqual(new[] { 1 }, fixture.TakePages());
                Assert.AreEqual(fixture.IsV3 ? 1 : 0, fixture.RecentHeadRequests);
                CheckPaused();
                Assert.AreEqual(fixture.PreviewPage == 1, predictor.HasImprovePreview(board, poolId));

                bool canResume = board != Leaderboard.ScoreSaber || fixture.IsV3;
                int afterFirstPause = canResume ? 2 : 1;
                int firstTailPage = fixture.PreviewPage + 1;
                var map = new PPPBeatMapInfo(Hash(ScoreCount - 1),
                    new BeatmapKey { difficulty = BeatMapDifficulty.ExpertPlus, serializedName = "Standard" })
                {
                    SelectedMapSearchString = $"MAP{ScoreCount - 1}_SOLOSTANDARD_9"
                };
                if (fixture.IsV3)
                    map.V3Map = new ScoreSaberV3Map(RatedBoard(ScoreCount - 1), new CurveData
                    {
                        MaxScore = 100000, MaxPP = 500, Curve = [[1, 1], [0, 0]]
                    }, pool.ScoreSaberCacheGeneration, DateTime.UtcNow);
                if (poolId == "overall")
                    pool.LsLeaderboadInfo.Add(new ShortScore(map.SelectedMapSearchString, new PPPStarRating(5),
                        Epoch, Categories[(ScoreCount - 1) % Categories.Length]));

                async Task LoadMissingBest(CancellationToken token)
                {
                    var missing = predictor.CaptureImprovePreview(board, poolId, map);
                    Assert.IsNotNull(missing.Snapshot);
                    Assert.IsFalse(missing.BestKnown);
                    Assert.IsNull(missing.Gain);
                    await predictor.FetchImprovePersonalBest(board, poolId, map, missing.Snapshot, token);
                    await predictor.FetchImprovePersonalBest(board, poolId, map, missing.Snapshot, token);
                    Assert.AreEqual(1, fixture.PersonalBestRequests);
                }

                fixture.BlockPage = firstTailPage;
                using (var menu = new CancellationTokenSource(Timeout))
                {
                    var sync = StartSync(menu.Token);
                    try
                    {
                        Assert.AreSame(fixture.BlockedRequest.Task,
                            await Task.WhenAny(fixture.BlockedRequest.Task, sync).WaitAsync(Timeout));
                        Assert.AreEqual(fixture.PreviewPage * fixture.PageSize, firstPreviewAt);
                        CheckPaused();

                        // PPv3 serializes history and PB requests through the same request gate.
                        if (!fixture.IsV3) await LoadMissingBest(menu.Token);
                    }
                    finally
                    {
                        menu.Cancel();
                        await ExpectCancellation(sync);
                    }
                }
                Assert.IsTrue(fixture.BlockedRequestCanceled);
                CollectionAssert.AreEqual(Enumerable.Range(afterFirstPause, firstTailPage - afterFirstPause + 1).ToArray(),
                    fixture.TakePages(), "No history request may pass the canceled background page.");
                Assert.AreEqual(fixture.IsV3 ? 2 : 0, fixture.RecentHeadRequests);
                CheckPaused();
                Assert.IsTrue(predictor.HasImprovePreview(board, poolId));

                fixture.BlockPage = null;
                int afterSecondPause = canResume && !changeHistoryHead ? firstTailPage : 1;
                using (var menu = new CancellationTokenSource(Timeout))
                {
                    if (fixture.IsV3) await LoadMissingBest(menu.Token);
                    var preview = predictor.CaptureImprovePreview(board, poolId, map);
                    Assert.IsTrue(preview.BestKnown);
                    Assert.IsNotNull(preview.Gain);
                    Assert.AreEqual(0d, preview.Gain(Raw(ScoreCount - 1)));
                    foreach (double target in new[] { 1d, 10d })
                    {
                        double? raw = ImproveTargetSearch.FindRawPP(preview.Gain, target, 500);
                        Assert.IsNotNull(raw);
                        Assert.AreEqual(target, preview.Gain(raw.Value), 1e-8);
                        Assert.AreEqual(target, fixture.FullGain(ScoreCount - 1, raw.Value), 0.001,
                            "The preview target must also produce the requested gain in the complete history.");
                    }
                    fixture.ChangeHead = changeHistoryHead;
                    Assert.IsTrue(await StartSync(menu.Token, loaded =>
                    {
                        if (canResume && !fixture.IsV3 && loaded == fixture.PageSize * fixture.PreviewPage)
                        {
                            var snapshot = predictor.CaptureImprovePreview(board, poolId, map).Snapshot;
                            Assert.IsNotNull(snapshot);
                            if (changeHistoryHead) Assert.AreNotSame(preview.Snapshot, snapshot);
                            else Assert.AreSame(preview.Snapshot, snapshot);
                        }
                    }).WaitAsync(Timeout));
                }

                int lastPage = (ScoreCount + fixture.PageSize - 1) / fixture.PageSize;
                CollectionAssert.AreEqual(Enumerable.Range(afterSecondPause, lastPage - afterSecondPause + 1).ToArray(),
                    fixture.TakePages());
                Assert.IsTrue(predictor.HasScoreDataForPPGain(board, poolId));
                Assert.IsFalse(predictor.HasImprovePreview(board, poolId));
                Assert.IsFalse(predictor.GetPendingFullSyncs().Any(x => x.Board == board && x.PoolId == poolId));
                fixture.CheckScores(pool.LsScores);
                Assert.AreEqual(fixture.ProfileTotal, pool.CurrentPlayer.Pp, 0.002);
                double weightedTotal = calculator.GetComparableTotal(pool) ?? pool.LsScores.Last().WeightedSum;
                Assert.AreEqual(fixture.ProfileTotal, weightedTotal, 0.002);
                // PPv3 rechecks the head both before resuming and before committing.
                Assert.AreEqual(fixture.IsV3 ? 4 : 0, fixture.RecentHeadRequests);
                Assert.AreEqual(board == Leaderboard.BeatLeader ? 3 : board == Leaderboard.AccSaber ? 2 : 0,
                    fixture.CheckpointHeadRequests);
                Assert.AreEqual(board == Leaderboard.AccSaber ? 3 : 0, fixture.AccRecentRequests);
                TestContext.WriteLine($"{board} {poolId}: preview after {firstPreviewAt} scores; resume at pages " +
                    $"{afterFirstPause} and {afterSecondPause}; {pool.LsScores.Count} scores committed.");
            }
            finally
            {
                await predictor.ShutdownAsync();
                Server.Value = null;
                foreach (var request in fixture.Requests) TestContext.WriteLine(request);
            }
        }

        public enum Interruption
        {
            NewBest, ProfileChanged, HeadFailure, RecentFailure, BadMetadata, AccountChanged, RepeatedPause,
            ScoreRevisionChanged, RatingRevisionChanged
        }

        [DataTestMethod]
        [DataRow(Leaderboard.AccSaber, "standard", Interruption.NewBest)]
        [DataRow(Leaderboard.AccSaber, "overall", Interruption.NewBest)]
        [DataRow(Leaderboard.AccSaber, "standard", Interruption.ProfileChanged)]
        [DataRow(Leaderboard.BeatLeader, "-1", Interruption.ProfileChanged)]
        [DataRow(Leaderboard.AccSaber, "standard", Interruption.ScoreRevisionChanged)]
        [DataRow(Leaderboard.AccSaber, "standard", Interruption.RatingRevisionChanged)]
        [DataRow(Leaderboard.AccSaber, "tech", Interruption.HeadFailure)]
        [DataRow(Leaderboard.AccSaber, "tech", Interruption.RecentFailure)]
        [DataRow(Leaderboard.BeatLeader, "-1", Interruption.HeadFailure)]
        [DataRow(Leaderboard.AccSaber, "standard", Interruption.BadMetadata)]
        [DataRow(Leaderboard.BeatLeader, "-1", Interruption.BadMetadata)]
        [DataRow(Leaderboard.AccSaber, "true", Interruption.AccountChanged)]
        [DataRow(Leaderboard.BeatLeader, "-1", Interruption.AccountChanged)]
        [DataRow(Leaderboard.AccSaber, "overall", Interruption.RepeatedPause)]
        [DataRow(Leaderboard.BeatLeader, "-1", Interruption.RepeatedPause)]
        public async Task InterruptedHistoryMustMatchCurrentScores(Leaderboard board, string poolId, Interruption scenario)
        {
            using var fixture = new HistoryServer(board, poolId, 2);
            Server.Value = fixture;
            var predictor = await Create(board);
            try
            {
                var pool = predictor.GetCalculator(board).GetMapPoolById(poolId);
                predictor.RequestFullScoreSync(board, poolId, FullScoreSyncReason.MissingCache);
                async Task PauseAfterPage(int page)
                {
                    using var menu = new CancellationTokenSource(Timeout);
                    await ExpectCancellation(predictor.SynchronizeScores(board, poolId, menu.Token, (loaded, _) =>
                    {
                        if (loaded == page * fixture.PageSize) menu.Cancel();
                    }, prepareImproveTargets: true));
                    CollectionAssert.AreEqual(new[] { page }, fixture.TakePages());
                    Assert.IsTrue(predictor.GetPendingFullSyncs().Any(x => x.Board == board && x.PoolId == poolId));
                    Assert.AreEqual(0, pool.LsScores.Count);
                }

                await PauseAfterPage(1);
                double initialTotal = fixture.ProfileTotal;
                int nextPage = 1;
                switch (scenario)
                {
                    case Interruption.NewBest:
                        fixture.ImproveLowBest();
                        Assert.AreEqual(initialTotal, fixture.ProfileTotal, "The profile must not reveal this change.");
                        break;
                    case Interruption.ProfileChanged:
                        fixture.ChangeProfile();
                        Assert.AreNotEqual(initialTotal, fixture.ProfileTotal);
                        break;
                    case Interruption.ScoreRevisionChanged:
                        pool.ScoreSync.ScoreRevision++;
                        break;
                    case Interruption.RatingRevisionChanged:
                        pool.ScoreSync.RatingRevision++;
                        break;
                    case Interruption.HeadFailure:
                        fixture.FailNextCheck = true;
                        break;
                    case Interruption.RecentFailure:
                        fixture.FailNextRecent = true;
                        break;
                    case Interruption.BadMetadata:
                        fixture.BadMetadata = true;
                        break;
                    case Interruption.AccountChanged:
                        predictor.AssignSettings(Config(board, "456"));
                        Assert.IsFalse(predictor.HasImprovePreview(board, poolId));
                        Assert.AreEqual(0, predictor.GetPendingFullSyncs().Count);
                        predictor.RequestFullScoreSync(board, poolId, FullScoreSyncReason.MissingCache);
                        break;
                    case Interruption.RepeatedPause:
                        await PauseAfterPage(2);
                        nextPage = 3;
                        break;
                }

                using var resume = new CancellationTokenSource(Timeout);
                bool completed = await predictor.SynchronizeScores(board, poolId, resume.Token, prepareImproveTargets: true);
                if (scenario == Interruption.BadMetadata)
                {
                    Assert.IsFalse(completed);
                    CollectionAssert.AreEqual(new[] { 2 }, fixture.TakePages());
                    Assert.IsFalse(predictor.HasImprovePreview(board, poolId));
                    Assert.AreEqual(0, pool.LsScores.Count);
                    Assert.IsTrue(predictor.HasDataRefreshFailed(board, poolId));
                    return;
                }

                Assert.IsTrue(completed);
                Assert.IsFalse(fixture.FailNextCheck);
                Assert.IsFalse(fixture.FailNextRecent);
                fixture.CheckScores(pool.LsScores);
                int lastPage = (ScoreCount + fixture.PageSize - 1) / fixture.PageSize;
                CollectionAssert.AreEqual(Enumerable.Range(nextPage, lastPage - nextPage + 1).ToArray(), fixture.TakePages());
                Assert.AreEqual(fixture.ProfileTotal, pool.CurrentPlayer.Pp, 0.002);
                Assert.IsNull(pool.ScoreSync.AccSaberPages);
                Assert.IsNull(pool.ScoreSync.BeatLeaderTopPages);
            }
            finally
            {
                await predictor.ShutdownAsync();
                Server.Value = null;
            }
        }

        private static async Task ExpectCancellation(Task<bool> sync)
        {
            try
            {
                await sync.WaitAsync(Timeout);
                Assert.Fail("The synchronization must stop on gameplay cancellation.");
            }
            catch (OperationCanceledException)
            {
                Assert.IsTrue(sync.IsCanceled);
            }
        }

        private static string Hash(int index) => $"MAP{index}";
        private static double Raw(int index) => 350 - index * .125;
        private static Board RatedBoard(int index) => new()
        {
            Id = index + 1, Map = new Map { Hash = Hash(index) }, MaxScore = 100000,
            Difficulty = new DifficultyInfo { Difficulty = 9, GameMode = "SoloStandard" },
            Realm = new Rating { RealmId = 2, LeaderboardStatus = "RANKED", PositiveModifiers = false, Stars = 5 }
        };

        private static Score V3Score(int index) => new()
        {
            Id = index + 1, Player = new Player { Id = PlayerId }, PP = Raw(index), Weight = Math.Pow(.965, index),
            PersonalBest = true, PlayOutcome = "CLEAR", CreatedAt = Epoch.AddSeconds(-index)
        };

        private sealed class HistoryServer : HttpMessageHandler
        {
            private readonly Leaderboard board;
            private readonly string poolId;
            private readonly int context;
            private readonly int[] order;
            private readonly List<int> pages = new();
            public List<string> Requests { get; } = new();
            public TaskCompletionSource BlockedRequest { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public int? BlockPage { get; set; }
            public bool BlockedRequestCanceled { get; private set; }
            public int PersonalBestRequests { get; private set; }
            public int RecentHeadRequests { get; private set; }
            public int AccRecentRequests { get; private set; }
            public int CheckpointHeadRequests { get; private set; }
            public bool ChangeHead { get; set; }
            public bool FailNextCheck { get; set; }
            public bool FailNextRecent { get; set; }
            public bool BadMetadata { get; set; }
            private int? improvedIndex;
            private readonly double[] points = Enumerable.Range(0, ScoreCount).Select(Raw).ToArray();
            public int PageSize => board == Leaderboard.AccSaber ? 250 : 100;
            public bool IsV3 => poolId == PoolId;
            public int PreviewPage => board == Leaderboard.AccSaber ? 1 : IsV3 ? 5 : 4;
            public double ProfileTotal => board == Leaderboard.AccSaber
                ? Math.Round(WeightedTotal(points), 6) : WeightedTotal(points);

            public HistoryServer(Leaderboard board, string poolId, int context)
            {
                this.board = board;
                this.poolId = poolId;
                this.context = context;
                order = Enumerable.Range(0, ScoreCount).ToArray();
                if (poolId == "overall")
                    order = order.OrderByDescending(WeightedAp).ThenByDescending(Raw).ToArray();
            }

            // Re-sort the entire history independently of the preview and its insertion algorithm.
            private double WeightedTotal(double[] scores)
            {
                int groups = poolId == "overall" ? Categories.Length : 1;
                double decay = IsV3 ? .965d : .965f;
                return Enumerable.Range(0, scores.Length).GroupBy(i => i % groups).Sum(group =>
                    group.Select(i => scores[i]).OrderByDescending(x => x)
                        .Select((value, index) => value * (board == Leaderboard.AccSaber
                            ? AccWeight(index) : Math.Pow(decay, index))).Sum());
            }

            public double FullGain(int index, double candidate)
            {
                var updated = points.ToArray();
                updated[index] = Math.Max(updated[index], candidate);
                return WeightedTotal(updated) - WeightedTotal(points);
            }

            public void CheckScores(List<ShortScore> scores)
            {
                Assert.AreEqual(ScoreCount, scores.Count);
                var byMap = scores.ToDictionary(x => x.Searchstring);
                for (int i = 0; i < ScoreCount; i++)
                    Assert.AreEqual(points[i], byMap[$"MAP{i}_SOLOSTANDARD_9"].Pp, 1e-8, $"Wrong PB for map {i}");
            }

            public void ImproveLowBest()
            {
                improvedIndex = poolId == "overall" ? 240 : 100;
                points[improvedIndex.Value] += 0.05;
            }

            public void ChangeProfile() => points[20] += 0.0625;

            public int[] TakePages()
            {
                var result = pages.ToArray();
                pages.Clear();
                return result;
            }

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellation)
            {
                var uri = request.RequestUri!;
                Requests.Add(uri.PathAndQuery);
                switch (uri.AbsolutePath)
                {
                    case $"/player/{PlayerId}":
                        StringAssert.Contains(uri.Query, $"leaderboardContext={context}");
                        return Json(new { id = PlayerId, pp = ProfileTotal, rank = 1 });
                    case $"/api/player/{PlayerId}/basic":
                        return Json(new { id = PlayerId, pp = ProfileTotal, rank = 1 });
                    case "/api/v2/realms/2":
                        return Json(new Realm { Id = 2, Name = "PPv3", HasPP = true, IsAcceptingScores = true,
                            StartDate = Epoch, DecayFactor = .965 });
                    case $"/api/v2/players/{PlayerId}/basic":
                        return Json(new Player { Id = PlayerId,
                            Stats = new Stats { RealmId = 2, TotalPP = ProfileTotal, Rank = 1, CountryRank = 1 } });
                    case "/v1/categories":
                        return Json(Categories.Append("overall").Select(id => new { id, code = id, name = id }));
                    case $"/v1/users/{PlayerId}/statistics/all":
                        return Json(new { categories = new[] { new { categoryId = poolId, ap = ProfileTotal, ranking = 1 } } });
                    case $"/player/{PlayerId}/scores":
                    case $"/api/player/{PlayerId}/scores":
                    case $"/api/v2/players/{PlayerId}/scores":
                    case $"/v1/users/{PlayerId}/scores":
                        return await Page(uri, cancellation);
                }
                return PersonalBest(uri);
            }

            private async Task<HttpResponseMessage> Page(Uri uri, CancellationToken cancellation)
            {
                var query = uri.Query.TrimStart('?').Split('&').ToLookup(x => x.Split('=')[0], x => x.Split('=')[1]);
                int page = int.Parse(query["page"].Single());
                if (board == Leaderboard.AccSaber)
                {
                    if (poolId != "overall") Assert.AreEqual(poolId, query["categoryId"].Single());
                    if (query["sort"].Contains("timeSet,desc"))
                    {
                        Assert.AreEqual(0, page);
                        Assert.AreEqual("10", query["size"].Single());
                        AccRecentRequests++;
                        if (FailNextRecent)
                        {
                            FailNextRecent = false;
                            return new HttpResponseMessage(HttpStatusCode.BadRequest);
                        }
                        var recent = Enumerable.Range(0, ScoreCount).OrderByDescending(ScoreTime).Take(10);
                        return Json(new { number = 0, size = 10, totalElements = ScoreCount,
                            last = false, content = recent.Select(AccScore) });
                    }
                    if (poolId == "overall")
                        CollectionAssert.AreEqual(new[] { "weightedAp,desc", "ap,desc" }, query["sort"].ToArray());
                    else
                    {
                        Assert.AreEqual("ap,desc", query["sort"].Single());
                    }
                    page++;
                    if (query["size"].Single() == "10")
                    {
                        Assert.AreEqual(1, page);
                        CheckpointHeadRequests++;
                        return CheckPage();
                    }
                    Assert.AreEqual("250", query["size"].Single());
                }
                else if (board == Leaderboard.BeatLeader)
                {
                    Assert.AreEqual(context.ToString(), query["leaderboardContext"].Single());
                    if (query["sortBy"].Single() == "date")
                    {
                        Assert.AreEqual(1, page);
                        Assert.AreEqual("10", query["count"].Single());
                        CheckpointHeadRequests++;
                        return CheckPage();
                    }
                    Assert.AreEqual("100", query["count"].Single());
                    Assert.AreEqual("pp", query["sortBy"].Single());
                    Assert.AreEqual("ranked", query["type"].Single());
                }
                else
                {
                    Assert.AreEqual("100", query["limit"].Single());
                    if (IsV3 && query["sort"].Single() == "recent")
                    {
                        Assert.AreEqual(1, page);
                        RecentHeadRequests++;
                        return BuildPage(page, PageSize);
                    }
                    Assert.AreEqual("top", query["sort"].Single());
                }

                pages.Add(page);
                if (page == BlockPage)
                {
                    BlockedRequest.TrySetResult();
                    try { await Task.Delay(System.Threading.Timeout.InfiniteTimeSpan, cancellation); }
                    catch (OperationCanceledException) { BlockedRequestCanceled = true; throw; }
                }
                return BuildPage(page, PageSize);
            }

            private HttpResponseMessage CheckPage()
            {
                if (!FailNextCheck) return BuildPage(1, 10);
                FailNextCheck = false;
                return new HttpResponseMessage(HttpStatusCode.BadRequest);
            }

            private HttpResponseMessage BuildPage(int page, int pageSize)
            {
                int skip = (page - 1) * pageSize;
                var rows = order.Skip(skip).Take(pageSize);
                int total = BadMetadata && page > 1 ? ScoreCount + 1 : ScoreCount;
                var metadata = new { page, itemsPerPage = pageSize, total };
                return board switch
                {
                    Leaderboard.BeatLeader => Json(new { metadata, data = rows.Select(i => new
                    {
                        id = ScoreId(i), pp = points[i], timeset = "1735689600",
                        leaderboard = new { song = new { hash = Hash(i) }, difficulty = BeatLeaderDifficulty }
                    }) }),
                    Leaderboard.ScoreSaber when IsV3 => Json(new Page<Result>
                    {
                        Metadata = new Metadata { Page = page, ItemsPerPage = pageSize, TotalItems = ScoreCount,
                            TotalPages = (ScoreCount + pageSize - 1) / pageSize },
                        Data = rows.Select(i => new Result { Score = V3Score(i), Leaderboard = RatedBoard(i) }).ToList()
                    }),
                    Leaderboard.ScoreSaber => Json(new { metadata, playerScores = rows.Select(i => new
                    {
                        score = new { id = i + 1, pp = Raw(i), timeSet = Epoch.AddSeconds(-i) },
                        leaderboard = new { songHash = Hash(i), difficulty = new { difficulty = 9, gameMode = "SoloStandard" } }
                    }) }),
                    Leaderboard.AccSaber => Json(new { number = page - 1, size = pageSize, totalElements = total,
                        last = skip + pageSize >= ScoreCount, content = rows.Select(AccScore) }),
                    _ => throw new AssertFailedException($"Unexpected leaderboard: {board}")
                };
            }

            private HttpResponseMessage PersonalBest(Uri uri)
            {
                const int index = ScoreCount - 1;
                string hash = Hash(index);
                PersonalBestRequests++;
                switch (board)
                {
                    case Leaderboard.BeatLeader:
                        Assert.AreEqual($"/score/{context}/{PlayerId}/{hash}/ExpertPlus/Standard", uri.AbsolutePath);
                        return Json(new { playerId = PlayerId, song = new { hash }, difficulty = BeatLeaderDifficulty, pp = Raw(index) });
                    case Leaderboard.ScoreSaber:
                        Assert.AreEqual($"/api/v2/players/{PlayerId}/scores/hash/{hash}/SoloStandard/9", uri.AbsolutePath);
                        Assert.AreEqual(IsV3 ? "?realmId=2" : "?realmId=1", uri.Query);
                        return Json(V3Score(index));
                    case Leaderboard.AccSaber:
                        Assert.AreEqual($"/v1/users/{PlayerId}/scores/by-hash/{hash}", uri.AbsolutePath);
                        Assert.AreEqual("?difficulty=EXPERT_PLUS&characteristic=Standard", uri.Query);
                        return Json(AccScore(index));
                    default:
                        throw new AssertFailedException($"Unexpected request: {uri}");
                }
            }

            private static object BeatLeaderDifficulty => new { value = 9, modeName = "Standard", status = 3 };
            private int AccIndex(int i) => poolId == "overall" ? i / Categories.Length : i;
            private double WeightedAp(int i) => Math.Round(points[i] * AccWeight(AccIndex(i)), 6);
            private int ScoreId(int i) => (ChangeHead && i == 0) || i == improvedIndex ? ScoreCount + 1 : i + 1;
            // The most recent ten and the top ten deliberately have no maps in common.
            private DateTime ScoreTime(int i) => i == improvedIndex ? Epoch.AddDays(1) : Epoch.AddSeconds(i);

            private object AccScore(int i) => new
            {
                id = ScoreId(i).ToString(), userId = PlayerId, active = true, ap = points[i], weightedAp = WeightedAp(i),
                songHash = Hash(i), difficulty = "EXPERT_PLUS", characteristic = "Standard", timeSet = ScoreTime(i),
                categoryId = poolId == "overall" ? Categories[i % Categories.Length] : poolId
            };

            // Sigmoid parameters from the AccSaber weighting contract.
            private static double AccWeight(int i)
            {
                double shift = (0.1 * Math.Exp(0.4 * 15) - 1) / 0.9;
                return (1 + 1 / shift) / (1 + Math.Exp(0.4 * i) / shift);
            }

            private static HttpResponseMessage Json(object value) => new(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonConvert.SerializeObject(value), Encoding.UTF8, "application/json")
            };
        }
    }
}
