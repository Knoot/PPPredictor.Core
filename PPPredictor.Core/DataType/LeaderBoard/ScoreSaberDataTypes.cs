using System.Collections.Generic;
using Newtonsoft.Json;

namespace PPPredictor.Core.DataType.LeaderBoard
{
    internal class ScoreSaberDataTypes
    {
#pragma warning disable IDE1006 // Naming Styles; api dictates them...
        public class ScoreSaberPlayerList
        {
            public List<ScoreSaberPlayer> players { get; set; }

            public ScoreSaberPlayerList()
            {
                players = new List<ScoreSaberPlayer>();
            }
        }

        public class ScoreSaberPlayer
        {
            public string country { get; set; }
            [Newtonsoft.Json.JsonProperty(Required = Newtonsoft.Json.Required.Always)]
            public double pp { get; set; }
            public double rank { get; set; }
            public double countryRank { get; set; }
        }

        public class ScoreSaberPlayerScoreList
        {
            [JsonProperty(Required = Required.Always)]
            public List<ScoreSaberPlayerScore> playerScores { get; set; }
            [JsonProperty(Required = Required.Always)]
            public ScoreSaberScoreListMetadata metadata { get; set; }
        }

        public class ScoreSaberScoreListMetadata
        {
            [JsonProperty(Required = Required.Always)]
            public double total { get; set; }
            [JsonProperty(Required = Required.Always)]
            public double page { get; set; }
            [JsonProperty(Required = Required.Always)]
            public double itemsPerPage { get; set; }
        }

        public class ScoreSaberPlayerScore
        {
            [JsonProperty(Required = Required.Always)]
            public ScoreSaberScore score { get; set; } = new ScoreSaberScore();
            public ScoreSaberLeaderboardInfo leaderboard { get; set; } = new ScoreSaberLeaderboardInfo();
        }

        public class ScoreSaberLeaderboardInfo
        {
            public double stars { get; set; }
            public bool ranked { get; set; }
            public string songHash { get; set; }
            public ScoreSaberDifficulty difficulty { get; set; } = new ScoreSaberDifficulty();
        }

        public class ScoreSaberDifficulty
        {
            public double difficulty { get; set; }
            public string gameMode { get; set; }
        }

        public class ScoreSaberScore
        {
            public long? id { get; set; }
            public long? baseScore { get; set; }
            [JsonProperty(Required = Required.Always)]
            public double pp { get; set; }
            public System.DateTimeOffset timeSet { get; set; }
        }
#pragma warning restore IDE1006 // Naming Styles; api dictates them...
    }
}
