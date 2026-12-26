using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Text.Json;
using System.Threading.Tasks;
using System.Web;
using LME.Uaflix.Models;
using Shared;
using Shared.Engine;
using Shared.Models;
using Shared.Models.Templates;

namespace LME.Uaflix
{
    public sealed class UaflixV1Client
    {
        public const string DefaultBaseUrl = "https://app.uafix.net" + "/v1";

        private readonly UaflixSettings _init;
        private readonly IHybridCache _hybridCache;
        private readonly Action<string> _onLog;
        private readonly ProxyManager _proxyManager;
        private readonly HttpHydra _httpHydra;
        private readonly UaflixAuth _auth;

        public UaflixV1Client(UaflixSettings init, IHybridCache hybridCache, Action<string> onLog, ProxyManager proxyManager, HttpHydra httpHydra = null, UaflixAuth auth = null)
        {
            _init = init;
            _hybridCache = hybridCache;
            _onLog = onLog;
            _proxyManager = proxyManager;
            _httpHydra = httpHydra;
            _auth = auth;
        }

        private string BaseUrl => string.IsNullOrWhiteSpace(_init?.apihost)
            ? DefaultBaseUrl
            : _init.apihost.TrimEnd('/');

        public async Task<List<UaflixApiSearchItem>> SearchAsync(string query, int year, bool isSeries, int limit = 20)
        {
            if (string.IsNullOrWhiteSpace(query))
                return new List<UaflixApiSearchItem>();

            string kind = isSeries ? "series" : "film";
            var results = new List<UaflixApiSearchItem>();
            string cursor = null;
            int pages = 0;

            while (pages < 3)
            {
                pages++;
                var qs = new List<string>
                {
                    $"q={HttpUtility.UrlEncode(query.Trim())}",
                    $"limit={limit}",
                    "include_total=true",
                    $"kind={kind}"
                };

                if (year > 0)
                    qs.Add($"year={year}");

                if (!string.IsNullOrWhiteSpace(cursor))
                    qs.Add($"cursor={HttpUtility.UrlEncode(cursor)}");

                string url = $"{BaseUrl}/search?{string.Join("&", qs)}";
                string json = await GetJsonAsync(url, $"search:{kind}:{query}:{year}:{cursor ?? "0"}", 10);
                if (string.IsNullOrWhiteSpace(json))
                    break;

                var page = JsonSerializer.Deserialize<UaflixApiSearchResponse>(json);
                if (page?.items == null || page.items.Count == 0)
                    break;

                results.AddRange(page.items.Where(i => i != null && !i.is_announcement && i.has_playback));

                if (string.IsNullOrWhiteSpace(page.next_cursor))
                    break;

                cursor = page.next_cursor;
            }

            return results;
        }

        public async Task<List<UaflixApiEpisodeItem>> GetEpisodesAsync(long seriesId)
        {
            string url = $"{BaseUrl}/titles/{seriesId}/episodes";
            string json = await GetJsonAsync(url, $"episodes:{seriesId}", 15);
            if (string.IsNullOrWhiteSpace(json))
            {
                _onLog?.Invoke($"[lme_uaflix] GetEpisodesAsync({seriesId}): empty response from {url}");
                return new List<UaflixApiEpisodeItem>();
            }

            try
            {
                using var doc = JsonDocument.Parse(json);
                if (doc.RootElement.ValueKind == JsonValueKind.Object)
                {
                    if (doc.RootElement.TryGetProperty("seasons", out _))
                    {
                        var response = JsonSerializer.Deserialize<UaflixApiEpisodesResponse>(json);
                        var flattened = new List<UaflixApiEpisodeItem>();

                        if (response?.seasons != null)
                        {
                            foreach (var season in response.seasons)
                            {
                                if (season?.episodes == null)
                                    continue;

                                foreach (var ep in season.episodes)
                                {
                                    if (ep == null)
                                        continue;

                                    if (!ep.season.HasValue && season.number.HasValue)
                                        ep.season = season.number;

                                    flattened.Add(ep);
                                }
                            }
                        }

                        _onLog?.Invoke($"[lme_uaflix] GetEpisodesAsync({seriesId}): parsed seasons={response?.seasons?.Count ?? 0}, episodes={flattened.Count}");
                        return flattened;
                    }

                    if (doc.RootElement.TryGetProperty("items", out var itemsEl))
                    {
                        var items = JsonSerializer.Deserialize<List<UaflixApiEpisodeItem>>(itemsEl.GetRawText())
                            ?? new List<UaflixApiEpisodeItem>();
                        _onLog?.Invoke($"[lme_uaflix] GetEpisodesAsync({seriesId}): parsed object.items, count={items.Count}");
                        return items;
                    }

                    string snippet = json.Length > 400 ? json.Substring(0, 400) : json;
                    _onLog?.Invoke($"[lme_uaflix] GetEpisodesAsync({seriesId}): unexpected JSON object shape: {snippet}");
                    return new List<UaflixApiEpisodeItem>();
                }

                if (doc.RootElement.ValueKind == JsonValueKind.Array)
                {
                    var items = JsonSerializer.Deserialize<List<UaflixApiEpisodeItem>>(json);
                    _onLog?.Invoke($"[lme_uaflix] GetEpisodesAsync({seriesId}): parsed array, count={items?.Count ?? 0}");
                    return items ?? new List<UaflixApiEpisodeItem>();
                }

                string rawSnippet = json.Length > 400 ? json.Substring(0, 400) : json;
                _onLog?.Invoke($"[lme_uaflix] GetEpisodesAsync({seriesId}): unexpected JSON shape ({doc.RootElement.ValueKind}): {rawSnippet}");
            }
            catch (Exception ex)
            {
                string snippet = json.Length > 400 ? json.Substring(0, 400) : json;
                _onLog?.Invoke($"[lme_uaflix] GetEpisodesAsync({seriesId}): parse error: {ex.Message} | body={snippet}");
            }

            return new List<UaflixApiEpisodeItem>();
        }

        public async Task<UaflixApiPlaybackResponse> GetPlaybackAsync(long id, int? season = null, int? episode = null)
        {
            var qs = new List<string>
            {
                "platform=web",
                "ads=ima",
                "edition=standard"
            };

            if (season.HasValue && season.Value > 0)
                qs.Add($"season={season.Value}");

            if (episode.HasValue && episode.Value > 0)
                qs.Add($"episode={episode.Value}");

            string url = $"{BaseUrl}/playback/{id}?{string.Join("&", qs)}";
            string cacheKey = $"playback:{id}:{season ?? 0}:{episode ?? 0}";
            string json = await GetJsonAsync(url, cacheKey, 5);
            if (string.IsNullOrWhiteSpace(json))
                return null;

            return JsonSerializer.Deserialize<UaflixApiPlaybackResponse>(json);
        }

        public static SubtitleTpl MapSubtitles(List<UaflixApiSubtitle> subtitles)
        {
            if (subtitles == null || subtitles.Count == 0)
                return null;

            var tpl = new SubtitleTpl();
            bool added = false;

            foreach (var sub in subtitles)
            {
                if (sub == null || string.IsNullOrWhiteSpace(sub.url))
                    continue;

                string label = !string.IsNullOrWhiteSpace(sub.label)
                    ? sub.label
                    : (!string.IsNullOrWhiteSpace(sub.language)
                        ? sub.language
                        : (!string.IsNullOrWhiteSpace(sub.lang) ? sub.lang : "Subtitles"));

                tpl.Append(label, sub.url);
                added = true;
            }

            return added ? tpl : null;
        }

        private static readonly ConcurrentDictionary<string, Task<string>> InFlightRequests = new();

        private async Task<string> GetJsonAsync(string url, string keySuffix, int ttlMinutes)
        {
            string memKey = $"lme_uaflix:v1:{keySuffix}";
            if (_hybridCache != null && _hybridCache.TryGetValue(memKey, out string cached) && !string.IsNullOrWhiteSpace(cached))
                return cached;

            var task = InFlightRequests.GetOrAdd(memKey, _ => FetchAndCacheJsonAsync(url, memKey, ttlMinutes));
            try
            {
                return await task;
            }
            finally
            {
                InFlightRequests.TryRemove(memKey, out _);
            }
        }

        private async Task<string> FetchAndCacheJsonAsync(string url, string memKey, int ttlMinutes)
        {
            if (_hybridCache != null && _hybridCache.TryGetValue(memKey, out string hit) && !string.IsNullOrWhiteSpace(hit))
                return hit;

            var headers = new List<HeadersModel>
            {
                new HeadersModel("User-Agent", "Mozilla/5.0"),
                new HeadersModel("Accept", "application/json")
            };

            string accessToken = null;
            if (_auth != null)
            {
                accessToken = await _auth.GetAccessTokenAsync();
                if (!string.IsNullOrWhiteSpace(accessToken))
                    _auth.ApplyBearerHeader(headers, accessToken);
            }

            var (content, unauthorized) = await SendGetAsync(url, headers);

            // 401 / порожня відповідь: один refresh і один retry, без циклів
            if (_auth != null && (unauthorized || string.IsNullOrWhiteSpace(content)))
            {
                string refreshed = await _auth.GetAccessTokenAsync(forceRefresh: true, staleAccessToken: accessToken);
                if (!string.IsNullOrWhiteSpace(refreshed) && !string.Equals(refreshed, accessToken, StringComparison.Ordinal))
                {
                    _onLog?.Invoke($"[lme_uaflix] GET unauthorized/empty, retry with refreshed token: {url}");
                    _auth.ApplyBearerHeader(headers, refreshed);
                    (content, _) = await SendGetAsync(url, headers);
                }
            }

            if (!string.IsNullOrWhiteSpace(content) && _hybridCache != null)
                _hybridCache.Set(memKey, content, CacheHelper.CacheTime(ttlMinutes));

            return content;
        }

        private async Task<(string content, bool unauthorized)> SendGetAsync(string url, List<HeadersModel> headers)
        {
            if (_httpHydra != null)
            {
                _onLog?.Invoke($"[lme_uaflix] GET (hydra): {url}");
                string hydraContent = await _httpHydra.Get(url, newheaders: headers, statusCodeOK: false);
                _onLog?.Invoke($"[lme_uaflix] GET (hydra) done: {url} | len={hydraContent?.Length ?? 0}");
                // hydra не віддає статус-код: порожню відповідь вважаємо потенційним 401
                return (hydraContent, string.IsNullOrWhiteSpace(hydraContent));
            }

            _onLog?.Invoke($"[lme_uaflix] GET (base): {url}");
            var resp = await Http.BaseGet(_init.cors(url),
                headers: headers,
                timeoutSeconds: 15,
                proxy: _proxyManager?.Get(),
                statusCodeOK: false);

            if (resp.response == null)
                return (null, false);

            if (resp.response.IsSuccessStatusCode)
                return (resp.content, false);

            int statusCode = (int)resp.response.StatusCode;
            _onLog?.Invoke($"[lme_uaflix] HTTP {statusCode} for {url}");
            return (null, resp.response.StatusCode == HttpStatusCode.Unauthorized);
        }
    }
}
