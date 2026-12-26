namespace PPPredictor.Core.DataType
{
    public class PPPScoreSetData
    {
        public string leaderboardName;
        public string userId;
        public int context;
        public string hash;
        public double? pp;
        public long? score;
        public long? scoreId;

        [Newtonsoft.Json.JsonProperty]
        internal System.DateTime RegisteredAtUtc;
    }
}
