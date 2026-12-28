using PPPredictor.Core.API;
using PPPredictor.Core.Calculator;
using PPPredictor.Core.DataType;
using PPPredictor.Core.DataType.BeatSaberEncapsulation;
using PPPredictor.Core.DataType.Score;
using PPPredictor.Core.UnitTest.MockService;
using static PPPredictor.Core.API.ScoreSaberV3Api;
using static PPPredictor.Core.DataType.Enums;
using static PPPredictor.Core.DataType.LeaderBoard.ScoreSaberDataTypes;

namespace PPPredictor.Core.UnitTest.Data
{
    [TestClass]
    public class TestImprovePreview
    {
        [TestMethod]
        public void PreviewBoundsWeightedGainAndRequiresEvidenceForMissingBest()
        {
            const double decay = 0.965;
            var full = Enumerable.Range(0, 600).Select(i => new ShortScore($"map{i}", 600 - i * .5)).ToList();
            var prefix = full.Take(400).ToArray();
            var preview = new ImproveScorePreview(prefix, i => Math.Pow(decay, i), prefix.Last().Pp);
            double WeightedTotal(IEnumerable<double> scores) =>
                scores.OrderByDescending(x => x).Select((pp, i) => pp * Math.Pow(decay, i)).Sum();
            double before = WeightedTotal(full.Select(x => x.Pp));

            Assert.IsNull(preview.CaptureGain("map450"));
            Assert.IsNull(preview.CaptureGain("new"));
            preview.SetBest("map450", full[450].Pp);
            preview.SetBest("new", 0);
            preview.SetBest("contradiction", 600);
            Assert.IsNull(preview.CaptureGain("contradiction"));
            foreach (string key in new[] { "MAP10", "MAP399", "MAP450", "NEW" })
            {
                double old = full.SingleOrDefault(x => x.Searchstring == key)?.Pp ?? 0;
                var evaluate = preview.CaptureGain(key);
                Assert.IsNotNull(evaluate);
                foreach (double raw in new[] { 370d, 401d, 500d, 600d, 610d })
                {
                    var after = full.Where(x => x.Searchstring != key).Select(x => x.Pp).Append(Math.Max(old, raw));
                    double exact = WeightedTotal(after) - before;
                    Assert.AreEqual(exact, evaluate(raw), prefix.Last().Pp * Math.Pow(decay, prefix.Length) + 1e-9);
                }
            }
        }

        private sealed class PreviewApi : MockScoreSaberApi, IScoreSaberTopScores, IScoreSaberV3Api
        {
            internal static TaskCompletionSource<bool> BackgroundEntered = null!;
            internal static int BestRequests;
            internal static int BackgroundPage;
            internal static double Scale;

            public async Task<ScoreSaberPlayerScoreList> GetTopScores(string id, int page)
            {
                if (page == BackgroundPage)
                {
                    BackgroundEntered.TrySetResult(true);
                    await Task.Delay(Timeout.Infinite, NetworkUtil.RequestCancellation);
                }
                const int count = 100;
                return new ScoreSaberPlayerScoreList
                {
                    metadata = new ScoreSaberScoreListMetadata { page = page, itemsPerPage = count, total = 700 },
                    playerScores = Enumerable.Range((page - 1) * count, count)
                        .Select(i => new ScoreSaberPlayerScore
                        {
                            score = new ScoreSaberScore { pp = (350 - i * .1) * Scale },
                            leaderboard = new ScoreSaberLeaderboardInfo { songHash = $"MAP{i}",
                                difficulty = new ScoreSaberDifficulty { difficulty = 9, gameMode = "SoloStandard" } }
                        }).ToList()
                };
            }

            public Task<T> GetV3<T>(string path, bool allowNotFound) where T : new()
            {
                Assert.IsTrue(allowNotFound);
                Assert.AreEqual("players/123/scores/hash/MISSING/SoloStandard/9?realmId=1", path);
                BestRequests++;
                return Task.FromResult((T)(object)new Score { Id = 1, Player = new Player { Id = "123" }, PP = 270 * Scale,
                    PlayOutcome = "CLEAR", PersonalBest = true });
            }
        }

        [DataTestMethod]
        [DataRow(0.01, 4)]
        [DataRow(1.0, 5)]
        [DataRow(5.0, 6)]
        [DoNotParallelize]
        public async Task SortedSyncPublishesAtTheBoundAndLoadsTheSelectedBestBeforeBackgroundFinishes(double scale, int backgroundPage)
        {
            PreviewApi.BackgroundEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
            PreviewApi.BestRequests = 0;
            PreviewApi.Scale = scale;
            PreviewApi.BackgroundPage = backgroundPage;
            var settings = new Settings(true, false, false, false, "123",
                PPGainCalculationType.Weighted, MapPoolSorting.Alphabetical, "123", 7, DateTime.UtcNow, 12);
            var instance = await CalculatorInstance.CreateAsyncMock<PreviewApi, MockBeatLeader, MockHitBloq, MockAccSaber>(
                settings, new(), _ => throw new AssertFailedException());
            using var gameplay = new CancellationTokenSource();
            try
            {
                const Leaderboard board = Leaderboard.ScoreSaber;
                const string pool = "-1";
                instance.RequestFullScoreSync(board, pool, FullScoreSyncReason.MissingCache);
                var sync = instance.SynchronizeScores(board, pool, gameplay.Token, prepareImproveTargets: true);
                await PreviewApi.BackgroundEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
                Assert.IsFalse(sync.IsCompleted);
                Assert.IsFalse(instance.HasScoreDataForPPGain(board, pool));
                var map = new PPPBeatMapInfo("MISSING",
                    new BeatmapKey { difficulty = BeatMapDifficulty.ExpertPlus, serializedName = "Standard" })
                    { SelectedMapSearchString = "MISSING_SOLOSTANDARD_9" };
                var missing = instance.CaptureImprovePreview(board, pool, map);
                Assert.IsNotNull(missing.Snapshot);
                Assert.IsNull(missing.Gain);
                Assert.IsFalse(missing.BestKnown);

                await instance.FetchImprovePersonalBest(board, pool, map, missing.Snapshot, gameplay.Token)
                    .WaitAsync(TimeSpan.FromSeconds(5));
                await instance.FetchImprovePersonalBest(board, pool, map, missing.Snapshot, gameplay.Token);
                var known = instance.CaptureImprovePreview(board, pool, map);
                Assert.IsTrue(known.BestKnown);
                Assert.IsNotNull(known.Gain);
                Assert.AreEqual(0, known.Gain(269 * scale));
                Assert.IsTrue(known.Gain(1000 * scale) > 1);
                Assert.AreEqual(1, PreviewApi.BestRequests);
                Assert.IsFalse(sync.IsCompleted);

                gameplay.Cancel();
                try
                {
                    await sync;
                    Assert.Fail("Entering gameplay must cancel the background score request.");
                }
                catch (OperationCanceledException) { }
                Assert.IsFalse(instance.HasScoreDataForPPGain(board, pool));
                Assert.IsTrue(instance.HasImprovePreview(board, pool));
                Assert.AreEqual(FullScoreSyncReason.MissingCache, instance.GetPendingFullSyncs().Single().Reason);
            }
            finally
            {
                gameplay.Cancel();
                await instance.ShutdownAsync();
            }
        }
    }
}
