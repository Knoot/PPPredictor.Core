using Newtonsoft.Json;
using PPPredictor.Core.API;
using PPPredictor.Core.DataType;
using PPPredictor.Core.DataType.Curve;
using PPPredictor.Core.DataType.MapPool;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using static PPPredictor.Core.API.ScoreSaberV3Api;

namespace PPPredictor.Core.Calculator
{
    internal sealed class ScoreSaberV3 : IDisposable
    {
        internal const double Decay = 0.965;
        private readonly IScoreSaberV3Api api;
        private readonly Func<DateTime> now;
        private readonly Func<CancellationToken> menuToken;
        private readonly string directory;
        private readonly TimeSpan ttl;
        private readonly TimedAsyncCache<ScoreSaberV3Map> maps;
        private readonly TimedAsyncCache<Realm> realms;
        private readonly SemaphoreSlim requests = new SemaphoreSlim(1);
        private DateTime nextRequest;

        internal ScoreSaberV3(IScoreSaberV3Api api, Settings settings, Func<DateTime> now)
        {
            this.api = api;
            this.now = now;
            menuToken = settings.ScoreSaberV3MenuToken;
            directory = settings.ScoreSaberV3CachePath;
            ttl = settings.ScoreSaberV3CacheDuration;
            maps = new TimedAsyncCache<ScoreSaberV3Map>(ttl, now, expiresUtc: map => map.FetchedUtc + ttl);
            realms = new TimedAsyncCache<Realm>(TimeSpan.FromMinutes(5), now);
        }

        public void Dispose() => requests.Dispose();

        private async Task<T> Request<T>(string path, bool allowNotFound = false, Action onRequest = null) where T : new()
        {
            var previous = NetworkUtil.RequestCancellation;
            using (var linked = CancellationTokenSource.CreateLinkedTokenSource(previous, menuToken?.Invoke() ?? default))
            {
                var cancellation = linked.Token;
                await requests.WaitAsync(cancellation);
                try
                {
                    NetworkUtil.RequestCancellation = cancellation;
                    var delay = nextRequest - DateTime.UtcNow;
                    if (delay > TimeSpan.Zero) await Task.Delay(delay, cancellation);
                    cancellation.ThrowIfCancellationRequested();
                    onRequest?.Invoke();
                    nextRequest = DateTime.UtcNow.AddMilliseconds(250);
                    return await api.GetV3<T>(path, allowNotFound);
                }
                finally
                {
                    NetworkUtil.RequestCancellation = previous;
                    requests.Release();
                }
            }
        }

        private async Task CheckRealm()
        {
            var result = await realms.Get(PoolId, async () =>
            {
                var realm = await Request<Realm>("realms/2");
                if (realm.Id != 2 || realm.Name != "PPv3" || !realm.HasPP || !realm.IsAcceptingScores
                    || realm.DecayFactor != Decay || !realm.StartDate.HasValue || realm.StartDate > now() || realm.EndDate <= now())
                    throw new InvalidOperationException("Unsupported ScoreSaber PPv3 realm.");
                return realm;
            });
            if (result.Error is OperationCanceledException) throw new OperationCanceledException();
            if (result.Error != null) throw new InvalidOperationException("PPv3 realm unavailable.", result.Error);
        }

        internal async Task<PPPPlayer> Profile(string id)
        {
            await CheckRealm();
            var player = await Request<Player>($"players/{id}/basic?realmId=2");
            return player.ToPlayer(id);
        }

        internal async Task<List<PPPPlayer>> Players(int page)
        {
            await CheckRealm();
            var response = await Request<Page<Player>>($"players?realmId=2&sort=rank&sortDirection=asc&limit=50&page={page}");
            response.Validate(page, 50);
            var players = response.Data.Select(p => p.ToPlayer()).ToList();
            for (int i = 0; i < players.Count; i++)
                if (players[i].Rank != (page - 1) * 50 + i + 1 || (i > 0 && players[i].Pp > players[i - 1].Pp))
                    throw new InvalidOperationException("Inconsistent PPv3 rankings.");
            return players;
        }

        internal DateTime UtcNow => now();

        internal async Task<Page<Result>> Scores(string id, int page, string sort = "recent", Action onRequest = null)
        {
            var response = await Request<Page<Result>>($"players/{id}/scores?realmId=2&sort={sort}&personalBest=true&page={page}&limit=100",
                onRequest: onRequest);
            response.Validate(page, 100);
            return response;
        }

        internal async Task<double?> PersonalBest(string id, PPPBeatMapInfo map, int realm)
        {
            string hash = Uri.EscapeDataString(map.CustomLevelHash);
            string mode = Uri.EscapeDataString("Solo" + map.BeatmapKey.serializedName);
            int difficulty = (int)map.BeatmapKey.difficulty;
            var score = await Request<Score>($"players/{id}/scores/hash/{hash}/{mode}/{difficulty}?realmId={realm}", true);
            if (score == null) return 0;
            if (score.Player?.Id != id || !score.PersonalBest || score.Id <= 0 || score.PlayOutcome != "CLEAR"
                || !(score.PP >= 0) || double.IsInfinity(score.PP))
                throw new InvalidOperationException("Invalid ScoreSaber personal best.");
            return score.PP;
        }

        internal void Invalidate(PPPMapPool pool)
        {
            pool.ScoreSaberCacheGeneration = Guid.NewGuid();
            pool.PlayerRankingsFetchedAtUtc = DateTime.MinValue;
            maps.Clear();
        }

        internal async Task<PPPBeatMapInfo> MapInfo(PPPBeatMapInfo map, PPPMapPool pool)
        {
            if (string.IsNullOrEmpty(map.CustomLevelHash)) return new PPPBeatMapInfo(map, new PPPStarRating(0));
            string mode = "Solo" + map.BeatmapKey.serializedName;
            int difficulty = (int)map.BeatmapKey.difficulty;
            string key = PPCalculator.CreateSeachString(map.CustomLevelHash, mode, difficulty);
            Guid generation;
            lock (pool.DataLock) generation = pool.ScoreSaberCacheGeneration;
            await CheckRealm();
            var result = await maps.Get(generation + key, async () =>
            {
                var store = StoreFor(key);
                var cached = Read(store, key, generation);
                if (cached != null) return cached;
                var board = await Request<Board>($"leaderboards/hash/{Uri.EscapeDataString(map.CustomLevelHash)}/{Uri.EscapeDataString(mode)}/{difficulty}?realmId=2", true);
                if (board == null) return null;
                if (board.Key() != key) throw new InvalidOperationException("Wrong PPv3 difficulty.");
                if (board.Realm.LeaderboardStatus == "UNRANKED"
                    && (board.Realm.RealmId == 1 || board.Realm.RealmId == 2)) return null;
                if (board.Realm.RealmId != 2 || board.Realm.LeaderboardStatus != "RANKED" || board.Realm.PositiveModifiers != false)
                    throw new InvalidOperationException("Unsupported PPv3 rating.");
                var data = await Request<CurveData>($"realms/2/pp-curve?leaderboardId={board.Id}");
                NetworkUtil.RequestCancellation.ThrowIfCancellationRequested();
                lock (pool.DataLock)
                    if (pool.ScoreSaberCacheGeneration != generation) return null;
                var entry = new Entry { Board = board, Data = data, Generation = generation, FetchedUtc = now() };
                var value = new ScoreSaberV3Map(board, data, generation, entry.FetchedUtc);
                if (store != null)
                {
                    try { store.Write(store.ReserveVersion(), JsonConvert.SerializeObject(entry)); }
                    catch (Exception ex) { Logging.ErrorPrint($"PPv3 cache write failed: {ex.Message}"); }
                }
                return value;
            });
            NetworkUtil.RequestCancellation.ThrowIfCancellationRequested();
            lock (pool.DataLock)
            {
                if (generation != pool.ScoreSaberCacheGeneration || result.Error != null)
                    return new PPPBeatMapInfo(map, new PPPStarRating(-1)) { MapInfoRefreshFailed = true };
                return new PPPBeatMapInfo(map, new PPPStarRating(result.Value?.Stars ?? 0)) { V3Map = result.Value };
            }
        }

        private sealed class Entry
        {
            public Guid Generation { get; set; }
            public DateTime FetchedUtc { get; set; }
            public Board Board { get; set; }
            public CurveData Data { get; set; }
        }

        // Bounded disk cache. Colliding keys evict each other, never share a result.
        private AtomicJsonStore StoreFor(string key)
        {
            if (string.IsNullOrEmpty(directory)) return null;
            uint slot = 2166136261;
            foreach (char c in key) slot = unchecked((slot ^ c) * 16777619);
            return new AtomicJsonStore(Path.Combine(directory, (slot % 512) + ".json"));
        }

        private ScoreSaberV3Map Read(AtomicJsonStore store, string key, Guid generation)
        {
            var entry = store?.Load(json => JsonConvert.DeserializeObject<Entry>(json));
            if (entry == null || entry.Generation != generation || entry.FetchedUtc.Kind != DateTimeKind.Utc
                || entry.FetchedUtc > now() || now() - entry.FetchedUtc >= ttl) return null;
            try
            {
                if (entry.Board?.Key() != key || entry.Data == null) return null;
                return new ScoreSaberV3Map(entry.Board, entry.Data, generation, entry.FetchedUtc);
            }
            catch (InvalidOperationException) { return null; }
        }
    }
}
