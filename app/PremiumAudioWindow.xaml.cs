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
    [property: JsonPropertyName("hasPlayer")] bool HasPlayer,
    [property: JsonPropertyName("request")] long Request,
    [property: JsonPropertyName("averageKbps")] int AverageKbps = 0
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
    private Task<bool>? _initialization;
    private long _request;
    private bool _closed;
    public bool PreferMaximum { get; }
    private string? _targetVideoId;
    private double _volume = 85;
    private bool _muted;

    /// Fired at ~4 Hz from WebView2's push loop with verified state (zero ExecuteScriptAsync polling!).
    public event Action<PremiumAudioStateDto>? StateReceived;

    public PremiumAudioWindow(bool preferMaximum)
    {
        PreferMaximum = preferMaximum;
        this.InitializeComponent();
        Closed += (_, _) =>
        {
            _closed = true;
            _request++;
            _targetVideoId = null;
            try { AudioWebView.Close(); } catch { }
        };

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

    public Task<bool> EnsureReadyAsync() => _initialization ??= InitializePlayerAsync();

    private async Task<bool> InitializePlayerAsync()
    {
        if (_ready && AudioWebView.CoreWebView2 is not null) return true;

        try
        {
            var env = await WebViewEnv.GetSharedEnvironmentAsync();
            if (_closed) return false;
            await AudioWebView.EnsureCoreWebView2Async(env);
            if (_closed) return false;
            var core = AudioWebView.CoreWebView2;
            if (core is null) return false;
            core.IsMuted = true;
            // The audio host has no visible surface. Keep scripts and audio active
            // while letting WebView2 reclaim memory from its background processes.
            try { core.MemoryUsageTargetLevel = CoreWebView2MemoryUsageTargetLevel.Low; }
            catch (NotImplementedException) { } // Older installed runtimes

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
                    if (_closed || !args.Source.StartsWith("https://music.youtube.com/", StringComparison.Ordinal)) return;
                    var json = args.TryGetWebMessageAsString();
                    if (string.IsNullOrEmpty(json)) return;
                    var dto = JsonSerializer.Deserialize<PremiumAudioStateDto>(json);
                    if (dto is not null && dto.Request == _request && dto.VideoId == _targetVideoId)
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
            if (_closed) return false;
            var maxAudio = PreferMaximum ? "true" : "false";
            await core.AddScriptToExecuteOnDocumentCreatedAsync("(() => { if (window !== top || location.origin !== 'https://music.youtube.com') return; const preferMax = " + maxAudio + @";

                try {
                    const origAdd = Window.prototype.addEventListener;
                    Window.prototype.addEventListener = function(type, listener, options) {
                        if (type === 'beforeunload') return;
                        return origAdd.call(this, type, listener, options);
                    };
                    Object.defineProperty(window, 'onbeforeunload', { set: function(){}, get: function(){ return null; }, configurable: true });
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

                // Only prefer a top audio tier if the service offers it for the
                // current session. Leave the adaptive ladder intact on recovery.
                if (preferMax) {
                    function selectAudio(data) {
                        const stream = data?.streamingData;
                        const formats = stream?.adaptiveFormats;
                        if (!Array.isArray(formats)) return false;
                        const isAudio = f => f?.mimeType?.startsWith('audio/');
                        const best = formats.filter(f => isAudio(f) && [774, 141].includes(Number(f.itag))
                            && f.audioTrack?.audioIsDefault !== false);
                        if (!best.length) return false;
                        stream.adaptiveFormats = formats.filter(f => !isAudio(f)).concat(best);
                        return true;
                    }
                    const fetchPlayer = window.fetch;
                    window.fetch = async function(input, init) {
                        const resp = await fetchPlayer.apply(this, arguments);
                        if (!resp.ok || !resp.url.startsWith('https://music.youtube.com/youtubei/v1/player')) return resp;
                        try {
                            const data = await resp.clone().json();
                            if (!selectAudio(data)) return resp;
                            const headers = new Headers(resp.headers);
                            headers.delete('content-length');
                            headers.delete('content-encoding');
                            return new Response(JSON.stringify(data), {status: resp.status, headers});
                        } catch { return resp; }
                    };
                    let initial;
                    Object.defineProperty(window, 'ytInitialPlayerResponse', {
                        configurable: true,
                        get() { return initial; },
                        set(data) { initial = data; try { selectAudio(data); } catch {} }
                    });
                }

                // Read the exact target videoId and optional start time (?v=...&t=...s) from the URL from frame 0!
                const __initParams = new URLSearchParams(location.search);
                window.__sonorTargetId = '';
                window.__sonorRequest = 0;
                window.__sonorVol = 85;
                window.__sonorMuted = true;
                window.__sonorPaused = false;
                window.__sonorEndedSent = false;
                window.__sonorCachedAfmt = '';
                window.__sonorAverageKbps = 0;
                window.__sonorLastAfmtCheck = 0;
                window.__sonorVolumeApplied = false;
                window.__sonorPendingStartSecs = parseFloat((__initParams.get('t') || '').replace(/s$/i, '')) || 0;
                window.__sonorSeekTries = 0;
                window.__sonorMountedId = '';
                window.__sonorLockedDur = 0;

                window.__sonorSetTarget = function(videoId, vol, muted, startSecs, request) {
                    window.__sonorRequest = request;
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
                window.__sonorSwitchTo = function(videoId, vol, muted, startSecs, request) {
                    try {
                        if (!location.href.startsWith('https://music.youtube.com/')) return 'need_nav';
                        const p = document.getElementById('movie_player');
                        if (!p || typeof p.loadVideoById !== 'function') return 'need_nav';

                        window.__sonorRequest = request;
                        window.__sonorTargetId = videoId;
                        window.__sonorPaused = false;
                        window.__sonorMountedId = '';
                        window.__sonorLockedDur = 0;
                        window.__sonorVol = vol;
                        window.__sonorMuted = !!muted;
                        window.__sonorEndedSent = false;
                        window.__sonorCachedAfmt = '';
                        window.__sonorAverageKbps = 0;
                        window.__sonorLastAfmtCheck = 0;
                        window.__sonorVolumeApplied = false;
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
                    window.__sonorPaused = paused;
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
                    const realDur = window.__sonorLockedDur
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
                        if (!target || window.__sonorPaused || !window.chrome || !window.chrome.webview) return;

                        const p = document.getElementById('movie_player');
                        if (!p || typeof p.getPlayerState !== 'function') {
                            window.chrome.webview.postMessage(JSON.stringify({
                                request: window.__sonorRequest,
                                videoId: target, status: 'loading', pos: 0, dur: 0, ended: false, afmt: '', hasPlayer: false
                            }));
                            return;
                        }

                        if (p.getPlayerState() === -1 && p.getPlayerResponse?.()?.playabilityStatus?.status === 'ERROR') {
                            window.chrome.webview.postMessage(JSON.stringify({
                                request: window.__sonorRequest,
                                videoId: target, status: 'error', pos: 0, dur: 0, ended: false, afmt: '', hasPlayer: true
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
                                const realD = window.__sonorLockedDur || 0;
                                window.chrome.webview.postMessage(JSON.stringify({
                                    request: window.__sonorRequest,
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
                                request: window.__sonorRequest,
                                videoId: target, status: 'loading', pos: 0, dur: 0, ended: false, afmt: '', hasPlayer: true
                            }));
                            return;
                        }

                        // Exact target video is mounted (curId === target)!
                        if (curId === target) {
                            window.__sonorMountedId = curId;
                            if (!window.__sonorVolumeApplied) {
                                window.__sonorVolumeApplied = true;
                                try {
                                    p.setVolume(Math.round(window.__sonorVol));
                                    if (window.__sonorMuted) p.mute(); else p.unMute();
                                } catch {}
                            }

                            const ps = p.getPlayerState();
                            const rawDur = Number(p.getDuration ? p.getDuration() : 0) || 0;
                            const realDur = window.__sonorLockedDur || Number(p.getPlayerResponse?.()?.videoDetails?.lengthSeconds) || 0;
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

                            // Only label the active format. An offered Premium stream
                            // may never have been selected by the adaptive player.
                            const now = Date.now();
                            const intervalMs = window.__sonorCachedAfmt ? 4000 : 1200;
                            if (now - window.__sonorLastAfmtCheck > intervalMs) {
                                window.__sonorLastAfmtCheck = now;
                                let raw;
                                try { raw = p.getVideoStats?.()?.afmt; } catch {}
                                if (!raw) {
                                    try {
                                        const stats = p.getStatsForNerds?.();
                                        raw = stats?.afmt || stats?.audio_fmt ||
                                            String(stats?.codecs || '').split('/').pop().match(/(?:opus|mp4a[\d.]*)\s*\((\d+)\)/i)?.[1];
                                    } catch {}
                                }
                                if (raw) {
                                    window.__sonorCachedAfmt = String(raw);
                                    window.__sonorAverageKbps = 0;
                                    try {
                                        const response = p.getPlayerResponse?.();
                                        if (response?.videoDetails?.videoId === curId) {
                                            const format = response.streamingData?.adaptiveFormats?.find(
                                                f => Number(f.itag) === Number(raw) && f.mimeType?.startsWith('audio/'));
                                            window.__sonorAverageKbps = Math.round(format?.averageBitrate / 1000) || 0;
                                        }
                                    } catch {}
                                }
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
                                request: window.__sonorRequest,
                                videoId: curId,
                                status,
                                pos,
                                dur,
                                ended,
                                afmt: window.__sonorCachedAfmt,
                                averageKbps: window.__sonorAverageKbps,
                                hasPlayer: true
                            }));
                        }
                    } catch {}
                }, 250);
            })();");

            core.ProcessFailed += (_, args) =>
            {
                if (args.ProcessFailedKind is CoreWebView2ProcessFailedKind.BrowserProcessExited
                    or CoreWebView2ProcessFailedKind.RenderProcessExited)
                    ReportFailure();
            };

            core.DOMContentLoaded += async (_, _) =>
            {
                try
                {
                    if (_closed || _targetVideoId is not { } target ||
                        !core.Source.StartsWith("https://music.youtube.com/watch?v=" + Uri.EscapeDataString(target),
                            StringComparison.Ordinal)) return;
                    var request = _request;
                    // Only an explicit signed-out response is conclusive. A missing
                    // config key or a slow document must not disable Premium.
                    if (PreferMaximum && await ExecJsAsync("window.ytcfg?.get?.('LOGGED_IN') === false") == "true")
                    {
                        if (!_closed && request == _request && target == _targetVideoId)
                            StateReceived?.Invoke(new PremiumAudioStateDto(target, "signed_out", 0, 0, false, "", false, request));
                        return;
                    }
                    if (_closed || request != _request) return;
                    var v = _volume.ToString("0.0", CultureInfo.InvariantCulture);
                    var m = _muted ? "true" : "false";
                    var s = _pendingStartSecs.ToString("0.00", CultureInfo.InvariantCulture);
                    _pendingStartSecs = 0;
                    await ExecJsAsync($"window.__sonorSetTarget && window.__sonorSetTarget({JsonSerializer.Serialize(target)}, {v}, {m}, {s}, {request})");
                    if (!_closed && request == _request)
                        core.IsMuted = _muted;
                }
                catch (Exception ex)
                {
                    AudioQualityHelper.LogDiagnostic($"PremiumAudioWindow DOMContentLoaded error: {ex.Message}");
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
        var existing = await core.CookieManager.GetCookiesAsync("https://music.youtube.com");
        if (string.IsNullOrWhiteSpace(saved))
        {
            if (!existing.Any(c => c.Name is "__Secure-3PAPISID" or "SAPISID")) return;
            // A previously released host may have left cookies in the shared profile.
            foreach (var cookie in existing)
                core.CookieManager.DeleteCookie(cookie);
            return;
        }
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

    private void ReportFailure()
    {
        if (_closed || _targetVideoId is not { } videoId) return;
        StateReceived?.Invoke(new PremiumAudioStateDto(videoId, "error", 0, 0, false, "", false, _request));
    }

    private double _pendingStartSecs;

    public async Task PlayVideoAsync(string videoId, double volume, bool muted, double startSeconds = 0)
    {
        var request = ++_request;
        _transportCommandSeq++;
        _targetVideoId = videoId;
        _volume = volume;
        _muted = muted;
        _pendingStartSecs = Math.Max(0, startSeconds);

        if (!await EnsureReadyAsync() || AudioWebView.CoreWebView2 is null) return;
        if (_closed || _request != request) return;

        var v = volume.ToString("0.0", CultureInfo.InvariantCulture);
        var m = muted ? "true" : "false";
        var s = _pendingStartSecs.ToString("0.00", CultureInfo.InvariantCulture);

        AudioWebView.CoreWebView2.IsMuted = true;
        // Reuse the mounted player for consecutive tracks.
        var switchRes = await ExecJsAsync($"window.__sonorSwitchTo ? window.__sonorSwitchTo({JsonSerializer.Serialize(videoId)}, {v}, {m}, {s}, {request}) : 'need_nav'");
        if (_closed || _request != request) return;
        if (switchRes.Contains("in_page", StringComparison.Ordinal))
        {
            _pendingStartSecs = 0;
            AudioWebView.CoreWebView2.IsMuted = _muted;
            AudioQualityHelper.LogDiagnostic($"In-page instant switch in PremiumAudioWindow to {videoId} (start={s}s)");
            return;
        }

        // 2. Cold boot fallback: immediately mute/stop previous audio and navigate to watch?v={videoId}
        await ExecJsAsync("window.__sonorStopAll && window.__sonorStopAll()");
        if (_closed || _request != request) return;

        try
        {
            var encodedId = Uri.EscapeDataString(videoId);
            string navUrl = _pendingStartSecs >= 1.0
                ? $"https://music.youtube.com/watch?v={encodedId}&t={(int)Math.Floor(_pendingStartSecs)}s"
                : $"https://music.youtube.com/watch?v={encodedId}";
            AudioWebView.CoreWebView2.Navigate(navUrl);
        }
        catch (Exception ex)
        {
            AudioQualityHelper.LogDiagnostic($"Audio navigation failed: {ex.GetType().Name}");
            throw;
        }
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
        if (_ready && !_closed && AudioWebView.CoreWebView2 is { } core)
            core.IsMuted = muted;
        var v = volume.ToString("0.0", CultureInfo.InvariantCulture);
        var m = muted ? "true" : "false";
        return ExecJsAsync($"window.__sonorApplyVol && window.__sonorApplyVol({v}, {m})");
    }

    public Task StopAsync()
    {
        _request++;
        _transportCommandSeq++;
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
        if (_closed || !_ready || AudioWebView.CoreWebView2 is null) return string.Empty;
        try { return await AudioWebView.CoreWebView2.ExecuteScriptAsync(script) ?? string.Empty; }
        catch { return string.Empty; }
    }
}
