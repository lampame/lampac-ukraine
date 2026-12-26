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
            string resolvedAccount = ResolveAccountIdentity(account_email);
            string resolvedKey = ResolveAesGcmKey(null, resolvedAccount);
            var auth = new UaflixAuth(init, memoryCache, OnLog, proxyManager, resolvedKey);
            var client = new UaflixV1Client(init, hybridCache, OnLog, proxyManager, httpHydra, auth);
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

        [HttpGet]
        [Microsoft.AspNetCore.Authorization.AllowAnonymous]
        [Route("/bind/uaflix")]
        [Route("lite/lme_uaflix/bind")]
        public async Task<ActionResult> Bind(
            [FromQuery(Name = "action")] string action = null,
            [FromQuery(Name = "device_code")] string device_code = null,
            [FromQuery(Name = "aesGcmKey")] string aesGcmKey = null,
            [FromQuery(Name = "account_email")] string account_email = null,
            [FromHeader(Name = "X-Device-Secret")] string device_secret = null)
        {
            // УВАГА: параметр не можна лишати без [FromQuery]. MVC кладе в RouteData
            // значення "action" = "Bind" (ім'я методу), а Route має вищий приоритет
            // за Query у model binding. Через це ?action=poll ніколи не доходив до
            // гілки poll, і кожен полінг стартував новий device-code.
            string resolvedAccount = ResolveAccountIdentity(account_email);

            string resolvedKey = ResolveAesGcmKey(aesGcmKey, resolvedAccount);
            if (string.IsNullOrWhiteSpace(resolvedKey))
            {
                return BindError("Відсутній параметр aesGcmKey",
                    "Відкрийте /kit та увійдіть знову, після чого повторіть прив'язку UAFlix.");
            }

            if (string.IsNullOrWhiteSpace(HttpContext.Request.Cookies["aesgcmkey"]))
            {
                HttpContext.Response.Cookies.Append("aesgcmkey", resolvedKey, new Microsoft.AspNetCore.Http.CookieOptions
                {
                    HttpOnly = true,
                    SameSite = Microsoft.AspNetCore.Http.SameSiteMode.Lax,
                    Path = "/"
                });
            }

            var init = this.init;
            var auth = new UaflixAuth(init, memoryCache, OnLog, proxyManager, resolvedKey);

            if (string.Equals(action, "poll", StringComparison.OrdinalIgnoreCase))
            {
                if (string.IsNullOrWhiteSpace(device_code))
                    return Json(new { status = "error", error = "missing_device_code" });

                var poll = await auth.PollDeviceAuthAsync(device_code, device_secret);
                if (poll == null)
                    return Json(new { status = "pending", poll_interval_seconds = 5 });

                // approved → ok (сумісність із фронтендом bind-сторінки)
                string pollStatus = poll.normalizedStatus;

                if (pollStatus == "ok")
                {
                    OnLog($"[lme_uaflix] Bind: пристрій підтверджено, limit_reached={poll.devices?.limit_reached}, signed_out={poll.devices?.signed_out}");
                    return Json(new
                    {
                        status = "ok",
                        poll_interval_seconds = poll.poll_interval_seconds,
                        limit_reached = poll.devices?.limit_reached == true,
                        signed_out = poll.devices?.signed_out ?? 0
                    });
                }

                if (pollStatus == "pending")
                    return Json(new { status = "pending", poll_interval_seconds = poll.poll_interval_seconds ?? 5 });

                return Json(new { status = pollStatus, error = poll.error, poll_interval_seconds = poll.poll_interval_seconds });
            }

            // /bind/uaflix — тільки device-auth: рівно один device/start на відкриття сторінки
            var start = await auth.StartDeviceAuthAsync();
            string authCode = start?.code;
            if (start == null || string.IsNullOrWhiteSpace(authCode))
                return BindError("UAFlix недоступний", "Не вдалося ініціювати авторизацію. Спробуйте ще раз пізніше.");

            var previousRecord = UaflixBindCrypto.TryLoadRecord(resolvedKey);
            string rebindNote = previousRecord?.needs_rebind == true
                ? "<p style='color:#b45309;font-weight:600;'>Попередня прив'язка недійсна — виконайте нову.</p>"
                : string.Empty;

            int intervalSec = Math.Max(3, start.poll_interval_seconds ?? 5);
            bool hasVerifyUrl = !string.IsNullOrWhiteSpace(start.verification_url);

            string verifyBlock = hasVerifyUrl
                ? $"<p>Відкрийте <a href='{HtmlEnc(start.verification_url)}' target='_blank' rel='noopener'>{HtmlEnc(start.verification_url)}</a> або відскануйте QR-код:</p>"
                : "<p>Відкрийте застосунок UAFlix на телефоні, зайдіть у розділ пристроїв і введіть код:</p>";

            string qrBlock = hasVerifyUrl ? "<div id='qr' style='margin:16px 0;'></div>" : string.Empty;

            string html = $$"""
<!doctype html>
<html lang='uk'>
<head>
<meta charset='utf-8'>
<meta name='viewport' content='width=device-width, initial-scale=1'>
<title>Прив'язка UAFlix</title>
<style>
  body { font-family: -apple-system, Segoe UI, Roboto, sans-serif; max-width: 520px; margin: 40px auto; padding: 0 20px; color: #111; line-height: 1.5; }
  .code { font-size: 32px; font-weight: 700; letter-spacing: 4px; font-family: ui-monospace, Menlo, monospace; background: #f3f4f6; border-radius: 10px; padding: 12px 16px; display: inline-block; }
  #status { margin-top: 16px; font-weight: 600; }
  .hint { color: #555; font-size: 14px; }
  button { margin-top: 16px; margin-right: 8px; padding: 10px 18px; font-size: 15px; border-radius: 8px; border: 0; background: #2563eb; color: #fff; cursor: pointer; }
  button[hidden] { display: none; }
</style>
</head>
<body>
  <h2>Прив'язка акаунта UAFlix</h2>
  {{rebindNote}}
  {{verifyBlock}}
  {{qrBlock}}
  <p>Код пристрою:</p>
  <div class='code' id='device-code'>{{HtmlEnc(authCode)}}</div>
  <p id='status'>Очікування підтвердження...</p>
  <p class='hint' id='hint'>Не закривайте цю сторінку до завершення прив'язки.</p>
  <button id='restart' hidden onclick='window.location.reload()'>Новий код</button>
  <button id='gotokit' hidden onclick='window.location.href="/kit"'>Перейти в /kit</button>
  <script>
    const code = {{Js(authCode)}};
    const deviceSecret = {{Js(start.device_secret)}};
    const aesKey = {{Js(resolvedKey)}};
    const accountEmail = {{Js(resolvedAccount ?? "")}};
    const verifyUrl = {{Js(start.verification_url ?? "")}};
    const initialIntervalMs = {{intervalSec * 1000}};

    (function () {
      const qrEl = document.getElementById('qr');
      if (!qrEl || !verifyUrl) return;
      function draw() {
        try {
          const qr = new QRCodeStyling({ width: 220, height: 220, data: verifyUrl, dotsOptions: { color: '#111827' }, backgroundOptions: { color: '#ffffff' } });
          qrEl.innerHTML = '';
          qr.append(qrEl);
        } catch (e) {}
      }
      if (window.QRCodeStyling) { draw(); return; }
      const sc = document.createElement('script');
      sc.src = 'https://cdn.jsdelivr.net/npm/qr-code-styling@1.6.0-rc.1/lib/qr-code-styling.js';
      sc.onload = draw;
      document.head.appendChild(sc);
    })();

    const statusEl = document.getElementById('status');
    const hintEl = document.getElementById('hint');
    const restartBtn = document.getElementById('restart');
    const kitBtn = document.getElementById('gotokit');
    let intervalMs = initialIntervalMs;
    let stopped = false;
    let failures = 0;

    function stop(text, showRestart, showKit) {
      stopped = true;
      if (text) statusEl.textContent = text;
      if (showRestart) restartBtn.hidden = false;
      if (showKit) kitBtn.hidden = false;
    }

    async function poll() {
      if (stopped) return;
      try {
        let url = '/bind/uaflix?action=poll&device_code=' + encodeURIComponent(code);
        if (aesKey) url += '&aesGcmKey=' + encodeURIComponent(aesKey);
        if (accountEmail) url += '&account_email=' + encodeURIComponent(accountEmail);
        const headers = { 'Accept': 'application/json' };
        if (deviceSecret) headers['X-Device-Secret'] = deviceSecret;
        const r = await fetch(url, { headers: headers, cache: 'no-store' });
        const ct = r.headers.get('content-type') || '';
        if (!r.ok || ct.indexOf('application/json') === -1) throw new Error('unexpected response');
        const d = await r.json();
        failures = 0;
        if (d.poll_interval_seconds) intervalMs = Math.max(3, d.poll_interval_seconds) * 1000;
        if (d.status === 'ok') {
          let text = "Акаунт успішно прив'язано!";
          if (d.limit_reached) {
            text += ' Досягнуто ліміт пристроїв: старі пристрої виведено з акаунта';
            if (d.signed_out) text += ' (' + d.signed_out + ')';
            text += '.';
          }
          statusEl.textContent = text;
          hintEl.textContent = "Токени збережено. Прив'язку завершено.";
          stop(null, false, true);
          return;
        }
        if (d.status === 'expired') {
          hintEl.textContent = 'Код діяв обмежений час. Натисніть «Новий код», щоб почати знову.';
          stop('Код прострочено.', true, false);
          return;
        }
        if (d.status === 'error') {
          statusEl.textContent = 'Помилка: ' + (d.error || 'невідома');
        }
      } catch (e) {
        failures++;
        if (failures >= 5) {
          hintEl.textContent = "Немає зв'язку із сервером. Перевірте з'єднання або натисніть «Новий код».";
        }
      }
      if (!stopped) setTimeout(poll, intervalMs);
    }

    setTimeout(poll, intervalMs);
  </script>
</body>
</html>
""";

            return Content(html, "text/html; charset=utf-8");
        }

        private ActionResult BindError(string title, string message)
        {
            string html = $$"""
<!doctype html>
<html lang='uk'>
<head><meta charset='utf-8'><title>{{HtmlEnc(title)}}</title></head>
<body style='font-family:sans-serif;max-width:520px;margin:40px auto;padding:20px;'>
  <h3>{{HtmlEnc(title)}}</h3>
  <p>{{HtmlEnc(message)}}</p>
</body>
</html>
""";
            return StatusCode(400, Content(html, "text/html; charset=utf-8"));
        }

        private static string Js(object value) => System.Text.Json.JsonSerializer.Serialize(value);

        private static string HtmlEnc(string value) => System.Net.WebUtility.HtmlEncode(value ?? string.Empty);

        private string ResolveAccountIdentity(string explicitAccountEmail)
        {
            if (!string.IsNullOrWhiteSpace(explicitAccountEmail))
                return explicitAccountEmail.Trim();

            if (!string.IsNullOrWhiteSpace(requestInfo?.user_uid))
                return requestInfo.user_uid.Trim();

            if (HttpContext?.Request?.Query != null && HttpContext.Request.Query.TryGetValue("account_email", out var qEmail) && !string.IsNullOrWhiteSpace(qEmail))
                return qEmail.ToString().Trim();

            if (HttpContext?.Request?.Cookies != null && HttpContext.Request.Cookies.TryGetValue("account_email", out var cEmail) && !string.IsNullOrWhiteSpace(cEmail))
                return cEmail.Trim();

            return null;
        }

        private string ResolveAesGcmKey(string queryKey, string accountIdentity = null)
        {
            string candidate = queryKey;
            if (string.IsNullOrWhiteSpace(candidate) && HttpContext?.Request?.Headers != null
                && HttpContext.Request.Headers.TryGetValue("X-Kit-AesGcm", out var headerVal))
                candidate = headerVal.ToString();

            if (string.IsNullOrWhiteSpace(candidate) && HttpContext?.Request?.Cookies != null
                && HttpContext.Request.Cookies.TryGetValue("aesgcmkey", out var cookieVal))
                candidate = cookieVal;

            if (string.IsNullOrWhiteSpace(candidate) && !string.IsNullOrWhiteSpace(accountIdentity))
                candidate = $"accsdb:{accountIdentity.Trim().ToLowerInvariant()}";

            return UaflixBindCrypto.NormalizeKey(candidate);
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
