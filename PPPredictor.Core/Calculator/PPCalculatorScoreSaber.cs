using PPPredictor.Core.API;
using PPPredictor.Core.DataType;
using PPPredictor.Core.DataType.Curve;
using PPPredictor.Core.DataType.MapPool;
using PPPredictor.Core.DataType.Score;
using PPPredictor.Core.Interface;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using static PPPredictor.Core.DataType.Enums;
using static PPPredictor.Core.DataType.LeaderBoard.ScoreSaberDataTypes;

namespace PPPredictor.Core.Calculator
{
    partial class PPCalculatorScoreSaber<SSAPI> : PPCalculator where SSAPI : IScoresaberAPI, new()
    {
        internal static readonly float accumulationConstant = 0.965f;
        private Func<PPPBeatMapInfo, PPPBeatMapInfo> scoreSaberLookUpFunction;
        private readonly SSAPI scoresaberAPI;
        internal override void Dispose()
        {
            v3?.Dispose();
            if (scoresaberAPI is IDisposable disposable) disposable.Dispose();
            base.Dispose();
        }
        private readonly TimedAsyncCache<ScoreSaberLeaderboardInfo> mapCache;

        public PPCalculatorScoreSaber(Dictionary<string, PPPMapPool> dctMapPool, Settings settings, Func<PPPBeatMapInfo, PPPBeatMapInfo> scoreSaberLookUpFunction)
            : this(dctMapPool, settings, scoreSaberLookUpFunction, new SSAPI())
        {
        }

        internal PPCalculatorScoreSaber(Dictionary<string, PPPMapPool> dctMapPool, Settings settings,
            Func<PPPBeatMapInfo, PPPBeatMapInfo> scoreSaberLookUpFunction, SSAPI api, Func<DateTime> utcNow = null) : base(dctMapPool, settings, Leaderboard.ScoreSaber)
        {
            this.scoreSaberLookUpFunction = scoreSaberLookUpFunction;
            scoresaberAPI = api;
            if (api is IScoreSaberV3Api client)
                v3 = new ScoreSaberV3(client, settings, utcNow ?? (() => DateTime.UtcNow));
            mapCache = new TimedAsyncCache<ScoreSaberLeaderboardInfo>(settings?.MapInfoCacheDuration ?? TimeSpan.FromMinutes(5), utcNow);
        }

        internal override async Task<PPPPlayer> GetPlayerInfo(long userId, PPPMapPool mapPool)
        {
            try
            {
                if (mapPool.Id == ScoreSaberV3Api.PoolId) return await v3.Profile(userId.ToString());
                ScoreSaberPlayer scoreSaberPlayer = await scoresaberAPI.GetPlayer(userId);
                PPPPlayer player = new PPPPlayer(scoreSaberPlayer);
                return player;
            }
            catch (Exception ex)
            {
                Logging.ErrorPrint($"PPCalculatorScoreSaber GetPlayerInfo Error: {ex.Message}");
                return new PPPPlayer(true);
            }
        }

        internal override async Task<PPPScoreCollection> GetRecentScores(string userId, int pageSize, int page, PPPMapPool mapPool)
        {
            try
            {
                ScoreSaberPlayerScoreList scoreSaberPlayerScoreList = await scoresaberAPI.GetPlayerScores(userId, pageSize, page);
                return new PPPScoreCollection(scoreSaberPlayerScoreList);
            }
            catch (Exception ex)
            {
                Logging.ErrorPrint($"PPCalculatorScoreSaber GetRecentScores Error: {ex.Message}");
                return PPPScoreCollection.Failed();
            }
        }

        internal override Task<PPPScoreCollection> GetAllScores(string userId, PPPMapPool mapPool)
        {
            return Task.FromResult(new PPPScoreCollection());
        }

        internal override bool CanLoadTopScores(PPPMapPool pool) =>
            scoresaberAPI is IScoreSaberTopScores && pool.Id != ScoreSaberV3Api.PoolId;

        internal override async Task<PPPScoreCollection> GetTopScores(string userId, int page, PPPMapPool pool) =>
            new PPPScoreCollection(await ((IScoreSaberTopScores)scoresaberAPI).GetTopScores(userId, page));

        internal override Task<double?> GetImprovePersonalBest(string userId, PPPBeatMapInfo map, PPPMapPool pool) =>
            v3?.PersonalBest(userId, map, pool.Id == ScoreSaberV3Api.PoolId ? 2 : 1) ?? Task.FromResult<double?>(null);

        internal override async Task<List<PPPPlayer>> GetPlayers(double fetchIndexPage, PPPMapPool mapPool)
        {
            try
            {
                if (mapPool.Id == ScoreSaberV3Api.PoolId) return await v3.Players((int)fetchIndexPage);
                List<PPPPlayer> lsPlayer = new List<PPPPlayer>();
                ScoreSaberPlayerList scoreSaberPlayerCollection = await scoresaberAPI.GetPlayers(fetchIndexPage);
                foreach (var scoreSaberPlayer in scoreSaberPlayerCollection.players)
                {
                    lsPlayer.Add(new PPPPlayer(scoreSaberPlayer));
                }
                return lsPlayer;
            }
            catch (Exception ex)
            {
                Logging.ErrorPrint($"PPCalculatorScoreSaber GetPlayers Error: {ex.Message}");
                return new List<PPPPlayer>();
            }
        }

        internal override async Task<PPPBeatMapInfo> GetBeatMapInfoAsync(PPPBeatMapInfo beatMapInfo, PPPMapPool mapPool)
        {
            try
            {
                if (mapPool.Id == ScoreSaberV3Api.PoolId) return await v3.MapInfo(beatMapInfo, mapPool);
                if (!string.IsNullOrEmpty(beatMapInfo.CustomLevelHash))
                {
                    string mode = "Solo" + beatMapInfo.BeatmapKey.serializedName;
                    string key = CreateSeachString(beatMapInfo.CustomLevelHash, mode, (int)beatMapInfo.BeatmapKey.difficulty);
                    var response = await mapCache.Get(key, async () =>
                    {
                        var info = await scoresaberAPI.GetLeaderboardInfo(beatMapInfo.CustomLevelHash, (int)beatMapInfo.BeatmapKey.difficulty, mode);
                        if (info != null && (!string.Equals(info.songHash, beatMapInfo.CustomLevelHash, StringComparison.OrdinalIgnoreCase)
                            || info.difficulty == null || info.difficulty.difficulty != (int)beatMapInfo.BeatmapKey.difficulty
                            || !string.Equals(info.difficulty.gameMode, mode, StringComparison.OrdinalIgnoreCase)
                            || (info.ranked && !(info.stars > 0))))
                            throw new InvalidOperationException("ScoreSaber returned an invalid leaderboard response.");
                        return info;
                    });
                    ShortScore previous;
                    lock (mapPool.DataLock) previous = mapPool.LsLeaderboadInfo.FirstOrDefault(x => x.Searchstring == key);
                    if (response.Error != null)
                    {
                        var fallback = previous?.StarRating;
                        if (fallback == null && string.Equals(beatMapInfo.BeatmapKey.serializedName, "Standard", StringComparison.OrdinalIgnoreCase))
                            fallback = scoreSaberLookUpFunction(beatMapInfo)?.BaseStarRating;
                        return new PPPBeatMapInfo(beatMapInfo, fallback ?? new PPPStarRating(-1)) { MapInfoRefreshFailed = true };
                    }
                    var rating = new PPPStarRating(response.Value?.ranked == true ? response.Value.stars : 0);
                    MarkRatingChange(key, previous?.StarRating, rating);
                    lock (mapPool.DataLock)
                    {
                        mapPool.LsLeaderboadInfo.RemoveAll(x => x.Searchstring == key);
                        mapPool.LsLeaderboadInfo.Add(new ShortScore(key, rating, response.FetchedAtUtc.ToLocalTime()));
                    }
                    return new PPPBeatMapInfo(beatMapInfo, rating);
                }
                return new PPPBeatMapInfo(beatMapInfo, new PPPStarRating(0));
            }
            catch (Exception ex)
            {
                Logging.ErrorPrint($"PPCalculatorScoreSaber GetStarsForBeatmapAsync Error: {ex.Message}");
                return new PPPBeatMapInfo(beatMapInfo, new PPPStarRating(-1)) { MapInfoRefreshFailed = true };
            }
        }

        internal override PPPBeatMapInfo ApplyModifiersToBeatmapInfo(PPPBeatMapInfo beatMapInfo, PPPMapPool mapPool, DataType.BeatSaberEncapsulation.GameplayModifiers gameplayModifiers, bool levelFailed = false, bool levelPaused = false)
        {
            if (mapPool.Id == ScoreSaberV3Api.PoolId && gameplayModifiers != null)
            {
                beatMapInfo.V3NoPP = levelFailed || gameplayModifiers.noArrows || gameplayModifiers.noBombs
                    || gameplayModifiers.enabledObstacleType != DataType.BeatSaberEncapsulation.GameplayModifiers.EnabledObstacleType.All
                    || gameplayModifiers.songSpeed == DataType.BeatSaberEncapsulation.GameplayModifiers.SongSpeed.Slower
                    || gameplayModifiers.zenMode;
            }
            if (beatMapInfo.OldDotsEnabled)
            {
                beatMapInfo.ModifiedStarRating = new PPPStarRating();
            }
            return beatMapInfo;
        }

        public override string CreateSeachString(string hash, DataType.BeatSaberEncapsulation.BeatmapKey beatmapKey)
        {
            return $"{hash}_{ParsingUtil.ParseDifficultyNameToInt(beatmapKey.difficulty.ToString())}";
        }
        internal override Task InternalUpdateMapPoolDetails(PPPMapPool mapPool)
        {
            return Task.CompletedTask;
        }

        internal override bool IsScoreSetOnCurrentMapPool(PPPMapPool mapPool, PPPScoreSetData score)
        {
            return true;
        }

        public override Task UpdateAvailableMapPools()
        {
            PPPMapPool mapPool = new PPPMapPool(MapPoolType.Default, $"", PPCalculatorScoreSaber<ScoresaberAPI>.accumulationConstant, 0, CurveParser.ParseToCurve(new CurveInfo(CurveType.ScoreSaber)));
            if (!_dctMapPool.ContainsKey(mapPool.Id)) _dctMapPool.Add(mapPool.Id, mapPool);
            if (v3 != null)
            {
                _dctMapPool["-1"].MapPoolName = "Default";
                if (!_dctMapPool.TryGetValue(ScoreSaberV3Api.PoolId, out var pool))
                    _dctMapPool.Add(ScoreSaberV3Api.PoolId, pool = new PPPMapPool(ScoreSaberV3Api.PoolId,
                        MapPoolType.Custom, "PPv3", accumulationConstant, -1, new ScoreSaberV3Curve()));
                pool.Curve = new ScoreSaberV3Curve();
                if (pool.LsScores != null && pool.ScoreSync.HasCompleteScores)
                {
                    if (pool.LsScores.Any(s => s.ScoreId <= 0 || s.LeaderboardId <= 0 || !(s.Pp > 0) || double.IsInfinity(s.Pp))
                        || pool.DctScorePositionLookup.Count != pool.LsScores.Count)
                    {
                        pool.ScoresRequireRefresh = true;
                        pool.LsScores = new List<ShortScore>();
                        pool.DctScorePositionLookup.Clear();
                    }
                    else pool.V3History = new ScoreSaberV3History(pool.LsScores);
                }
                if (pool.ScoreSaberCacheGeneration == Guid.Empty) pool.ScoreSaberCacheGeneration = Guid.NewGuid();
            }
            return Task.CompletedTask;
        }

        internal override List<PPPMapPoolShort> GetMapPools()
        {
            return _dctMapPool.Values.OrderBy(x => x.SortIndex).Select(x => (PPPMapPoolShort)x).ToList();
        }
    }
}
