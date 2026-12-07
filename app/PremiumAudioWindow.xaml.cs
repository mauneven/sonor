using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.Web.WebView2.Core;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using Windows.Graphics;
using WinRT.Interop;

namespace Sonor;

public sealed record PremiumAudioStateDto(
    [property: JsonPropertyName("videoId")] string VideoId,
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("pos")] double Pos,
    [property: JsonPropertyName("dur")] double Dur,
    [property: JsonPropertyName("ended")] bool Ended,
    [property: JsonPropertyName("afmt")] string Afmt,
    [property: JsonPropertyName("hasPlayer")] bool HasPlayer
);

/// Dedicated off-screen 480x360 tool window (no taskbar, no Alt+Tab, zero focus/scroll interference)
/// hosting YouTube Music's official player for authentic 256 kbps Premium audio.
/// Uses a zero-polling push model (WebMessageReceived at 4 Hz) so MainWindow's UI thread NEVER freezes,
/// and enforces strict video_id verification so a wrong/radio song can NEVER play.
public sealed partial class PremiumAudioWindow : Window
{
    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int WS_EX_NOACTIVATE = 0x08000000;
    private const int SW_SHOWNOACTIVATE = 4;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    private bool _ready;
    private string? _targetVideoId;
    private double _volume = 85;
    private bool _muted;

    /// Fired at ~4 Hz from WebView2's push loop with verified state (zero ExecuteScriptAsync polling!).
    public event Action<PremiumAudioStateDto>? StateReceived;

    public PremiumAudioWindow()
    {
        this.InitializeComponent();

        // Hide from taskbar, Alt+Tab, and place completely off-screen at 480x360 so #movie_player mounts cleanly
        try { AppWindow.IsShownInSwitchers = false; } catch { }
        try { AppWindow.MoveAndResize(new RectInt32(-32000, -32000, 480, 360)); } catch { }
        try
        {
            if (AppWindow.Presenter is OverlappedPresenter presenter)
            {
                presenter.IsMinimizable = false;
                presenter.IsMaximizable = false;
                presenter.IsResizable = false;
                presenter.SetBorderAndTitleBar(false, false);
            }
        }
        catch { }

        var hwnd = WindowNative.GetWindowHandle(this);
        int exStyle = GetWindowLong(hwnd, GWL_EXSTYLE);
        SetWindowLong(hwnd, GWL_EXSTYLE, exStyle | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE);
        ShowWindow(hwnd, SW_SHOWNOACTIVATE);
    }

    public async Task<bool> EnsureReadyAsync()
    {
        if (_ready && AudioWebView.CoreWebView2 is not null) return true;

        try
        {
            var env = await WebViewEnv.GetSharedEnvironmentAsync();
            await AudioWebView.EnsureCoreWebView2Async(env);
            var core = AudioWebView.CoreWebView2;
            if (core is null) return false;

            // Block ALL script dialogs (never allow "Leave site?" popup!)
            core.Settings.AreDefaultScriptDialogsEnabled = false;
            core.Settings.AreDevToolsEnabled = false;
            core.ScriptDialogOpening += (_, args) =>
            {
                try { args.Accept(); } catch { }
            };

            // Drop heavy off-screen artwork/image and webfont downloads to keep CPU & RAM ultra-low and switches fast
            core.AddWebResourceRequestedFilter("*://lh3.googleusercontent.com/*", CoreWebView2WebResourceContext.Image);
            core.AddWebResourceRequestedFilter("*://i.ytimg.com/*", CoreWebView2WebResourceContext.Image);
            core.AddWebResourceRequestedFilter("*://yt3.ggpht.com/*", CoreWebView2WebResourceContext.Image);
            core.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.Font);
            core.WebResourceRequested += (_, args) =>
            {
                try
                {
                    args.Response = env.CreateWebResourceResponse(null, 204, "No Content", "");
                }
                catch { }
            };

            // Receive lightweight 4 Hz JSON push updates from WebView2 (ZERO ExecuteScriptAsync polling!)
            core.WebMessageReceived += (_, args) =>
            {
                try
                {
                    var json = args.TryGetWebMessageAsString();
                    if (string.IsNullOrEmpty(json)) return;
                    var dto = JsonSerializer.Deserialize<PremiumAudioStateDto>(json);
                    if (dto is not null)
                    {
                        StateReceived?.Invoke(dto);
                    }
                }
                catch { }
            };

            // Seed cookies from DPAPI session if WebView2 jar doesn't have Google auth yet
            await SyncSessionCookiesIfNeededAsync(core);

            // Inject beforeunload blocker + highest-bitrate audio format enforcer (256 kbps Opus 774 / AAC 141)
            // + strict videoId guard + 4 Hz push emitter
            await core.AddScriptToExecuteOnDocumentCreatedAsync(@"
                try {
                    const origAdd = Window.prototype.addEventListener;
                    Window.prototype.addEventListener = function(type, listener, options) {
                        if (type === 'beforeunload') return;
                        return origAdd.call(this, type, listener, options);
                    };
                    Object.defineProperty(window, 'onbeforeunload', { set: function(){}, get: function(){ return null; }, configurable: true });
                } catch {}

                // Pre-seed YouTube player bandwidth & quality prefs BEFORE base.js boots so ABR never starts at 128 kbps!
                try {
                    const nowMs = Date.now();
                    const expMs = nowMs + 30 * 24 * 3600 * 1000;
                    localStorage.setItem('yt-player-bandwidth', JSON.stringify({
                        data: JSON.stringify({ delay: 0.02, bps: 80000000 }),
                        expiration: expMs,
                        creation: nowMs
                    }));
                    localStorage.setItem('yt-player-quality', JSON.stringify({
                        data: JSON.stringify({ quality: 2160, previousQuality: 1080 }),
                        expiration: expMs,
                        creation: nowMs
                    }));
                } catch {}

                // Suppress Chromium/WebView2 MediaSession so Sonor's native Windows 11 SMTC is the ONLY media session
                try {
                    if (navigator.mediaSession) {
                        navigator.mediaSession.metadata = null;
                        navigator.mediaSession.playbackState = 'none';
                        Object.defineProperty(navigator.mediaSession, 'metadata', { get: () => null, set: () => {}, configurable: true });
                        Object.defineProperty(navigator.mediaSession, 'playbackState', { get: () => 'none', set: () => {}, configurable: true });
                        navigator.mediaSession.setActionHandler = () => {};
                        if (typeof navigator.mediaSession.setPositionState === 'function') {
                            navigator.mediaSession.setPositionState = () => {};
                        }
                    }
                } catch {}

                // Enforce highest available audio stream tier in /youtubei/v1/player responses so YouTube Music's
                // web ABR NEVER silently downgrades Premium 256 kbps (774 Opus / 141 AAC) or 160 kbps (251 Opus) to 128 kbps (140)!
                (function installAudioQualityEnforcer() {
                    const AUDIO_TIER_PRIORITY = { 774: 100, 141: 95, 251: 80, 140: 60, 250: 40, 249: 30, 139: 20 };

                    function filterPlayerResponse(data) {
                        try {
                            if (data && data.videoDetails && data.videoDetails.videoId) {
                                const vdId = String(data.videoDetails.videoId);
                                const vdLen = Number(data.videoDetails.lengthSeconds) || 0;
                                if (vdId && vdLen > 0) {
                                    window.__sonorRealDurations = window.__sonorRealDurations || {};
                                    window.__sonorRealDurations[vdId] = vdLen;
                                }
                            }
                            if (!data || !data.streamingData || !Array.isArray(data.streamingData.adaptiveFormats)) {
                                return data;
                            }
                            const formats = data.streamingData.adaptiveFormats;
                            const audioFormats = formats.filter(f => f && typeof f.mimeType === 'string' && f.mimeType.startsWith('audio/'));
                            if (audioFormats.length <= 1) return data;

                            const allItags = audioFormats.map(f => Number(f.itag) || 0);
                            const ranked = audioFormats.slice().sort((a, b) => {
                                const pa = AUDIO_TIER_PRIORITY[Number(a.itag)] || 0;
                                const pb = AUDIO_TIER_PRIORITY[Number(b.itag)] || 0;
                                if (pb !== pa) return pb - pa;
                                return (Number(b.bitrate) || 0) - (Number(a.bitrate) || 0);
                            });

                            const top = ranked[0];
                            const topItag = Number(top.itag) || 0;
                            const topBitrate = Number(top.bitrate) || 0;

                            // Keep ONLY the highest audio tier:
                            // - If 256 kbps Premium (774/141) is present, drop 251/140/250/249/139 completely!
                            // - Else if 160 kbps (251) is present, drop 140/250/249/139!
                            let keepAudio;
                            if (allItags.includes(774) || allItags.includes(141)) {
                                keepAudio = audioFormats.filter(f => Number(f.itag) === 774 || Number(f.itag) === 141);
                            } else if (topBitrate >= 135000 || allItags.includes(251)) {
                                keepAudio = audioFormats.filter(f => Number(f.itag) === 251 || Number(f.bitrate) >= Math.max(135000, topBitrate * 0.85));
                            } else {
                                keepAudio = [top];
                            }

                            if (keepAudio.length > 0) {
                                const nonAudio = formats.filter(f => !(f && typeof f.mimeType === 'string' && f.mimeType.startsWith('audio/')));
                                data.streamingData.adaptiveFormats = nonAudio.concat(keepAudio);
                                const keptItags = keepAudio.map(f => Number(f.itag) || 0);
                                window.__sonorLastAvailableItags = allItags.join(',');
                                window.__sonorLastKeptItags = keptItags.join(',');
                                if (window.chrome && window.chrome.webview) {
                                    window.chrome.webview.postMessage(JSON.stringify({
                                        videoId: (data.videoDetails && data.videoDetails.videoId) || window.__sonorTargetId || '',
                                        status: '__diag__',
                                        pos: 0,
                                        dur: 0,
                                        ended: false,
                                        afmt: 'avail=[' + allItags.join(',') + '] kept=[' + keptItags.join(',') + '] top=' + topItag + '(' + Math.round(topBitrate / 1000) + 'k)',
                                        hasPlayer: true
                                    }));
                                }
                            }
                        } catch {}
                        return data;
                    }

                    // Single volatile in-RAM preload slot for the next queued track (0 disk writes!)
                    window.__sonorPlayerReqTemplate = null;
                    window.__sonorPreloadedPlayer = null;
                    window.__sonorPreloadInFlight = '';

                    // 1. Intercept window.fetch for /youtubei/v1/player (serves RAM-preloaded response in 0ms + enforces 256kbps!)
                    try {
                        const origFetch = window.fetch;
                        window.__sonorOrigFetch = origFetch;
                        window.fetch = async function(input, init) {
                            const url = typeof input === 'string' ? input : (input && input.url ? input.url : '');
                            if (url.includes('/youtubei/v1/player')) {
                                let reqVid = '';
                                try {
                                    let rawBody = (init && typeof init.body === 'string') ? init.body : '';
                                    if (!rawBody && input && typeof input.clone === 'function') {
                                        rawBody = await input.clone().text();
                                    }
                                    if (rawBody) {
                                        const parsedReq = JSON.parse(rawBody);
                                        if (parsedReq && parsedReq.videoId) {
                                            reqVid = String(parsedReq.videoId);
                                        }
                                        // Capture live auth headers + client context template for background RAM preloading
                                        const hdrs = {};
                                        const srcHdrs = (init && init.headers) ? init.headers : (input && input.headers ? input.headers : null);
                                        if (srcHdrs) {
                                            if (typeof srcHdrs.forEach === 'function') {
                                                srcHdrs.forEach((v, k) => { hdrs[k] = v; });
                                            } else if (typeof srcHdrs === 'object') {
                                                Object.keys(srcHdrs).forEach(k => { hdrs[k] = srcHdrs[k]; });
                                            }
                                        }
                                        if (!hdrs['content-type'] && !hdrs['Content-Type']) {
                                            hdrs['Content-Type'] = 'application/json';
                                        }
                                        window.__sonorPlayerReqTemplate = { url, headers: hdrs, body: parsedReq };
                                    }
                                } catch {}

                                // Instant 0ms RAM hit if next track was preloaded!
                                const cached = window.__sonorPreloadedPlayer;
                                if (reqVid && cached && cached.videoId === reqVid && (Date.now() - cached.ts) < 300000) {
                                    window.__sonorPreloadedPlayer = null;
                                    if (window.chrome && window.chrome.webview) {
                                        window.chrome.webview.postMessage(JSON.stringify({
                                            videoId: reqVid,
                                            status: '__diag__',
                                            pos: 0,
                                            dur: 0,
                                            ended: false,
                                            afmt: 'RAM PRELOAD HIT (0ms player fetch!)',
                                            hasPlayer: true
                                        }));
                                    }
                                    return new Response(cached.text, {
                                        status: 200,
                                        statusText: 'OK',
                                        headers: { 'Content-Type': 'application/json; charset=UTF-8' }
                                    });
                                }

                                const resp = await origFetch.apply(this, arguments);
                                try {
                                    const clone = resp.clone();
                                    const json = await clone.json();
                                    const modified = filterPlayerResponse(json);
                                    const headers = new Headers(resp.headers);
                                    headers.delete('content-length');
                                    headers.delete('content-encoding');
                                    return new Response(JSON.stringify(modified), {
                                        status: resp.status,
                                        statusText: resp.statusText,
                                        headers
                                    });
                                } catch {}
                                return resp;
                            }
                            return origFetch.apply(this, arguments);
                        };
                    } catch {}

                    async function computeSapisidHash() {
                        try {
                            const m = document.cookie.match(/(?:^|;\s*)(?:__Secure-3PAPISID|SAPISID)=([^;]+)/);
                            if (!m || !m[1] || !window.crypto || !window.crypto.subtle) return '';
                            const ts = Math.floor(Date.now() / 1000);
                            const data = new TextEncoder().encode(ts + ' ' + m[1] + ' https://music.youtube.com');
                            const buf = await window.crypto.subtle.digest('SHA-1', data);
                            const hex = Array.from(new Uint8Array(buf)).map(b => b.toString(16).padStart(2, '0')).join('');
                            return 'SAPISIDHASH ' + ts + '_' + hex;
                        } catch { return ''; }
                    }

                    // Background volatile RAM preloader for the single next queued track
                    window.__sonorPreload = async function(nextVid) {
                        try {
                            if (!nextVid) return;
                            if (window.__sonorPreloadedPlayer && window.__sonorPreloadedPlayer.videoId === nextVid) return;
                            if (window.__sonorPreloadInFlight === nextVid) return;
                            const origFetch = window.__sonorOrigFetch || window.fetch;
                            if (!origFetch) return;

                            let reqUrl = '';
                            let reqHeaders = {};
                            let reqBody = null;

                            const tpl = window.__sonorPlayerReqTemplate;
                            if (tpl && tpl.url && tpl.body) {
                                reqUrl = tpl.url;
                                reqHeaders = Object.assign({}, tpl.headers);
                                reqBody = JSON.parse(JSON.stringify(tpl.body));
                            } else if (window.ytcfg && typeof window.ytcfg.get === 'function') {
                                const apiKey = window.ytcfg.get('INNERTUBE_API_KEY');
                                const ctx = window.ytcfg.get('INNERTUBE_CONTEXT');
                                if (!apiKey || !ctx) return;
                                reqUrl = 'https://music.youtube.com/youtubei/v1/player?key=' + encodeURIComponent(apiKey) + '&prettyPrint=false';
                                reqHeaders = {
                                    'Content-Type': 'application/json',
                                    'X-YouTube-Client-Name': String(window.ytcfg.get('INNERTUBE_CONTEXT_CLIENT_NAME') || 67),
                                    'X-YouTube-Client-Version': String(window.ytcfg.get('INNERTUBE_CONTEXT_CLIENT_VERSION') || ''),
                                    'X-Origin': 'https://music.youtube.com',
                                    'X-Goog-AuthUser': '0'
                                };
                                const vd = window.ytcfg.get('VISITOR_DATA');
                                if (vd) reqHeaders['X-Goog-Visitor-Id'] = vd;
                                const auth = await computeSapisidHash();
                                if (auth) reqHeaders['Authorization'] = auth;
                                reqBody = {
                                    context: JSON.parse(JSON.stringify(ctx)),
                                    contentCheckOk: true,
                                    racyCheckOk: true
                                };
                            } else {
                                return;
                            }

                            window.__sonorPreloadInFlight = nextVid;
                            reqBody.videoId = nextVid;
                            delete reqBody.playlistId;
                            delete reqBody.params;
                            delete reqBody.startTimeSecs;

                            const resp = await origFetch(reqUrl, {
                                method: 'POST',
                                headers: reqHeaders,
                                credentials: 'include',
                                body: JSON.stringify(reqBody)
                            });
                            if (!resp || !resp.ok) return;
                            const json = await resp.json();
                            const modified = filterPlayerResponse(json);
                            const text = JSON.stringify(modified);

                            // Only keep if still the requested preload slot
                            if (window.__sonorPreloadInFlight !== nextVid) return;
                            window.__sonorPreloadedPlayer = { videoId: nextVid, text, ts: Date.now() };

                            // Warm TCP/TLS + HTTP cache for first 256 KB of the top 256 kbps audio stream!
                            try {
                                const fmts = modified && modified.streamingData && modified.streamingData.adaptiveFormats;
                                if (Array.isArray(fmts)) {
                                    const topAudio = fmts.find(f => f && f.url && typeof f.mimeType === 'string' && f.mimeType.startsWith('audio/'));
                                    if (topAudio && topAudio.url) {
                                        origFetch(topAudio.url + '&range=0-262143', { method: 'GET', mode: 'cors', credentials: 'omit' }).catch(() => {});
                                    }
                                }
                            } catch {}
                        } catch {}
                        finally {
                            if (window.__sonorPreloadInFlight === nextVid) window.__sonorPreloadInFlight = '';
                        }
                    };

                    window.__sonorClearPreload = function() {
                        window.__sonorPreloadInFlight = '';
                        window.__sonorPreloadedPlayer = null;
                    };

                    // 2. Intercept XMLHttpRequest for /youtubei/v1/player
                    try {
                        const origOpen = XMLHttpRequest.prototype.open;
                        const origSend = XMLHttpRequest.prototype.send;
                        XMLHttpRequest.prototype.open = function(method, url) {
                            this.__sonorUrl = typeof url === 'string' ? url : String(url || '');
                            return origOpen.apply(this, arguments);
                        };
                        XMLHttpRequest.prototype.send = function() {
                            if (this.__sonorUrl && this.__sonorUrl.includes('/youtubei/v1/player')) {
                                this.addEventListener('readystatechange', function() {
                                    if (this.readyState === 4 && this.status === 200) {
                                        try {
                                            const parsed = JSON.parse(this.responseText);
                                            const modified = JSON.stringify(filterPlayerResponse(parsed));
                                            Object.defineProperty(this, 'responseText', { get: () => modified, configurable: true });
                                            Object.defineProperty(this, 'response', { get: () => modified, configurable: true });
                                        } catch {}
                                    }
                                });
                            }
                            return origSend.apply(this, arguments);
                        };
                    } catch {}

                    // 3. Intercept initial inline ytInitialPlayerResponse on watch?v=... page loads!
                    try {
                        let _ytInitResp = undefined;
                        Object.defineProperty(window, 'ytInitialPlayerResponse', {
                            configurable: true,
                            get() { return _ytInitResp; },
                            set(val) { _ytInitResp = filterPlayerResponse(val); }
                        });
                    } catch {}

                    // 4. Intercept JSON.parse as a catch-all for YouTube Music SPA embedded playerResponse blobs
                    try {
                        const origParse = JSON.parse;
                        JSON.parse = function() {
                            const res = origParse.apply(this, arguments);
                            if (res && typeof res === 'object' && res.streamingData && Array.isArray(res.streamingData.adaptiveFormats)) {
                                return filterPlayerResponse(res);
                            }
                            if (res && typeof res === 'object' && res.playerResponse && res.playerResponse.streamingData) {
                                filterPlayerResponse(res.playerResponse);
                            }
                            return res;
                        };
                    } catch {}
                })();

                // Read the exact target videoId and optional start time (?v=...&t=...s) from the URL from frame 0!
                const __initParams = new URLSearchParams(location.search);
                window.__sonorTargetId = __initParams.get('v') || '';
                window.__sonorVol = 85;
                window.__sonorMuted = false;
                window.__sonorEndedSent = false;
                window.__sonorCachedAfmt = '';
                window.__sonorLastAfmtCheck = 0;
                window.__sonorQualityApplied = false;
                window.__sonorPendingStartSecs = parseFloat((__initParams.get('t') || '').replace(/s$/i, '')) || 0;
                window.__sonorSeekTries = 0;
                window.__sonorMountedId = '';
                window.__sonorLockedDur = 0;

                window.__sonorSetTarget = function(videoId, vol, muted, startSecs) {
                    if (videoId) {
                        if (window.__sonorTargetId !== videoId) {
                            window.__sonorMountedId = '';
                            window.__sonorLockedDur = 0;
                            window.__sonorEndedSent = false;
                        }
                        window.__sonorTargetId = videoId;
                    }
                    window.__sonorVol = vol;
                    window.__sonorMuted = !!muted;
                    const parsedStart = Number(startSecs) || 0;
                    if (parsedStart > 0.5) {
                        window.__sonorPendingStartSecs = parsedStart;
                        window.__sonorSeekTries = 0;
                    }
                    window.__sonorApplyVol(vol, muted);
                };

                // Zero-reload in-page track switch using the already-mounted movie_player!
                // Returns 'in_page' when switched seamlessly without reloading WebView2, or 'need_nav' on cold boot.
                window.__sonorSwitchTo = function(videoId, vol, muted, startSecs) {
                    try {
                        if (!location.href.startsWith('https://music.youtube.com/')) return 'need_nav';
                        const p = document.getElementById('movie_player');
                        if (!p || typeof p.loadVideoById !== 'function') return 'need_nav';

                        window.__sonorTargetId = videoId;
                        window.__sonorMountedId = '';
                        window.__sonorLockedDur = 0;
                        window.__sonorVol = vol;
                        window.__sonorMuted = !!muted;
                        window.__sonorEndedSent = false;
                        window.__sonorCachedAfmt = '';
                        window.__sonorLastAfmtCheck = 0;
                        window.__sonorQualityApplied = false;
                        window.__sonorPendingStartSecs = Number(startSecs) || 0;
                        window.__sonorSeekTries = 0;

                        try {
                            p.setVolume(Math.round(vol));
                            if (muted) p.mute(); else p.unMute();
                        } catch {}

                        p.loadVideoById({ videoId: videoId, startSeconds: Number(startSecs) || 0 });
                        try { p.playVideo(); } catch {}
                        return 'in_page';
                    } catch {
                        return 'need_nav';
                    }
                };

                window.__sonorApplyVol = function(vol, muted) {
                    window.__sonorVol = vol;
                    window.__sonorMuted = !!muted;
                    const p = document.getElementById('movie_player');
                    if (p && typeof p.setVolume === 'function') {
                        try {
                            p.setVolume(Math.round(vol));
                            if (muted) p.mute(); else p.unMute();
                        } catch {}
                    }
                    const v = document.querySelector('video');
                    if (v) {
                        try { v.volume = Math.max(0, Math.min(1, vol / 100.0)); v.muted = !!muted; } catch {}
                    }
                };

                window.__sonorSetPaused = function(paused, vol, muted) {
                    window.__sonorVol = vol;
                    window.__sonorMuted = !!muted;
                    const p = document.getElementById('movie_player');
                    const v = document.querySelector('video');
                    if (paused) {
                        try { if (p && p.pauseVideo) p.pauseVideo(); } catch {}
                        try { if (v) v.pause(); } catch {}
                    } else {
                        window.__sonorEndedSent = false;
                        window.__sonorApplyVol && window.__sonorApplyVol(vol, muted);
                        try {
                            if (p) {
                                const ps = p.getPlayerState ? p.getPlayerState() : -1;
                                const dur = Number(p.getDuration ? p.getDuration() : 0) || 0;
                                const pos = Number(p.getCurrentTime ? p.getCurrentTime() : 0) || 0;
                                if (ps === 0 || (dur > 5 && pos >= dur - 1.2)) {
                                    if (p.seekTo) p.seekTo(0, true);
                                }
                                if (p.playVideo) p.playVideo();
                            }
                        } catch {}
                        try { if (v && v.paused) v.play().catch(() => {}); } catch {}
                    }
                };

                window.__sonorSeekSafe = function(secs, vol, muted, keepPlaying) {
                    window.__sonorPendingStartSecs = 0;
                    window.__sonorSeekTries = 0;
                    window.__sonorEndedSent = false;
                    window.__sonorApplyVol && window.__sonorApplyVol(vol, muted);
                    const p = document.getElementById('movie_player');
                    const target = window.__sonorTargetId || '';
                    const realDur = (window.__sonorRealDurations && target && window.__sonorRealDurations[target])
                        || window.__sonorLockedDur
                        || (p && p.getDuration ? Number(p.getDuration()) : 0)
                        || 0;
                    const safe = (realDur > 3) ? Math.max(0, Math.min(secs, realDur - 1.2)) : Math.max(0, secs);
                    if (p && typeof p.seekTo === 'function') {
                        try {
                            p.seekTo(safe, true);
                            if (keepPlaying && typeof p.playVideo === 'function') {
                                p.playVideo();
                            }
                        } catch {}
                    } else {
                        const v = document.querySelector('video');
                        if (v) {
                            try {
                                v.currentTime = safe;
                                if (keepPlaying && v.paused) v.play().catch(() => {});
                            } catch {}
                        }
                    }
                };

                window.__sonorStopAll = function() {
                    window.__sonorTargetId = '';
                    try {
                        const p = document.getElementById('movie_player');
                        if (p) {
                            if (p.mute) p.mute();
                            if (p.pauseVideo) p.pauseVideo();
                            if (p.stopVideo) p.stopVideo();
                        }
                    } catch {}
                    try {
                        document.querySelectorAll('video, audio').forEach(el => {
                            el.muted = true;
                            el.pause();
                        });
                    } catch {}
                };

                // Lightweight 4 Hz push loop running in Edge's separate renderer process (0 ms on Sonor UI thread!)
                setInterval(() => {
                    try {
                        const target = window.__sonorTargetId;
                        if (!target || !window.chrome || !window.chrome.webview) return;

                        const p = document.getElementById('movie_player');
                        if (!p || typeof p.getPlayerState !== 'function') {
                            window.chrome.webview.postMessage(JSON.stringify({
                                videoId: target, status: 'loading', pos: 0, dur: 0, ended: false, afmt: '', hasPlayer: false
                            }));
                            return;
                        }

                        const vdata = p.getVideoData ? p.getVideoData() : null;
                        const curId = (vdata && vdata.video_id) ? String(vdata.video_id) : '';

                        // STRICT TRACK GUARD: If YouTube Music switches away from our target song (e.g. gapless
                        // auto-advance at track end), stop the unwanted track immediately AND notify Sonor that
                        // our track ended so Sonor advances cleanly to OUR queue instead of stalling silently!
                        if (curId && curId !== target) {
                            try { p.pauseVideo(); } catch {}
                            const v = document.querySelector('video');
                            if (v) { try { v.pause(); } catch {} }
                            if (window.__sonorMountedId === target && !window.__sonorEndedSent) {
                                window.__sonorEndedSent = true;
                                const realD = (window.__sonorRealDurations && window.__sonorRealDurations[target]) || window.__sonorLockedDur || 0;
                                window.chrome.webview.postMessage(JSON.stringify({
                                    videoId: target,
                                    status: 'paused',
                                    pos: realD,
                                    dur: realD,
                                    ended: true,
                                    afmt: window.__sonorCachedAfmt || '',
                                    hasPlayer: true
                                }));
                            }
                            return;
                        }

                        // If player just mounted on our exact watch?v=target URL with empty curId, kick playback!
                        if (!curId) {
                            const urlVid = new URLSearchParams(location.search).get('v') || '';
                            if (urlVid === target) {
                                try {
                                    p.setVolume(Math.round(window.__sonorVol));
                                    if (window.__sonorMuted) p.mute(); else p.unMute();
                                    if (typeof p.playVideo === 'function') p.playVideo();
                                } catch {}
                                const v = document.querySelector('video');
                                if (v && v.paused && !v.ended) {
                                    try { v.play().catch(() => {}); } catch {}
                                }
                            }
                            window.chrome.webview.postMessage(JSON.stringify({
                                videoId: target, status: 'loading', pos: 0, dur: 0, ended: false, afmt: '', hasPlayer: true
                            }));
                            return;
                        }

                        // Exact target video is mounted (curId === target)!
                        if (curId === target) {
                            window.__sonorMountedId = curId;
                            if (!window.__sonorQualityApplied) {
                                window.__sonorQualityApplied = true;
                                try {
                                    p.setVolume(Math.round(window.__sonorVol));
                                    if (window.__sonorMuted) p.mute(); else p.unMute();
                                    if (typeof p.setPlaybackQualityRange === 'function') {
                                        p.setPlaybackQualityRange('hd1080', 'hd1080');
                                    }
                                } catch {}
                            }

                            const ps = p.getPlayerState();
                            const rawDur = Number(p.getDuration ? p.getDuration() : 0) || 0;
                            const realDur = (window.__sonorRealDurations && window.__sonorRealDurations[target]) || 0;
                            // IMMUNE TO GAPLESS INFLATION: YouTube Music expands MediaSource.duration when pre-buffering
                            // the next web track (e.g. 250s -> 326s). Always trust videoDetails.lengthSeconds or initial locked duration!
                            if (realDur > 1) {
                                window.__sonorLockedDur = realDur;
                            } else if (window.__sonorLockedDur <= 1 && rawDur > 1) {
                                window.__sonorLockedDur = rawDur;
                            }
                            const dur = window.__sonorLockedDur > 1 ? window.__sonorLockedDur : rawDur;
                            let pos = Number(p.getCurrentTime ? p.getCurrentTime() : 0) || 0;

                            // Enforce exact resume seek once movie_player is active and verify it actually landed!
                            if (window.__sonorPendingStartSecs > 0.5 && dur > 1) {
                                const targetSec = Math.min(window.__sonorPendingStartSecs, Math.max(0, dur - 1));
                                if (Math.abs(pos - targetSec) <= 2.0) {
                                    window.__sonorPendingStartSecs = 0;
                                    window.__sonorSeekTries = 0;
                                } else if (ps === 1 || ps === 3) {
                                    if ((window.__sonorSeekTries || 0) < 10) {
                                        window.__sonorSeekTries = (window.__sonorSeekTries || 0) + 1;
                                        try {
                                            if (typeof p.seekTo === 'function') p.seekTo(targetSec, true);
                                            const v = document.querySelector('video');
                                            if (v && Math.abs((v.currentTime || 0) - targetSec) > 2.0) {
                                                v.currentTime = targetSec;
                                            }
                                        } catch {}
                                        // Keep reported position pinned to target while seek settles (prevents 0:00 flash!)
                                        pos = targetSec;
                                    } else {
                                        window.__sonorPendingStartSecs = 0;
                                        window.__sonorSeekTries = 0;
                                    }
                                } else {
                                    pos = targetSec;
                                }
                            }

                            // Refresh audio format from getStatsForNerds every 4s (catches ABR step-ups 140 -> 251/774/141!)
                            const now = Date.now();
                            const intervalMs = window.__sonorCachedAfmt ? 4000 : 1200;
                            if (now - window.__sonorLastAfmtCheck > intervalMs) {
                                window.__sonorLastAfmtCheck = now;
                                try {
                                    if (p.getStatsForNerds) {
                                        const stats = p.getStatsForNerds();
                                        if (stats) {
                                            const raw = String(stats.afmt || stats.audio_fmt || stats.fmt || '');
                                            if (raw) window.__sonorCachedAfmt = raw;
                                        }
                                    }
                                    if (!window.__sonorCachedAfmt && performance && performance.getEntriesByType) {
                                        const entries = performance.getEntriesByType('resource');
                                        const stopAt = Math.max(0, entries.length - 30);
                                        for (let i = entries.length - 1; i >= stopAt; i--) {
                                            const n = entries[i].name || '';
                                            if (n.includes('videoplayback')) {
                                                const m = n.match(/[?&]itag=(774|141|251|140|250|249|139)\b/);
                                                if (m) { window.__sonorCachedAfmt = m[1]; break; }
                                            }
                                        }
                                    }
                                } catch {}
                            }

                            let status = 'loading';
                            let ended = false;
                            if (ps === 1) {
                                status = 'playing';
                                window.__sonorBufferSince = 0;
                            } else if (ps === 2) {
                                status = 'paused';
                                window.__sonorBufferSince = 0;
                            } else if (ps === 0) {
                                status = 'paused';
                                ended = true;
                                window.__sonorBufferSince = 0;
                            } else if (ps === 3) {
                                // Gentle stall watchdog: if YouTube MediaSource sits stuck buffering > 6s, nudge play once
                                const nowMs = Date.now();
                                if (!window.__sonorBufferSince) window.__sonorBufferSince = nowMs;
                                else if (nowMs - window.__sonorBufferSince > 6000) {
                                    window.__sonorBufferSince = nowMs;
                                    try { p.playVideo(); } catch {}
                                    const v = document.querySelector('video');
                                    if (v && v.paused && !v.ended) { try { v.play().catch(() => {}); } catch {} }
                                }
                            } else if (ps === -1 || ps === 5) {
                                // Unstarted or cued -> kick playback once
                                try { p.playVideo(); } catch {}
                            }

                            // Stop YouTube Music from auto-advancing to its own radio song at track end
                            // ONLY trigger near-end guard while actively playing (ps === 1) so paused tracks near the end never lock up!
                            if (ps === 1 && dur > 5 && pos >= dur - 0.45) {
                                ended = true;
                                status = 'paused';
                                try { p.pauseVideo(); } catch {}
                            }

                            if (ended && window.__sonorEndedSent) return;
                            if (ended) window.__sonorEndedSent = true;

                            window.chrome.webview.postMessage(JSON.stringify({
                                videoId: curId,
                                status,
                                pos,
                                dur,
                                ended,
                                afmt: window.__sonorCachedAfmt,
                                hasPlayer: true
                            }));
                        }
                    } catch {}
                }, 250);
            ");

            core.NavigationCompleted += async (_, args) =>
            {
                try
                {
                    AudioQualityHelper.LogDiagnostic($"PremiumAudioWindow NavigationCompleted ok={args.IsSuccess} url={core.Source}");
                    if (string.IsNullOrEmpty(core.Source) || !core.Source.Contains("music.youtube.com/watch", StringComparison.OrdinalIgnoreCase))
                        return;
                    var target = _targetVideoId ?? "";
                    var v = _volume.ToString("0.0", CultureInfo.InvariantCulture);
                    var m = _muted ? "true" : "false";
                    var s = _pendingStartSecs.ToString("0.00", CultureInfo.InvariantCulture);
                    _pendingStartSecs = 0;
                    await ExecJsAsync($"window.__sonorSetTarget && window.__sonorSetTarget('{target}', {v}, {m}, {s})");
                }
                catch (Exception ex)
                {
                    AudioQualityHelper.LogDiagnostic($"PremiumAudioWindow NavigationCompleted error: {ex.Message}");
                }
            };

            _ready = true;
            AudioQualityHelper.LogDiagnostic("PremiumAudioWindow initialized (push model, strict track guard)");
            return true;
        }
        catch (Exception ex)
        {
            AudioQualityHelper.LogDiagnostic($"PremiumAudioWindow init error: {ex.Message}");
            return false;
        }
    }

    private static async Task SyncSessionCookiesIfNeededAsync(CoreWebView2 core)
    {
        var saved = CoreBridge.GetSessionCookies();
        if (string.IsNullOrWhiteSpace(saved)) return;

        var existing = await core.CookieManager.GetCookiesAsync("https://music.youtube.com");
        bool hasAuth = existing.Any(c => c.Name == "__Secure-3PAPISID" || c.Name == "SAPISID");
        if (hasAuth)
        {
            AudioQualityHelper.LogDiagnostic("WebView2 already has active Google session cookies.");
            return;
        }

        int added = 0;
        foreach (var part in saved.Split(';'))
        {
            var eq = part.IndexOf('=');
            if (eq <= 0) continue;
            var name = part[..eq].Trim();
            var val = part[(eq + 1)..].Trim();
            if (string.IsNullOrEmpty(name) || string.IsNullOrEmpty(val)) continue;

            try
            {
                string domain = name.StartsWith("__Host-", StringComparison.Ordinal)
                    ? "music.youtube.com"
                    : ".youtube.com";
                var ck = core.CookieManager.CreateCookie(name, val, domain, "/");
                ck.IsSecure = true;
                ck.Expires = DateTimeOffset.UtcNow.AddDays(30).ToUnixTimeSeconds();
                if (name.Contains("3P", StringComparison.Ordinal))
                    ck.SameSite = CoreWebView2CookieSameSiteKind.None;
                core.CookieManager.AddOrUpdateCookie(ck);
                added++;
            }
            catch { }
        }
        AudioQualityHelper.LogDiagnostic($"Seeded {added} session cookies into WebView2.");
    }

    private double _pendingStartSecs;

    public async Task PlayVideoAsync(string videoId, double volume, bool muted, double startSeconds = 0)
    {
        _targetVideoId = videoId;
        _volume = volume;
        _muted = muted;
        _pendingStartSecs = Math.Max(0, startSeconds);

        if (!await EnsureReadyAsync() || AudioWebView.CoreWebView2 is null) return;
        if (_targetVideoId != videoId) return;

        var v = volume.ToString("0.0", CultureInfo.InvariantCulture);
        var m = muted ? "true" : "false";
        var s = _pendingStartSecs.ToString("0.00", CultureInfo.InvariantCulture);

        // 1. Fast path: switch tracks IN-PAGE via live movie_player.loadVideoById (0 page reload, uses RAM preload!)
        var switchRes = await ExecJsAsync($"window.__sonorSwitchTo ? window.__sonorSwitchTo('{videoId}', {v}, {m}, {s}) : 'need_nav'");
        if (_targetVideoId != videoId) return;
        if (switchRes.Contains("in_page", StringComparison.Ordinal))
        {
            _pendingStartSecs = 0;
            AudioQualityHelper.LogDiagnostic($"In-page instant switch in PremiumAudioWindow to {videoId} (start={s}s)");
            return;
        }

        // 2. Cold boot fallback: immediately mute/stop previous audio and navigate to watch?v={videoId}
        await ExecJsAsync("window.__sonorStopAll && window.__sonorStopAll()");
        if (_targetVideoId != videoId) return;

        try
        {
            string navUrl = _pendingStartSecs >= 1.0
                ? $"https://music.youtube.com/watch?v={videoId}&t={(int)Math.Floor(_pendingStartSecs)}s"
                : $"https://music.youtube.com/watch?v={videoId}";
            AudioQualityHelper.LogDiagnostic($"Cold navigating PremiumAudioWindow to {navUrl}");
            AudioWebView.CoreWebView2.Navigate(navUrl);
        }
        catch (Exception ex)
        {
            AudioQualityHelper.LogDiagnostic($"PremiumAudioWindow Navigate error for {videoId}: {ex.Message}");
        }
    }

    public Task PreloadVideoAsync(string videoId)
    {
        if (string.IsNullOrWhiteSpace(videoId) || !_ready) return Task.CompletedTask;
        return ExecJsAsync($"window.__sonorPreload && window.__sonorPreload('{videoId}')");
    }

    public Task ClearPreloadAsync()
    {
        if (!_ready) return Task.CompletedTask;
        return ExecJsAsync("window.__sonorClearPreload && window.__sonorClearPreload()");
    }

    private int _transportCommandSeq;
    private int _seekCommandSeq;

    public async Task PauseAsync()
    {
        int seq = System.Threading.Interlocked.Increment(ref _transportCommandSeq);
        // Tiny coalesce window prevents flooding WebView2 IPC on rapid Play/Pause spam while staying instant
        await Task.Delay(18);
        if (seq != _transportCommandSeq) return;
        var v = _volume.ToString("0.0", CultureInfo.InvariantCulture);
        var m = _muted ? "true" : "false";
        await ExecJsAsync($"window.__sonorSetPaused && window.__sonorSetPaused(true, {v}, {m})");
    }

    public async Task ResumeAsync()
    {
        int seq = System.Threading.Interlocked.Increment(ref _transportCommandSeq);
        await Task.Delay(18);
        if (seq != _transportCommandSeq) return;
        var v = _volume.ToString("0.0", CultureInfo.InvariantCulture);
        var m = _muted ? "true" : "false";
        await ExecJsAsync($"window.__sonorSetPaused && window.__sonorSetPaused(false, {v}, {m})");
    }

    public async Task SeekAsync(double secs, bool keepPlaying = true)
    {
        _pendingStartSecs = 0;
        int seq = System.Threading.Interlocked.Increment(ref _seekCommandSeq);
        if (seq != _seekCommandSeq) return;
        var s = secs.ToString("0.00", CultureInfo.InvariantCulture);
        var v = _volume.ToString("0.0", CultureInfo.InvariantCulture);
        var m = _muted ? "true" : "false";
        var kp = keepPlaying ? "true" : "false";
        await ExecJsAsync($"window.__sonorSeekSafe && window.__sonorSeekSafe({s}, {v}, {m}, {kp})");
    }

    public Task ApplyVolumeAsync(double volume, bool muted)
    {
        _volume = volume;
        _muted = muted;
        var v = volume.ToString("0.0", CultureInfo.InvariantCulture);
        var m = muted ? "true" : "false";
        return ExecJsAsync($"window.__sonorApplyVol && window.__sonorApplyVol({v}, {m})");
    }

    public Task StopAsync()
    {
        _targetVideoId = null;
        return ExecJsAsync("window.__sonorStopAll && window.__sonorStopAll()");
    }

    /// Clears YouTube session cookies (preserving accounts.google.com chooser cookies) on Sign Out.
    public async Task ClearYouTubeSessionAsync()
    {
        await StopAsync();
        if (!_ready || AudioWebView.CoreWebView2 is null) return;
        try
        {
            var core = AudioWebView.CoreWebView2;
            var ytCookies = await core.CookieManager.GetCookiesAsync("https://music.youtube.com");
            foreach (var ck in ytCookies)
            {
                if (ck.Domain.Contains("youtube.com", StringComparison.OrdinalIgnoreCase))
                    core.CookieManager.DeleteCookie(ck);
            }
            core.Navigate("about:blank");
        }
        catch (Exception ex)
        {
            AudioQualityHelper.LogDiagnostic($"ClearYouTubeSession error: {ex.Message}");
        }
    }

    private async Task<string> ExecJsAsync(string script)
    {
        if (!_ready || AudioWebView.CoreWebView2 is null) return string.Empty;
        try { return await AudioWebView.CoreWebView2.ExecuteScriptAsync(script) ?? string.Empty; }
        catch { return string.Empty; }
    }
}
