using Microsoft.AspNetCore.Mvc;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Web;
using LME.Uaflix.Models;
using Shared;
using Shared.Engine;
using Shared.Models.Online.Settings;
using Shared.Models.Templates;

namespace LME.Uaflix.Controllers
{
    public class Controller : BaseOnlineController<UaflixSettings>
    {
        private readonly ProxyManager proxyManager;

        public Controller() : base(ModInit.Settings)
        {
            proxyManager = new ProxyManager(ModInit.UaFlix);
        }

        [HttpGet]
        [Route("lite/lme_uaflix")]
        public async Task<ActionResult> Index(
            long id,
            string imdb_id,
            long kinopoisk_id,
            string title,
            string original_title,
            string original_language,
            int year,
            string source,
            int serial,
            string account_email,
            string t,
            int s = -1,
            int e = -1,
            bool play = false,
            bool rjson = false,
            string href = null,
            bool checksearch = false)
        {
            await UpdateService.ConnectAsync(host);

            if (await IsRequestBlocked(rch: false))
                return badInitMsg;

            var init = this.init;
            var client = new UaflixV1Client(init, hybridCache, OnLog, proxyManager, httpHydra);
            bool isSeries = serial == 1;

            OnLog($"[lme_uaflix] Index: title='{title}' orig='{original_title}' year={year} serial={serial} href='{href}' s={s} e={e} play={play} pb='{Request.Query["playback_id"]}'");

            if (checksearch)
            {
                if (!StreamHelper.IsCheckOnlineSearchEnabled())
                    return OnError("lme_uaflix", refresh_proxy: true);

                var q = !string.IsNullOrWhiteSpace(title) ? title : original_title;
                var items = await client.SearchAsync(q, year, isSeries, limit: 5);
                return items.Count > 0
                    ? Content("data-json=", "text/plain; charset=utf-8")
                    : OnError("lme_uaflix", refresh_proxy: true);
            }

            // Пряме відтворення (Модель A: episode id, або фільм)
            if (play || !string.IsNullOrWhiteSpace(Request.Query["playback_id"]))
            {
                string pbRaw = Request.Query["playback_id"];
                if (!long.TryParse(pbRaw, out long playbackId) || playbackId <= 0)
                    return OnError("lme_uaflix", gbcache: false, refresh_proxy: true);

                int? qSeason = int.TryParse(Request.Query["season"], out int qs) && qs > 0 ? qs : null;
                int? qEpisode = int.TryParse(Request.Query["episode"], out int qe) && qe > 0 ? qe : null;

                var playback = await client.GetPlaybackAsync(playbackId, qSeason, qEpisode);
                if (playback == null || string.Equals(playback.mode, "unavailable", StringComparison.OrdinalIgnoreCase))
                {
                    OnLog($"[lme_uaflix] Playback unavailable for id={playbackId} s={qSeason} e={qEpisode} mode='{playback?.mode}' reason='{playback?.reason}'");
                    return OnError("lme_uaflix", gbcache: false, refresh_proxy: true);
                }

                OnLog($"[lme_uaflix] Playback ok for id={playbackId} s={qSeason} e={qEpisode} mode='{playback.mode}' hasStream={!string.IsNullOrWhiteSpace(playback.stream?.url)} hasPage={!string.IsNullOrWhiteSpace(playback.page?.url)}");

                var subs = UaflixV1Client.MapSubtitles(playback.subtitles);

                if (string.Equals(playback.mode, "native", StringComparison.OrdinalIgnoreCase)
                    && !string.IsNullOrWhiteSpace(playback.stream?.url))
                {
                    string streamUrl = BuildStreamUrl(init, playback.stream.url);
                    if (play)
                        return UpdateService.Validate(Redirect(streamUrl));

                    return UpdateService.Validate(Content(
                        VideoTpl.ToJson("play", streamUrl, title ?? original_title, subtitles: subs),
                        "application/json; charset=utf-8"));
                }

                if (string.Equals(playback.mode, "embedded", StringComparison.OrdinalIgnoreCase)
                    && !string.IsNullOrWhiteSpace(playback.page?.url))
                {
                    return UpdateService.Validate(Content(
                        VideoTpl.ToJson("play", playback.page.url, title ?? original_title, subtitles: subs),
                        "application/json; charset=utf-8"));
                }

                return OnError("lme_uaflix", gbcache: false, refresh_proxy: true);
            }

            // Пошук за назвою + роком + типом (без TMDB/IMDb ID)
            long selectedId = 0;

            if (!string.IsNullOrWhiteSpace(href) && long.TryParse(href, out long parsedHrefId))
            {
                selectedId = parsedHrefId;
            }
            else
            {
                var candidates = new List<UaflixApiSearchItem>();

                // 1. Пошук по оригіналу + рік
                if (!string.IsNullOrWhiteSpace(original_title))
                    candidates = await client.SearchAsync(original_title, year, isSeries);

                // 2. Фолбек: українська версія + рік
                if (candidates.Count == 0 && !string.IsNullOrWhiteSpace(title))
                    candidates = await client.SearchAsync(title, year, isSeries);

                // 3. Фолбек: українська версія без року (повертаємо все, що є)
                if (candidates.Count == 0 && !string.IsNullOrWhiteSpace(title))
                    candidates = await client.SearchAsync(title, 0, isSeries);

                candidates = candidates
                    .GroupBy(i => i.id)
                    .Select(g => g.First())
                    .ToList();

                if (candidates.Count == 0)
                {
                    OnLog($"[lme_uaflix] Search returned 0 candidates for title='{title}' orig='{original_title}' year={year} isSeries={isSeries}");
                    return OnError("lme_uaflix", refresh_proxy: true);
                }

                if (candidates.Count == 1)
                {
                    selectedId = candidates[0].id;
                    OnLog($"[lme_uaflix] Single match selectedId={selectedId} name='{candidates[0].name}'");
                }
                else
                {
                    var similar = new SimilarTpl(candidates.Count);
                    foreach (var item in candidates)
                    {
                        string displayName = !string.IsNullOrWhiteSpace(item.name)
                            ? item.name
                            : (item.name_ua ?? item.name_original ?? item.id.ToString());
                        string y = item.year > 0 ? item.year.ToString() : string.Empty;
                        string kindLabel = item.is_series ? "Серіал" : "Фільм";
                        string link = $"{host}/lite/lme_uaflix?title={HttpUtility.UrlEncode(title)}&original_title={HttpUtility.UrlEncode(original_title)}&year={year}&serial={serial}&href={item.id}";
                        similar.Append(displayName, y, kindLabel, link, item.poster_url);
                    }

                    return Content(
                        rjson ? similar.ToJson() : similar.ToHtml(),
                        rjson ? "application/json; charset=utf-8" : "text/html; charset=utf-8");
                }
            }

            // Фільм
            if (!isSeries)
            {
                var playback = await client.GetPlaybackAsync(selectedId);
                if (playback == null || string.Equals(playback.mode, "unavailable", StringComparison.OrdinalIgnoreCase))
                    return OnError("lme_uaflix", refresh_proxy: true);

                var subs = UaflixV1Client.MapSubtitles(playback.subtitles);
                var tpl = new MovieTpl(title, original_title, 1);

                if (string.Equals(playback.mode, "native", StringComparison.OrdinalIgnoreCase)
                    && !string.IsNullOrWhiteSpace(playback.stream?.url))
                {
                    tpl.Append("UAFlix (HLS)", BuildStreamUrl(init, playback.stream.url), subtitles: subs);
                }
                else if (string.Equals(playback.mode, "embedded", StringComparison.OrdinalIgnoreCase)
                    && !string.IsNullOrWhiteSpace(playback.page?.url))
                {
                    tpl.Append("UAFlix (Embed)", playback.page.url, subtitles: subs);
                }
                else
                {
                    return OnError("lme_uaflix", refresh_proxy: true);
                }

                return Content(
                    rjson ? tpl.ToJson() : tpl.ToHtml(),
                    rjson ? "application/json; charset=utf-8" : "text/html; charset=utf-8");
            }

            // Серіал: завантаження /episodes та автовизначення Моделей A / B / C
            var episodes = await client.GetEpisodesAsync(selectedId);
            if (episodes == null || episodes.Count == 0)
            {
                OnLog($"[lme_uaflix] No episodes returned for selectedId={selectedId}");
                return OnError("lme_uaflix", refresh_proxy: true);
            }

            var playableEpisodes = episodes
                .Where(ep => ep != null && ep.has_playback != false)
                .ToList();

            var normalizedEpisodes = playableEpisodes
                .Select(ep => new
                {
                    EpisodeId = ep.id ?? selectedId,
                    Season = ep.place?.season ?? ep.season ?? 1,
                    Episode = ep.place?.episode ?? ep.number ?? ep.episode ?? 1,
                    Title = !string.IsNullOrWhiteSpace(ep.name) ? ep.name : ep.title
                })
                .ToList();

            if (normalizedEpisodes.Count == 0)
            {
                OnLog($"[lme_uaflix] All {episodes.Count} episodes for selectedId={selectedId} have has_playback=false");
                return OnError("lme_uaflix", refresh_proxy: true);
            }

            bool isModelB = normalizedEpisodes.All(ep => ep.EpisodeId == selectedId);

            var seasons = normalizedEpisodes
                .Select(ep => ep.Season)
                .Distinct()
                .OrderBy(sn => sn)
                .ToList();

            OnLog($"[lme_uaflix] Series selectedId={selectedId}: total={episodes.Count}, playable={normalizedEpisodes.Count}, seasons=[{string.Join(",", seasons)}], isModelB={isModelB}, requestedSeason={s}");

            if (s == -1)
            {
                var seasonTpl = new SeasonTpl(seasons.Count);
                foreach (int sn in seasons)
                {
                    string link = $"{host}/lite/lme_uaflix?title={HttpUtility.UrlEncode(title)}&original_title={HttpUtility.UrlEncode(original_title)}&year={year}&serial=1&s={sn}&href={selectedId}";
                    seasonTpl.Append($"{sn}", link, sn.ToString());
                }

                return Content(
                    rjson ? seasonTpl.ToJson() : seasonTpl.ToHtml(),
                    rjson ? "application/json; charset=utf-8" : "text/html; charset=utf-8");
            }

            int targetSeason = s >= 0 ? s : seasons.First();
            var seasonEpisodes = normalizedEpisodes
                .Where(ep => ep.Season == targetSeason)
                .OrderBy(ep => ep.Episode)
                .ToList();

            if (seasonEpisodes.Count == 0)
                return OnError("lme_uaflix", refresh_proxy: true);

            var epTpl = new EpisodeTpl();
            foreach (var ep in seasonEpisodes)
            {
                string epName = !string.IsNullOrWhiteSpace(ep.Title) ? ep.Title : $"Серія {ep.Episode}";
                string callUrl = isModelB
                    ? $"{host}/lite/lme_uaflix?playback_id={selectedId}&season={ep.Season}&episode={ep.Episode}&title={HttpUtility.UrlEncode(title)}"
                    : $"{host}/lite/lme_uaflix?playback_id={ep.EpisodeId}&title={HttpUtility.UrlEncode(title)}";

                epTpl.Append(
                    name: epName,
                    title: title,
                    s: ep.Season.ToString(),
                    e: ep.Episode.ToString(),
                    link: accsArgs(callUrl),
                    method: "call",
                    streamlink: accsArgs($"{callUrl}&play=true"));
            }

            return Content(
                rjson ? epTpl.ToJson() : epTpl.ToHtml(),
                rjson ? "application/json; charset=utf-8" : "text/html; charset=utf-8");
        }

        private string BuildStreamUrl(OnlinesSettings init, string streamLink)
            => StreamHelper.BuildStreamUrl(init, streamLink, ModInit.ApnHostProvided, (s, l) => HostStreamProxy(s, l));

        private static void OnLog(string message)
        {
            if (!string.IsNullOrWhiteSpace(message))
                Console.WriteLine(message);
        }
    }
}
