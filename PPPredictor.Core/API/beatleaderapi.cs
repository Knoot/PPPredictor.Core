using PPPredictor.Core.Interface;
using System;
using System.Diagnostics.CodeAnalysis;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading.Tasks;
using static PPPredictor.Core.DataType.LeaderBoard.BeatLeaderDataTypes;

namespace PPPredictor.Core.API
{
    [ExcludeFromCodeCoverage]
    class BeatleaderAPI : IBeatLeaderAPI, IDisposable
    {
        private static readonly string baseUrl = "https://api.beatleader.com";
        private readonly HttpClient client;
        public void Dispose() { client.Dispose(); }

        public BeatleaderAPI() : this(new HttpClient())
        {
        }

        internal BeatleaderAPI(HttpClient client)
        {
            this.client = client;
            client.DefaultRequestHeaders.Accept.Clear();
            client.DefaultRequestHeaders.Add("User-Agent", "PPPredictor");
            client.DefaultRequestHeaders.Accept.Add(
                new MediaTypeWithQualityHeaderValue("application/json"));
            client.BaseAddress = new Uri(baseUrl);
        }

        public async Task<BeatLeaderEventList> GetEvents()
        {
            return await NetworkUtil.GetDataAsync<BeatLeaderEventList>(client, DataType.Enums.Leaderboard.BeatLeader, "GetEvents", $"/events?count=10000&sortBy=date&order=desc");
        }

        public async Task<BeatLeaderSong> GetSongByHash(string hash)
        {
            return await NetworkUtil.GetDataAsync<BeatLeaderSong>(client, DataType.Enums.Leaderboard.BeatLeader, "GetSongByHash", $"/map/hash/{hash}", allowNotFound: true);
        }

        public async Task<BeatLeaderPlayer> GetPlayer(long userId, long leaderboardContextId)
        {
            return await NetworkUtil.GetDataAsync<BeatLeaderPlayer>(client, DataType.Enums.Leaderboard.BeatLeader, "GetPlayer", $"/player/{userId}?stats=true&leaderboardContext={leaderboardContextId}");
        }

        public async Task<BeatLeaderPlayerList> GetPlayerForEvent(string eventId, string userName)
        {
            return await NetworkUtil.GetDataAsync<BeatLeaderPlayerList>(client, DataType.Enums.Leaderboard.BeatLeader, "GetPlayerForEvent", $"/event/{eventId}/players?search={Uri.EscapeDataString(userName)}");
        }

        public async Task<BeatLeaderPlayerScoreList> GetPlayerScores(string userId, string sortBy, string order, int page, int count, long leaderboardContextId, long? eventId = null)
        {
            string requestUrl = $"/player/{userId}/scores?sortBy={sortBy}&order={order}&page={page}&count={count}&leaderboardContext={leaderboardContextId}";
            if (eventId.GetValueOrDefault() > 0)
            {
                requestUrl = $"/player/{userId}/scores?sortBy={sortBy}&order={order}&page={page}&count={count}&eventId={eventId}";
            }
            return await NetworkUtil.GetDataAsync<BeatLeaderPlayerScoreList>(client, DataType.Enums.Leaderboard.BeatLeader, "GetPlayerScores", requestUrl);
        }

        internal Task<BeatLeaderPlayerScoreList> GetRankedTopScores(string userId, int page, long context) =>
            NetworkUtil.GetDataAsync<BeatLeaderPlayerScoreList>(client, DataType.Enums.Leaderboard.BeatLeader, "GetRankedTopScores",
                $"/player/{userId}/scores?sortBy=pp&order=desc&page={page}&count=100&leaderboardContext={context}&type=ranked");

        internal async Task<double?> GetPersonalBest(string userId, DataType.PPPBeatMapInfo map, long context)
        {
            string hash = Uri.EscapeDataString(map.CustomLevelHash);
            string difficulty = Uri.EscapeDataString(map.BeatmapKey.difficulty.ToString());
            string mode = Uri.EscapeDataString(map.BeatmapKey.serializedName);
            var score = await NetworkUtil.GetDataAsync<BeatLeaderAddressedScore>(client, DataType.Enums.Leaderboard.BeatLeader,
                "GetPersonalBest", $"/score/{context}/{userId}/{hash}/{difficulty}/{mode}", allowNotFound: true);
            if (score == null) return 0;
            if (score.playerId != userId || !string.Equals(score.song?.hash, map.CustomLevelHash, StringComparison.OrdinalIgnoreCase)
                || score.difficulty?.value != (int)map.BeatmapKey.difficulty
                || !string.Equals(score.difficulty.modeName, map.BeatmapKey.serializedName, StringComparison.OrdinalIgnoreCase)
                || !(score.pp >= 0) || double.IsInfinity(score.pp))
                throw new InvalidOperationException("Invalid BeatLeader personal best.");
            return score.pp;
        }

        public async Task<BeatLeaderPlayerList> GetPlayersInLeaderboard(string sortBy, int page, int? count, string order, long leaderboardContextId)
        {
            return await NetworkUtil.GetDataAsync<BeatLeaderPlayerList>(client, DataType.Enums.Leaderboard.BeatLeader, "GetPlayersInLeaderboard", $"players?sortBy={sortBy}&page={page}&count={count}&order={order}&mapsType=ranked&friends=false&leaderboardContext={leaderboardContextId}");
        }

        public async Task<BeatLeaderPlayerList> GetPlayersInEventLeaderboard(string eventId, string sortBy, int page, int? count, string order)
        {
            return await NetworkUtil.GetDataAsync<BeatLeaderPlayerList>(client, DataType.Enums.Leaderboard.BeatLeader, "GetPlayersInEventLeaderboard", $"event/{eventId}/players?sortBy={sortBy}&page={page}&count={count}&order={order}");
        }

        public async Task<BeatLeaderPlayListSongList> GetSongsInPlaylistById(long playListId)
        {
            return await NetworkUtil.GetDataAsync<BeatLeaderPlayListSongList>(client, DataType.Enums.Leaderboard.BeatLeader, "GetSongsInPlaylistById", $"maps?playlistIds={playListId}&count=250");
        }
    }
}
