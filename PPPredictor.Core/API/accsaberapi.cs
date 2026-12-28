using PPPredictor.Core.Calculator;
using PPPredictor.Core.Interface;
using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading.Tasks;
using static PPPredictor.Core.DataType.LeaderBoard.AccSaberDataTypes;

namespace PPPredictor.Core.API
{
    [ExcludeFromCodeCoverage]
    internal class AccSaberApi : IAccSaberAPI, IDisposable
    {
        private static readonly string baseUrl = "https://api.accsaber.com/v1/";
        private readonly HttpClient client;
        public void Dispose() { client.Dispose(); }
        private readonly TimedAsyncCache<List<AccSaberMapPool>> categories;

        public AccSaberApi() : this(new HttpClient())
        {
        }

        internal AccSaberApi(HttpClient client, Func<DateTime> utcNow = null)
        {
            this.client = client;
            categories = new TimedAsyncCache<List<AccSaberMapPool>>(TimeSpan.FromHours(1), utcNow);
            client.DefaultRequestHeaders.Accept.Clear();
            client.DefaultRequestHeaders.Add("User-Agent", "PPPredictor");
            client.DefaultRequestHeaders.Accept.Add(
                new MediaTypeWithQualityHeaderValue("application/json"));
            client.BaseAddress = new Uri(baseUrl);
        }

        public Task<List<AccSaberScores>> GetAllScores(string userId) => GetPagedScores(userId, null, null);

        internal async Task<List<AccSaberScores>> GetScoresWithPreview(string userId, string poolId,
            Action<List<AccSaberScores>, int> onPage, ScorePageCheckpoint<AccSaberScorePage> checkpoint,
            Action invalidatePreview)
        {
            string categoryId = poolId == "overall" ? null : await GetCategoryId(poolId);
            if (poolId != "overall" && string.IsNullOrEmpty(categoryId))
                throw new InvalidOperationException("Unknown AccSaber category.");
            return await GetPagedScores(userId, categoryId, onPage, checkpoint, invalidatePreview);
        }

        private async Task<List<AccSaberScores>> GetPagedScores(string userId, string categoryId,
            Action<List<AccSaberScores>, int> onPage, ScorePageCheckpoint<AccSaberScorePage> checkpoint = null,
            Action invalidatePreview = null)
        {
            var scores = new List<AccSaberScores>();
            var scoreIds = new HashSet<string>(StringComparer.Ordinal);
            int pageSize = 0, total = 0;
            double previousSortValue = double.PositiveInfinity;
            string filter = categoryId == null ? string.Empty : "&categoryId=" + Uri.EscapeDataString(categoryId);
            bool weightedOrder = onPage != null && categoryId == null;
            string order = weightedOrder ? "sort=weightedAp,desc&sort=ap,desc" : "sort=ap,desc";
            Task<AccSaberScorePage> FetchPage(int page, int size, string sort) =>
                NetworkUtil.GetDataAsync<AccSaberScorePage>(client, DataType.Enums.Leaderboard.AccSaber,
                    "GetAllScores", $"users/{userId}/scores?page={page}&size={size}&{sort}{filter}");

            if (checkpoint != null)
            {
                // A new PB far below the AP leaders can leave the rounded profile total unchanged.
                AccSaberScorePage recent = null;
                bool resume = false;
                try
                {
                    var latest = await FetchPage(0, CheckSize, "sort=timeSet,desc");
                    if (ValidCheck(latest, categoryId) && latest.content.All(row => row.timeSet != default)
                        && latest.content.SequenceEqual(latest.content.OrderByDescending(row => row.timeSet)))
                        recent = latest;
                    if (checkpoint.Pages.Count > 0 && recent != null && checkpoint.RecentHead != null
                        && SameHead(checkpoint.RecentHead, recent) && recent.totalElements == checkpoint.Pages[0].totalElements)
                    {
                        var top = await FetchPage(0, CheckSize, order);
                        resume = ValidCheck(top, categoryId) && SameHead(checkpoint.Pages[0], top);
                    }
                }
                catch (Exception ex) when (!NetworkUtil.RequestCancellation.IsCancellationRequested)
                {
                    Logging.InfoPrint($"AccSaber/{categoryId ?? "overall"}: cannot verify the interrupted history: {ex.Message}");
                }
                NetworkUtil.RequestCancellation.ThrowIfCancellationRequested();
                if (resume)
                    Logging.InfoPrint($"AccSaber/{categoryId ?? "overall"}: resuming history from page {checkpoint.Pages.Count + 1}.");
                else if (checkpoint.Pages.Count > 0)
                {
                    checkpoint.Pages.Clear();
                    invalidatePreview();
                }
                checkpoint.RecentHead = recent;
            }

            for (int index = 0; ; index++)
            {
                NetworkUtil.RequestCancellation.ThrowIfCancellationRequested();
                bool replayPage = checkpoint?.Pages.Count > index;
                var page = replayPage ? checkpoint.Pages[index] : await FetchPage(index, 250, order);
                if (index == 0)
                {
                    pageSize = page.size;
                    total = page.totalElements;
                }
                int expectedCount = Math.Min(pageSize, total - scores.Count);
                if (page.number != index || pageSize <= 0 || total < 0 || page.size != pageSize || page.totalElements != total
                    || page.content.Count != expectedCount || page.last != (scores.Count + expectedCount == total))
                    throw new InvalidOperationException($"Invalid AccSaber scores page {page.number}: expected page {index} with {expectedCount} records, received {page.content.Count}.");

                foreach (var score in page.content)
                {
                    if (string.IsNullOrWhiteSpace(score?.id) || string.IsNullOrWhiteSpace(score.songHash)
                        || string.IsNullOrWhiteSpace(score.difficulty) || (score.ap > 0 && string.IsNullOrWhiteSpace(score.categoryId))
                        || !scoreIds.Add(score.id))
                        throw new InvalidOperationException("AccSaber returned an incomplete or duplicate score.");
                    double sortValue = weightedOrder ? score.weightedAp : score.ap;
                    if (onPage != null && (!(score.ap >= 0) || double.IsInfinity(score.ap)
                        || !(sortValue >= 0) || double.IsInfinity(sortValue) || sortValue > previousSortValue
                        || (categoryId != null && score.categoryId != categoryId)))
                        throw new InvalidOperationException("AccSaber returned an inconsistent sorted score page.");
                    previousSortValue = sortValue;
                    scores.Add(score);
                }
                if (onPage != null && !page.last)
                {
                    await EnrichScoreCategories(page.content);
                    if (!replayPage) checkpoint?.Pages.Add(page);
                    onPage(scores, total);
                }
                if (page.last)
                {
                    if (!replayPage) checkpoint?.Pages.Add(page);
                    break;
                }
            }

            await EnrichScoreCategories(scores);
            return scores;
        }

        private const int CheckSize = 10;

        private static bool ValidCheck(AccSaberScorePage page, string categoryId) =>
            page.number == 0 && page.size == CheckSize && page.totalElements >= 0
            && page.last == (page.totalElements <= CheckSize)
            && page.content.Count == Math.Min(CheckSize, page.totalElements)
            && page.content.All(row => !string.IsNullOrWhiteSpace(row?.id) && !string.IsNullOrWhiteSpace(row.songHash)
                && (categoryId == null || row.categoryId == categoryId))
            && page.content.Select(row => row.id).Distinct().Count() == page.content.Count;

        private static bool SameHead(AccSaberScorePage saved, AccSaberScorePage current) =>
            saved.totalElements == current.totalElements
            && saved.content.Take(CheckSize).Select(HeadScoreKey).SequenceEqual(current.content.Select(HeadScoreKey));

        private static (string, string, string, string, string, double, double, DateTime) HeadScoreKey(AccSaberScores score) =>
            (score.id, score.songHash, score.difficulty, score.characteristic, score.categoryId, score.ap, score.weightedAp, score.timeSet);

        internal async Task<double?> GetPersonalBest(string userId, DataType.PPPBeatMapInfo map, string poolId)
        {
            string hash = Uri.EscapeDataString(map.CustomLevelHash);
            string mode = Uri.EscapeDataString(map.BeatmapKey.serializedName);
            string difficulty = map.BeatmapKey.difficulty == DataType.Enums.BeatMapDifficulty.ExpertPlus
                ? "EXPERT_PLUS" : map.BeatmapKey.difficulty.ToString().ToUpperInvariant();
            var score = await NetworkUtil.GetDataAsync<AccSaberScores>(client, DataType.Enums.Leaderboard.AccSaber,
                "GetPersonalBest", $"users/{userId}/scores/by-hash/{hash}?difficulty={difficulty}&characteristic={mode}", allowNotFound: true);
            if (score == null) return 0;
            string categoryId = await GetCategoryId(poolId);
            if (score.userId != userId || score.active != true || string.IsNullOrWhiteSpace(categoryId)
                || score.categoryId != categoryId || !string.Equals(score.songHash, map.CustomLevelHash, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(score.difficulty, difficulty, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(score.characteristic, map.BeatmapKey.serializedName, StringComparison.OrdinalIgnoreCase)
                || !(score.ap >= 0) || double.IsInfinity(score.ap))
                throw new InvalidOperationException("Invalid AccSaber personal best.");
            return score.ap;
        }

        public async Task<List<AccSaberScores>> GetAllScoresByPool(string userId, string poolId)
        {
            List<AccSaberScores> scores = await GetAllScores(userId);
            string categoryId = await GetCategoryId(poolId);
            if (string.IsNullOrEmpty(categoryId))
            {
                throw new InvalidOperationException($"AccSaber category not found: {poolId}");
            }

            return scores.Where(x => x.categoryId == categoryId).ToList();
        }

        public async Task<AccSaberPlayer> GetAccSaberUserByPool(long userId, string poolIdent)
        {
            AccSaberStatisticsCollection statistics = await NetworkUtil.GetDataAsync<AccSaberStatisticsCollection>(client, DataType.Enums.Leaderboard.AccSaber, "GetAccSaberUserByPool", $"users/{userId}/statistics/all");
            string categoryId = await GetCategoryId(poolIdent);
            if (statistics.categories == null || string.IsNullOrEmpty(categoryId))
                throw new InvalidOperationException("Invalid AccSaber statistics or unknown category.");
            AccSaberStatistics categoryStatistics = statistics.categories?.FirstOrDefault(x => x.categoryId == categoryId);
            if (categoryStatistics == null)
            {
                return new AccSaberPlayer();
            }

            return new AccSaberPlayer
            {
                rank = categoryStatistics.ranking,
                ap = categoryStatistics.ap
            };
        }

        public async Task<List<AccSaberMapPool>> GetAccSaberMapPools()
        {
            return (await GetCategories())
                .Where(x => x.categoryName != "overall")
                .ToList();
        }

        public Task<List<AccSaberRankedMap>> GetAllRankedMaps()
        {
            return Task.FromResult(new List<AccSaberRankedMap>());
        }

        public Task<List<AccSaberRankedMap>> GetRankedMaps(string mapPool)
        {
            return Task.FromResult(new List<AccSaberRankedMap>());
        }

        public async Task<AccSaberMap> GetMapByHash(string hash)
        {
            AccSaberMap map = await NetworkUtil.GetDataAsync<AccSaberMap>(client, DataType.Enums.Leaderboard.AccSaber, "GetMapByHash", $"maps/hash/{hash}", allowNotFound: true);
            if (map == null) return null;
            if (map.difficulties == null) throw new InvalidOperationException("AccSaber returned an invalid map response.");
            map.difficulties = map.difficulties.Where(x => x.status == null || string.Equals(x.status, "RANKED", StringComparison.OrdinalIgnoreCase)).ToList();
            if (map.difficulties.Count == 0) return null;

            Dictionary<string, string> displayNamesById = (await GetCategories()).ToDictionary(x => x.id, x => x.categoryDisplayName);
            foreach (AccSaberMapDifficulty difficulty in map.difficulties)
            {
                if (difficulty.categoryId == null || !displayNamesById.TryGetValue(difficulty.categoryId, out string displayName))
                    throw new InvalidOperationException("AccSaber map references an unknown category.");
                difficulty.categoryId = displayName;
            }

            return map;
        }

        public Task<List<AccSaberPlayer>> GetPlayerListForMapPool(double page, string mapPoolId)
        {
            return Task.FromResult(new List<AccSaberPlayer>());
        }

        private async Task<List<AccSaberMapPool>> GetCategories()
        {
            var result = await categories.Get("categories", async () =>
            {
                List<AccSaberMapPool> apiCategories = await NetworkUtil.GetDataAsync<List<AccSaberMapPool>>(client, DataType.Enums.Leaderboard.AccSaber, "GetAccSaberMapPools", "categories");
                if (apiCategories.Count == 0 || apiCategories.Any(x => string.IsNullOrEmpty(x.id) || string.IsNullOrEmpty(x.code)))
                    throw new InvalidOperationException("AccSaber returned an empty or invalid category list.");
                var normalized = apiCategories
                .Select(x => new AccSaberMapPool
                {
                    id = x.id,
                    code = x.code,
                    name = x.name,
                    categoryName = NormalizeCategoryToPoolId(x.code),
                    categoryDisplayName = x.name
                })
                .Where(x => !string.IsNullOrEmpty(x.categoryName)).ToList();
                if (normalized.Count == 0) throw new InvalidOperationException("AccSaber returned no recognized categories.");
                return normalized;
            });
            if (result.Value == null) throw result.Error ?? new InvalidOperationException("AccSaber categories are unavailable.");
            return result.Value;
        }

        private async Task<string> GetCategoryId(string poolId)
        {
            AccSaberMapPool category = (await GetCategories()).FirstOrDefault(x => x.categoryName == NormalizeCategoryToPoolId(poolId));
            return category?.id;
        }

        private async Task EnrichScoreCategories(List<AccSaberScores> scores)
        {
            Dictionary<string, string> displayNamesById = (await GetCategories()).ToDictionary(x => x.id, x => x.categoryDisplayName);
            foreach (AccSaberScores score in scores)
            {
                if (score.categoryId != null && displayNamesById.TryGetValue(score.categoryId, out string displayName))
                {
                    score.categoryDisplayName = displayName;
                }
            }
        }

        private static string NormalizeCategoryToPoolId(string category)
        {
            string value = (category ?? string.Empty).ToLowerInvariant();
            if (value.Contains("standard")) return "standard";
            if (value.Contains("tech")) return "tech";
            if (value.Contains("true")) return "true";
            if (value.Contains("overall")) return "overall";
            return string.Empty;
        }
    }
}
