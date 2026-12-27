using PPPredictor.Core.DataType.Score;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using static PPPredictor.Core.DataType.LeaderBoard.AccSaberDataTypes;
using static PPPredictor.Core.DataType.LeaderBoard.BeatLeaderDataTypes;
using static PPPredictor.Core.DataType.LeaderBoard.HitBloqDataTypes;
using static PPPredictor.Core.DataType.LeaderBoard.ScoreSaberDataTypes;

namespace UnitTests.Data
{
    [TestClass]
    public class TestPPPScoreCollection
    {
        [TestMethod]
        public void DefaultConstructor()
        {
            PPPScoreCollection pPPScoreCollection = new PPPScoreCollection();
            Assert.IsNotNull(pPPScoreCollection.LsPPPScore, "LsPPPScore should exist");
            Assert.IsTrue(pPPScoreCollection.LsPPPScore.Count == 0, "LsPPPScore should be empty");
            Assert.IsTrue(pPPScoreCollection.Page == -1, "Page should be -1");
            Assert.IsTrue(pPPScoreCollection.ItemsPerPage == -1, "ItemsPerPage should be -1");
            Assert.IsTrue(pPPScoreCollection.Total == -1, "Total should be -1");
        }

        [TestMethod]
        public void ScoreSaberPlayerScoreListConstructor()
        {
            ScoreSaberPlayerScoreList scoreList = new ScoreSaberPlayerScoreList();
            scoreList.metadata = new ScoreSaberScoreListMetadata();
            scoreList.metadata.page = 1;
            scoreList.metadata.itemsPerPage = 2;
            scoreList.metadata.total = 3;
            scoreList.playerScores = new List<ScoreSaberPlayerScore>
            {
                new ScoreSaberPlayerScore { leaderboard = new ScoreSaberLeaderboardInfo { songHash = "FIRST",
                    difficulty = new ScoreSaberDifficulty { gameMode = "SoloStandard", difficulty = 9 } } },
                new ScoreSaberPlayerScore { leaderboard = new ScoreSaberLeaderboardInfo { songHash = "SECOND",
                    difficulty = new ScoreSaberDifficulty { gameMode = "SoloStandard", difficulty = 9 } } }
            };
            PPPScoreCollection pPPScoreCollection = new PPPScoreCollection(scoreList);
            Assert.IsNotNull(pPPScoreCollection.LsPPPScore, "LsPPPScore should exist");
            Assert.IsTrue(pPPScoreCollection.LsPPPScore.Count == scoreList.playerScores.Count, "LsPPPScore length should match");
            Assert.IsTrue(pPPScoreCollection.Page == 1, "Page should be 1");
            Assert.IsTrue(pPPScoreCollection.ItemsPerPage == 2, "ItemsPerPage should be 2");
            Assert.IsTrue(pPPScoreCollection.Total == 3, "Total should be 3");
        }

        [TestMethod]
        public void BeatLeaderPlayerScoreListConstructor()
        {
            BeatLeaderPlayerScoreList scoreList = new BeatLeaderPlayerScoreList();
            scoreList.metadata = new BeatLeaderPlayerScoreListMetaData();
            scoreList.metadata.page = 1;
            scoreList.metadata.itemsPerPage = 2;
            scoreList.metadata.total = 3;
            scoreList.data = new List<BeatLeaderPlayerScore>
            {
                new BeatLeaderPlayerScore { leaderboard = new BeatLeaderLeaderboard { song = new BeatLeaderSong { hash = "FIRST" },
                    difficulty = new BeatLeaderDifficulty { modeName = "Standard", value = 9, status = 3 } } },
                new BeatLeaderPlayerScore { leaderboard = new BeatLeaderLeaderboard { song = new BeatLeaderSong { hash = "SECOND" },
                    difficulty = new BeatLeaderDifficulty { modeName = "Standard", value = 9, status = 0 } } }
            };
            PPPScoreCollection pPPScoreCollection = new PPPScoreCollection(scoreList);
            Assert.IsNotNull(pPPScoreCollection.LsPPPScore, "LsPPPScore should exist");
            Assert.IsTrue(pPPScoreCollection.LsPPPScore.Count == scoreList.data.Count, "LsPPPScore length should match");
            Assert.IsTrue(pPPScoreCollection.Page == 1, "Page should be 1");
            Assert.IsTrue(pPPScoreCollection.ItemsPerPage == 2, "ItemsPerPage should be 2");
            Assert.IsTrue(pPPScoreCollection.Total == 3, "Total should be 3");
        }

        [DataTestMethod]
        [DataRow("data[0].pp", true)]
        [DataRow("metadata.total", true)]
        [DataRow("data[0].leaderboard.difficulty.status", false)]
        public void BeatLeaderRejectsMissingScoreOrMetadataFields(string path, bool requiredInJson)
        {
            var json = JObject.Parse("""
                {"data":[{"pp":0,"leaderboard":{"song":{"hash":"MAP"},"difficulty":{"modeName":"Standard","value":9,"status":0}}}],
                 "metadata":{"page":1,"itemsPerPage":100,"total":1}}
                """);
            Assert.AreEqual(0d, new PPPScoreCollection(json.ToObject<BeatLeaderPlayerScoreList>()!).LsPPPScore.Single().Pp);
            json.SelectToken(path, errorWhenNoMatch: true)!.Parent!.Remove();
            if (requiredInJson)
                Assert.ThrowsException<JsonSerializationException>(() => json.ToObject<BeatLeaderPlayerScoreList>());
            else
                Assert.ThrowsException<InvalidOperationException>(() => new PPPScoreCollection(json.ToObject<BeatLeaderPlayerScoreList>()!));
        }

        [TestMethod]
        public void HitBloqScoresConstructor()
        {
            List<HitBloqScores> scoreList = new List<HitBloqScores>
            {
                new HitBloqScores { song_id = "TOP_ep_s", cr_received = 100 },
                new HitBloqScores { song_id = "LOW_ex_s", cr_received = 80 }
            };
            PPPScoreCollection pPPScoreCollection = new PPPScoreCollection(scoreList, 1);
            Assert.IsNotNull(pPPScoreCollection.LsPPPScore, "LsPPPScore should exist");
            Assert.IsTrue(pPPScoreCollection.LsPPPScore.Count == scoreList.Count, "LsPPPScore length should match");
            Assert.IsTrue(pPPScoreCollection.Page == 1, "Page should be 1");
            Assert.IsTrue(pPPScoreCollection.ItemsPerPage == 10, "ItemsPerPage should be 2");
            Assert.IsTrue(pPPScoreCollection.Total == 11, "Total should be 11");
            pPPScoreCollection = new PPPScoreCollection(new List<HitBloqScores>(), 1);
            Assert.IsTrue(pPPScoreCollection.Total == 0, "Total should be 0");
        }

        [TestMethod]
        public void AccSaberScoresConstructor()
        {
            List<AccSaberScores> scoreList = new List<AccSaberScores>
            {
                new AccSaberScores()
                {
                    timeSet = new DateTime(1970,1,1)
                },
                new AccSaberScores()
                {
                    timeSet = new DateTime(1970,1,1)
                }
            };
            PPPScoreCollection pPPScoreCollection = new PPPScoreCollection(scoreList, 1);
            Assert.IsNotNull(pPPScoreCollection.LsPPPScore, "LsPPPScore should exist");
            Assert.IsTrue(pPPScoreCollection.LsPPPScore.Count == scoreList.Count, "LsPPPScore length should match");
            Assert.IsTrue(pPPScoreCollection.Page == 1, "Page should be 1");
            Assert.IsTrue(pPPScoreCollection.ItemsPerPage == 10, "ItemsPerPage should be 2");
            Assert.IsTrue(pPPScoreCollection.Total == 11, "Total should be 11");
            pPPScoreCollection = new PPPScoreCollection(new List<AccSaberScores>(), 1);
            Assert.IsTrue(pPPScoreCollection.Total == 0, "Total should be 0");
        }
    }
}
