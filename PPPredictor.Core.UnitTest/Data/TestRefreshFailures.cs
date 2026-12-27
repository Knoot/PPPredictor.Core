using System.Net;
using System.Net.Http;
using PPPredictor.Core;
using PPPredictor.Core.API;
using PPPredictor.Core.Calculator;
using PPPredictor.Core.DataType;
using PPPredictor.Core.DataType.MapPool;
using PPPredictor.Core.DataType.Score;
using PPPredictor.Core.Interface;
using PPPredictor.Core.UnitTest.MockService;
using static PPPredictor.Core.DataType.Enums;
using static PPPredictor.Core.DataType.LeaderBoard.HitBloqDataTypes;
using static PPPredictor.Core.DataType.LeaderBoard.ScoreSaberDataTypes;

namespace UnitTests.Data
{
    [TestClass]
    public class TestRefreshFailures
    {
        private sealed class Handler : HttpMessageHandler
        {
            internal Func<HttpRequestMessage, HttpResponseMessage> Respond = _ => new HttpResponseMessage(HttpStatusCode.OK);
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
                => Task.FromResult(Respond(request));
        }

        private static HttpResponseMessage Json(string json) => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) };
        private const string AccSaberScore = """
            {"id":"score-1","songHash":"HASH","difficulty":"EXPERT_PLUS","categoryId":"tech-id","ap":100}
            """;
        private const string AccSaberCategories = """[{"id":"tech-id","code":"TECH","name":"Tech"}]""";

        [TestMethod]
        public async Task ConfirmedMissingMapIsNotAServerFailure()
        {
            var handler = new Handler { Respond = _ => new HttpResponseMessage(HttpStatusCode.NotFound) };
            using var client = new HttpClient(handler) { BaseAddress = new Uri("https://example.test/") };
            Assert.IsNull(await NetworkUtil.GetDataAsync<List<int>>(client, Leaderboard.ScoreSaber, "test", "map", allowNotFound: true));
            handler.Respond = _ => new HttpResponseMessage(HttpStatusCode.Unauthorized);
            await Assert.ThrowsExceptionAsync<HttpRequestException>(() => NetworkUtil.GetDataAsync<List<int>>(
                client, Leaderboard.ScoreSaber, "test", "map", allowNotFound: true));
        }

        [TestMethod]
        public async Task AccSaberEmptyCategoriesRecoverWithoutRestart()
        {
            var now = DateTime.UtcNow;
            int calls = 0;
            var handler = new Handler { Respond = _ => { calls++; return Json("[]"); } };
            using var client = new HttpClient(handler);
            var api = new AccSaberApi(client, () => now);
            await Assert.ThrowsExceptionAsync<InvalidOperationException>(() => api.GetAccSaberMapPools());
            handler.Respond = _ => { calls++; return Json("[{\"id\":\"tech-id\",\"code\":\"TECH\",\"name\":\"Tech\"}]"); };
            await Assert.ThrowsExceptionAsync<InvalidOperationException>(() => api.GetAccSaberMapPools());
            Assert.AreEqual(1, calls);
            now = now.AddSeconds(15);
            Assert.AreEqual("tech", (await api.GetAccSaberMapPools()).Single().categoryName);
            Assert.AreEqual(2, calls);
        }

        [DataTestMethod]
        [DataRow(401, 1)]
        [DataRow(404, 1)]
        [DataRow(429, 3)]
        [DataRow(503, 3)]
        public async Task RetriesAreBoundedAndOnlyForTransientErrors(int status, int expectedCalls)
        {
            int calls = 0;
            using var client = new HttpClient(new Handler
            {
                Respond = _ => { calls++; return new HttpResponseMessage((HttpStatusCode)status); }
            }) { BaseAddress = new Uri("https://example.test/") };
            await Assert.ThrowsExceptionAsync<HttpRequestException>(() => NetworkUtil.GetDataAsync<List<int>>(client, Leaderboard.ScoreSaber, "test", "scores"));
            Assert.AreEqual(expectedCalls, calls);
        }

        [TestMethod]
        public async Task TransientFailureCanRecoverWithinOneRequest()
        {
            int calls = 0;
            using var client = new HttpClient(new Handler
            {
                Respond = _ => ++calls == 1 ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) : Json("[]")
            }) { BaseAddress = new Uri("https://example.test/") };
            var result = await NetworkUtil.GetDataAsync<List<int>>(client, Leaderboard.ScoreSaber, "test", "scores");
            Assert.AreEqual(2, calls);
            Assert.AreEqual(0, result.Count);
        }

        [TestMethod]
        public async Task LongRetryAfterDoesNotCauseImmediateRetry()
        {
            int calls = 0;
            using var client = new HttpClient(new Handler
            {
                Respond = _ =>
                {
                    calls++;
                    var response = new HttpResponseMessage((HttpStatusCode)429);
                    response.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromMinutes(1));
                    return response;
                }
            }) { BaseAddress = new Uri("https://example.test/") };
            await Assert.ThrowsExceptionAsync<HttpRequestException>(() => NetworkUtil.GetDataAsync<List<int>>(client, Leaderboard.ScoreSaber, "test", "scores"));
            Assert.AreEqual(1, calls);
        }

        [TestMethod]
        public async Task HttpFailureIsNotAnEmptySuccessAndNextRequestCanRecover()
        {
            var handler = new Handler { Respond = _ => new HttpResponseMessage(HttpStatusCode.Unauthorized) };
            using var client = new HttpClient(handler) { BaseAddress = new Uri("https://example.test/") };
            await Assert.ThrowsExceptionAsync<HttpRequestException>(() => NetworkUtil.GetDataAsync<List<int>>(client, Leaderboard.ScoreSaber, "test", "scores"));
            handler.Respond = _ => Json("[]");
            var scores = await NetworkUtil.GetDataAsync<List<int>>(client, Leaderboard.ScoreSaber, "test", "scores");
            Assert.AreEqual(0, scores.Count);
        }

        [DataTestMethod]
        [DataRow("")]
        [DataRow("null")]
        [DataRow("not json")]
        public async Task InvalidResponseIsNotAnEmptySuccess(string body)
        {
            using var client = new HttpClient(new Handler { Respond = _ => Json(body) }) { BaseAddress = new Uri("https://example.test/") };
            Exception? failure = null;
            try
            {
                await NetworkUtil.GetDataAsync<List<int>>(client, Leaderboard.ScoreSaber, "test", "scores");
            }
            catch (Newtonsoft.Json.JsonException ex) { failure = ex; }
            Assert.IsNotNull(failure);
        }

        [TestMethod]
        public async Task MissingProfilePpIsNotAZeroProfile()
        {
            using var client = new HttpClient(new Handler { Respond = _ => Json("{}") }) { BaseAddress = new Uri("https://example.test/") };
            await Assert.ThrowsExceptionAsync<Newtonsoft.Json.JsonSerializationException>(() =>
                NetworkUtil.GetDataAsync<ScoreSaberPlayer>(client, Leaderboard.ScoreSaber, "test", "player"));
        }

        [TestMethod]
        public void MissingScoreMetadataIsNotAnEmptyPage()
        {
            Assert.ThrowsException<InvalidOperationException>(() => new PPPScoreCollection(new ScoreSaberPlayerScoreList
            {
                metadata = new ScoreSaberScoreListMetadata(), playerScores = new List<ScoreSaberPlayerScore>()
            }));
        }

        [TestMethod]
        public async Task AccSaberDoesNotReturnFirstPageWhenNextPageFails()
        {
            using var client = new HttpClient(new Handler
            {
                Respond = request => request.RequestUri!.Query.Contains("page=0")
                    ? Json($$"""{"content":[{{AccSaberScore}}],"number":0,"size":1,"totalElements":2,"last":false}""")
                    : new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
            });
            var api = new AccSaberApi(client);
            await Assert.ThrowsExceptionAsync<HttpRequestException>(() => api.GetAllScores("123"));
        }

        [DataTestMethod]
        [DataRow(100)]
        [DataRow(1)]
        public async Task AccSaberInvalidFinalPageIsNotAnAuthoritativeHistory(int pageSize)
        {
            string body = $$"""{"content":[{{AccSaberScore}}],"number":0,"size":{{pageSize}},"totalElements":2,"last":true}""";
            using var client = new HttpClient(new Handler
            {
                Respond = request => request.RequestUri!.AbsolutePath.EndsWith("/scores") ? Json(body)
                    : Json(AccSaberCategories)
            });
            using var api = new AccSaberApi(client);
            await Assert.ThrowsExceptionAsync<InvalidOperationException>(() => api.GetAllScores("123"));
        }

        [DataTestMethod]
        [DataRow(0, false)]
        [DataRow(3, false)]
        [DataRow(3, true)]
        public async Task AccSaberRequiresDistinctRowsAndAcceptsVerifiedEmptyOrPartialLastPages(int total, bool duplicate)
        {
            string secondScore = AccSaberScore.Replace("score-1", "score-2").Replace("HASH", "MAP2");
            string lastScore = duplicate ? AccSaberScore : AccSaberScore.Replace("score-1", "score-3").Replace("HASH", "MAP3");
            using var client = new HttpClient(new Handler
            {
                Respond = request =>
                {
                    if (request.RequestUri!.AbsolutePath.EndsWith("/categories")) return Json(AccSaberCategories);
                    if (total == 0) return Json("""{"content":[],"number":0,"size":2,"totalElements":0,"last":true}""");
                    return request.RequestUri.Query.Contains("page=0")
                        ? Json($$"""{"content":[{{AccSaberScore}},{{secondScore}}],"number":0,"size":2,"totalElements":3,"last":false}""")
                        : Json($$"""{"content":[{{lastScore}}],"number":1,"size":2,"totalElements":3,"last":true}""");
                }
            });
            using var api = new AccSaberApi(client);
            if (duplicate)
                await Assert.ThrowsExceptionAsync<InvalidOperationException>(() => api.GetAllScores("123"));
            else
                Assert.AreEqual(total, (await api.GetAllScores("123")).Count);
        }

        internal sealed class EmptyHitBloqRecent : MockHitBloq, IHitBloqAPI
        {
            Task<List<HitBloqScores>> IHitBloqAPI.GetRecentScores(string userId, string poolId, int page) => Task.FromResult(new List<HitBloqScores>());
            Task<HitBloqUserId> IHitBloqAPI.GetHitBloqUserIdByUserId(string id) => Task.FromResult(new HitBloqUserId { id = 101 });
        }

        [TestMethod]
        public async Task EmptyHitBloqRecentPageKeepsExistingHistory()
        {
            var pool = new PPPMapPool { Id = "pool" };
            pool.ScoreSync.OwnerId = "101";
            pool.ScoreSync.PlatformOwnerId = "123";
            pool.LsScores.Add(new ShortScore("OLD_SOLOSTANDARD_9", 200));
            var calculator = new PPCalculatorHitBloq<EmptyHitBloqRecent>(new() { [pool.Id] = pool }, Settings());
            try
            {
                await calculator.ResolveUserIdAsync();
                Assert.IsTrue(await calculator.GetPlayerScores(pool, 10, 10));
                Assert.AreEqual(200d, pool.LsScores.Single().Pp);
                Assert.IsFalse(pool.ScoreSync.LastFetchWasComplete);
            }
            finally { calculator.Dispose(); }
        }

        private sealed class Calculator : PPCalculatorScoreSaber<MockScoreSaberApi>
        {
            internal Func<int, PPPScoreCollection> Fetch = _ => Page(1, 0);
            internal Func<PPPPlayer> Profile = () => new PPPPlayer();
            internal Calculator(PPPMapPool pool, Settings settings) : base(new Dictionary<string, PPPMapPool> { [pool.Id] = pool }, settings, _ => new PPPBeatMapInfo()) { }
            internal override Task<PPPScoreCollection> GetRecentScores(string userId, int pageSize, int page, PPPMapPool mapPool) => Task.FromResult(Fetch(page));
            internal override Task<PPPPlayer> GetPlayerInfo(long userId, PPPMapPool mapPool) => Task.FromResult(Profile());
        }

        private static Settings Settings() => new Settings(true, false, false, false, "123", PPGainCalculationType.Weighted,
            MapPoolSorting.Alphabetical, "", -7, DateTime.Now.AddHours(-1), 12);

        private static PPPScoreCollection Page(int page, int total, string? hash = null, double pp = 100, int pageSize = 1) => new PPPScoreCollection(new ScoreSaberPlayerScoreList
        {
            metadata = new ScoreSaberScoreListMetadata { page = page, itemsPerPage = pageSize, total = total },
            playerScores = hash == null ? new List<ScoreSaberPlayerScore>() : new List<ScoreSaberPlayerScore>
            {
                new ScoreSaberPlayerScore
                {
                    score = new ScoreSaberScore { pp = pp, timeSet = DateTimeOffset.UtcNow },
                    leaderboard = new ScoreSaberLeaderboardInfo
                    {
                        songHash = hash,
                        difficulty = new ScoreSaberDifficulty { gameMode = "SoloStandard", difficulty = 9 }
                    }
                }
            }
        });

        [DataTestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public async Task IncrementalRefreshPreservesPersonalBestOnIncompleteResponse(bool missingPp)
        {
            var pool = new PPPMapPool { DtLastScoreSet = DateTimeOffset.UtcNow.AddDays(1) };
            pool.LsScores.Add(new ShortScore("OLD_SOLOSTANDARD_9", 200));
            var calculator = new Calculator(pool, Settings());
            var snapshot = pool.LsScores;
            var timestamp = pool.DtLastScoreSet;
            calculator.Fetch = _ => missingPp
                ? new PPPScoreCollection(Newtonsoft.Json.JsonConvert.DeserializeObject<ScoreSaberPlayerScoreList>(
                    """
                    {"metadata":{"page":1,"itemsPerPage":1,"total":2},"playerScores":[{"score":{"timeSet":"2020-01-01T00:00:00Z"},"leaderboard":{"songHash":"OLD","difficulty":{"gameMode":"SoloStandard","difficulty":9}}}]}
                    """)!)
                : Page(1, 3, "OLD", 0, pageSize: 2);

            Assert.IsFalse(await calculator.GetPlayerScores(pool, 2, 100, fetchOnePage: true));
            Assert.AreSame(snapshot, pool.LsScores);
            Assert.AreEqual(200d, pool.LsScores.Single().Pp);
            Assert.AreEqual(timestamp, pool.DtLastScoreSet);
            Assert.IsTrue(pool.ScoreRefreshFailed);
        }

        [DataTestMethod]
        [DataRow(false, 1)]
        [DataRow(false, 2)]
        [DataRow(true, 1)]
        [DataRow(true, 2)]
        public async Task FailedPageDoesNotCommitPartialScores(bool hasCache, int failedPage)
        {
            var pool = new PPPMapPool();
            if (hasCache) pool.LsScores.Add(new ShortScore("OLD_SOLOSTANDARD_9", 200));
            var calculator = new Calculator(pool, Settings());
            var originalList = pool.LsScores;
            var originalTimestamp = pool.DtLastScoreSet;
            double originalSum = pool.LsScores.LastOrDefault()?.WeightedSum ?? 0;
            calculator.Fetch = page => page == failedPage ? PPPScoreCollection.Failed() : Page(page, 2, "NEW" + page);

            await calculator.GetPlayerScores(pool, 1, 1);
            Assert.AreSame(originalList, pool.LsScores);
            Assert.AreEqual(hasCache ? 1 : 0, pool.LsScores.Count);
            Assert.AreEqual(originalTimestamp, pool.DtLastScoreSet);
            Assert.AreEqual(originalSum, pool.LsScores.LastOrDefault()?.WeightedSum ?? 0);
            Assert.AreEqual(hasCache, pool.HasScoreDataFetched);
            Assert.IsTrue(pool.ScoreRefreshFailed);

            calculator.Fetch = page => Page(page, 2, "NEW" + page);
            await calculator.GetPlayerScores(pool, 1, 1);
            Assert.AreEqual(2, pool.LsScores.Count, "A successful complete response replaces old scores, including deletions.");
            Assert.IsTrue(pool.HasScoreDataFetched);
            Assert.IsFalse(pool.ScoreRefreshFailed);
        }

        [DataTestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public async Task SuccessfulEmptyScoresAreLoaded(bool hasCache)
        {
            var pool = new PPPMapPool();
            if (hasCache) pool.LsScores.Add(new ShortScore("OLD_SOLOSTANDARD_9", 200));
            var calculator = new Calculator(pool, Settings());
            Assert.IsTrue(await calculator.GetPlayerScores(pool, 1, 1));
            Assert.IsTrue(pool.HasScoreDataFetched);
            Assert.IsFalse(pool.ScoreRefreshFailed);
            Assert.AreEqual(0, pool.LsScores.Count);
        }

        [DataTestMethod]
        [DataRow(100d)]
        [DataRow(0d)]
        public async Task IncrementalFetchAppliesDecreasesAndUnrankingDespiteTimestampCutoff(double pp)
        {
            var pool = new PPPMapPool { DtLastScoreSet = DateTimeOffset.UtcNow.AddDays(1) };
            pool.LsScores.Add(new ShortScore("OLD_SOLOSTANDARD_9", 200));
            pool.LsScores.Add(new ShortScore("KEEP_SOLOSTANDARD_9", 50));
            var calculator = new Calculator(pool, Settings()) { Fetch = _ => Page(1, 10, "OLD", pp) };
            Assert.IsTrue(await calculator.GetPlayerScores(pool, 1, 1));
            Assert.IsTrue(pool.LsScores.Any(x => x.Searchstring == "KEEP_SOLOSTANDARD_9"));
            Assert.AreEqual(pp > 0 ? 2 : 1, pool.LsScores.Count);
            if (pp > 0) Assert.AreEqual(pp, pool.LsScores.Single(x => x.Searchstring == "OLD_SOLOSTANDARD_9").Pp);
            Assert.IsFalse(pool.ScoreSync.LastFetchWasComplete);
        }

        [TestMethod]
        public async Task ForcedFullRefreshAcceptsDecreasedAndDeletedScoresDespiteOldTimestamps()
        {
            var pool = new PPPMapPool { HasScoreDataFetched = true, ScoresRequireRefresh = true,
                DtLastScoreSet = DateTimeOffset.UtcNow.AddDays(1) };
            pool.LsScores.Add(new ShortScore("OLD_SOLOSTANDARD_9", 200));
            pool.LsScores.Add(new ShortScore("DELETED_SOLOSTANDARD_9", 300));
            var calculator = new Calculator(pool, Settings());
            int pages = 0;
            calculator.Fetch = page => { pages++; return Page(page, 2, page == 1 ? "OLD" : "NEW"); };
            Assert.IsTrue(await calculator.GetPlayerScores(pool, 1, 1, fetchOnePage: true, forceFullRefresh: true));
            Assert.AreEqual(2, pages);
            Assert.AreEqual(2, pool.LsScores.Count);
            Assert.AreEqual(100, pool.LsScores.Single(x => x.Searchstring == "OLD_SOLOSTANDARD_9").Pp);
            Assert.IsFalse(pool.LsScores.Any(x => x.Searchstring == "DELETED_SOLOSTANDARD_9"));
            Assert.IsFalse(pool.ScoresRequireRefresh);
        }

        [TestMethod]
        public async Task FailedFullRefreshRetainsScoresAndInvalidationAcrossSave()
        {
            var pool = new PPPMapPool { ScoresRequireRefresh = true };
            pool.CurveInfo = new PPPredictor.Core.DataType.Curve.CurveInfo(CurveType.ScoreSaber);
            pool.LsScores.Add(new ShortScore("OLD_SOLOSTANDARD_9", 200));
            var calculator = new Calculator(pool, Settings()) { Fetch = _ => PPPScoreCollection.Failed() };
            Assert.IsFalse(await calculator.GetPlayerScores(pool, 1, 1, forceFullRefresh: true));
            Assert.AreEqual(200, pool.LsScores.Single().Pp);
            Assert.IsTrue(pool.ScoresRequireRefresh);
            var saved = Newtonsoft.Json.JsonConvert.SerializeObject(pool);
            Assert.IsTrue(Newtonsoft.Json.JsonConvert.DeserializeObject<PPPMapPool>(saved)!.ScoresRequireRefresh);
        }

        [DataTestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public async Task FailedProfilePreservesPlayerSessionAndResetTime(bool throws)
        {
            var current = new PPPPlayer { Pp = 500, Rank = 100 };
            var session = new PPPPlayer { Pp = 400, Rank = 110 };
            var pool = new PPPMapPool { CurrentPlayer = current, SessionPlayer = session };
            var settings = Settings();
            var resetTime = settings.LastSessionReset;
            var calculator = new Calculator(pool, settings) { Profile = () => throws ? throw new HttpRequestException("offline") : new PPPPlayer(true) };
            await calculator.UpdatePlayer(pool, true);
            Assert.AreSame(current, pool.CurrentPlayer);
            Assert.AreSame(session, pool.SessionPlayer);
            Assert.AreEqual(resetTime, settings.LastSessionReset);
            Assert.IsTrue(pool.ProfileRefreshFailed);

            calculator.Profile = () => new PPPPlayer { Pp = 600 };
            await calculator.UpdatePlayer(pool, false);
            Assert.AreEqual(600d, pool.CurrentPlayer.Pp);
            Assert.AreSame(session, pool.SessionPlayer);
            Assert.IsFalse(pool.ProfileRefreshFailed);
        }

        [TestMethod]
        public async Task SuccessfulZeroProfileIsNotAnError()
        {
            var pool = new PPPMapPool { CurrentPlayer = new PPPPlayer { Pp = 100 } };
            await new Calculator(pool, Settings()).UpdatePlayer(pool, false);
            Assert.AreEqual(0d, pool.CurrentPlayer.Pp);
            Assert.IsFalse(pool.ProfileRefreshFailed);
            Assert.AreSame(pool.CurrentPlayer, pool.SessionPlayer);
        }
    }
}
