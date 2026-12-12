// Copyright (c) Bili Copilot. All rights reserved.
// libVLC backend powered by LibVLCSharp (the official, maintained libVLC .NET binding).
// Replaces the hand-rolled P/Invoke layer: media state, events and DASH mux are now
// handled by the existing project instead of custom marshalling.

using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.Extensions.Logging;
using LibVLCSharp.Shared;

namespace BiliCopilot.PlayerEngine.LibVlc;

/// <summary>
/// A single playback request translated from <c>MpvPlayOptions</c> by <c>MpvClient</c>.
/// </summary>
internal sealed class PlayRequest
{
    public string Url { get; init; } = string.Empty;
    public List<string> AudioTracks { get; init; } = new();
    public Dictionary<string, string> HttpHeaders { get; init; } = new();
    public string? UserAgent { get; init; }
    public string? MediaName { get; init; }
    public double StartPosition { get; init; }
    public double InitialVolume { get; init; }
    public double InitialSpeed { get; init; }
    public IntPtr WindowHandle { get; init; }
}

/// <summary>
/// Wraps a LibVLCSharp <see cref="LibVLC"/> instance and one <see cref="MediaPlayer"/>.
/// </summary>
internal sealed class LibVlcEngine : IDisposable
{
    private static readonly object CoreLock = new();
    private static bool _coreInitialized;
    private static string? _corePath;

    // Fallback header defaults handed to the libvlc instance (config chain). They cover
    // input slaves (separate DASH audio) which do not receive the main media options.
    private const string DefaultHttpReferer = "https://www.bilibili.com";
    private const string DefaultHttpUserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/116.0.0.0 Safari/537.36 Edg/116.0.1938.69";

    private readonly ILogger? _logger;

    // The UI polls state from a timer thread while Dispose runs on the UI thread. Every
    // native call goes through this lock so a poll can never touch a released player.
    private readonly object _sync = new();
    private LibVLC? _libvlc;
    private MediaPlayer? _player;
    private Media? _currentMedia;
    private string? _pendingSubtitlePath;
    private bool _fullscreen;
    private bool _compactOverlay;
    private bool _disposed;

    public LibVlcEngine(ILogger? logger) => _logger = logger;

    /// <summary>
    /// Load the 32-bit libVLC runtime from <paramref name="mpvPath"/> (the host passes the
    /// VLC dll path, e.g. <c>Assets/libvlc/x86/libvlc.dll</c>) and create the instance.
    /// </summary>
    public void Initialize(string mpvPath)
    {
        var vlcDir = Path.GetDirectoryName(mpvPath);
        if (string.IsNullOrEmpty(vlcDir) || !File.Exists(mpvPath))
        {
            vlcDir = Path.Combine(AppContext.BaseDirectory, "libvlc");
            mpvPath = Path.Combine(vlcDir, "libvlc.dll");
        }

        if (!File.Exists(mpvPath))
        {
            throw new FileNotFoundException("找不到 libVLC 运行时 (libvlc.dll)。请将 32 位 VLC 运行时放置于 Assets/libvlc/x86/ 目录。", mpvPath);
        }

        // Core.Initialize is process-global and may only run once; all players share the
        // same bundled VLC directory, so subsequent engines reuse the first initialization.
        lock (CoreLock)
        {
            if (!_coreInitialized || !string.Equals(_corePath, vlcDir, StringComparison.OrdinalIgnoreCase))
            {
                Core.Initialize(vlcDir);
                _coreInitialized = true;
                _corePath = vlcDir;
            }
        }

        _logger?.LogInformation("已加载 libVLC (LibVLCSharp): {Path}", vlcDir);

        var pluginPath = Path.Combine(vlcDir, "plugins");
        var args = new List<string>
        {
            "--no-video-title-show",
            "--no-snapshot-preview",
            "--no-osd",
            "--quiet",
            "--no-overlay",
            // Pre-buffer ~4s of network so Bilibili DASH starts faster and does not
            // stall/rebuffer repeatedly (directly addresses slow video loading).
            "--network-caching=4000",
            // Instance-level HTTP defaults. Bilibili CDN rejects requests without a
            // referer (HTTP 403). Per-media options only cover the main stream, while
            // the separate DASH audio stream is attached as an input slave whose item
            // does not carry per-media options, so the fallback must live on the
            // libvlc instance config for audio to load at all.
            $"--http-referrer={DefaultHttpReferer}",
            $"--http-user-agent={DefaultHttpUserAgent}",
        };
        // Note: VLC 3.0.21 removed --plugin-path; plugins are loaded from the
        // "plugins" directory next to libvlc.dll automatically, so no extra hint is
        // needed (and passing the option only emits a deprecation warning).
        _ = pluginPath;

        LibVLC libvlc;
        MediaPlayer player;
        try
        {
            libvlc = new LibVLC(args.ToArray());
            player = new MediaPlayer(libvlc);
        }
        catch (Exception ex)
        {
            // Usually a VLCException from libvlc_new (missing plugins, bad args). Surface
            // the real cause: the host shows this message instead of hanging on "connecting".
            _logger?.LogError(ex, "创建 libVLC 实例失败: {Path}", vlcDir);
            throw new InvalidOperationException($"创建 libVLC 实例失败: {ex.Message}", ex);
        }

        player.EncounteredError += OnEncounteredError;
        lock (_sync)
        {
            _libvlc = libvlc;
            _player = player;
        }
    }

    private bool TryGetPlayer(out MediaPlayer player)
    {
        lock (_sync)
        {
            player = _player!;
            return !_disposed && _player is not null;
        }
    }

    private void OnEncounteredError(object? sender, EventArgs e)
        => _logger?.LogError("libVLC 播放错误 (EncounteredError)");

    public void SetWindow(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero || !TryGetPlayer(out var player))
        {
            return;
        }

        lock (_sync)
        {
            NativeMethods.libvlc_media_player_set_hwnd(player.NativeReference, hwnd);
        }
    }

    public void Play(PlayRequest req)
    {
        if (!TryGetPlayer(out var player) || _libvlc is null)
        {
            return;
        }

        _currentMedia?.Dispose();
        var media = new Media(_libvlc, req.Url, FromType.FromLocation);
        _currentMedia = media;

        // HTTP headers.
        if (!string.IsNullOrEmpty(req.UserAgent))
        {
            media.AddOption($":http-user-agent={req.UserAgent}");
        }

        if (req.HttpHeaders.Count > 0)
        {
            foreach (var kv in req.HttpHeaders)
            {
                var key = kv.Key.Trim();
                var value = kv.Value;
                if (string.Equals(key, "Referer", StringComparison.OrdinalIgnoreCase))
                {
                    media.AddOption($":http-referrer={value}");
                }
                else
                {
                    // libVLC 3.0's HTTP access only exposes referrer / user-agent; it has no
                    // way to send a Cookie or any other custom header, so those are dropped
                    // instead of being passed as unknown options.
                    _logger?.LogDebug("libVLC 3 不支持自定义请求头 {Header}, 已忽略", key);
                }
            }
        }

        // Separate audio streams muxed in via input-slave.
        foreach (var audio in req.AudioTracks)
        {
            if (!string.IsNullOrEmpty(audio))
            {
                media.AddOption($":input-slave={audio}");
            }
        }

        // Start offset as a media option: setting Time right after Play() is unreliable
        // because the input is still opening (DASH slaves make that phase longer).
        if (req.StartPosition > 0)
        {
            media.AddOption($":start-time={req.StartPosition.ToString(System.Globalization.CultureInfo.InvariantCulture)}");
        }

        // External subtitle (.srt) loaded as a media slave.
        if (!string.IsNullOrEmpty(_pendingSubtitlePath))
        {
            media.AddOption($":sub-file={_pendingSubtitlePath}");
            _pendingSubtitlePath = null;
        }

        lock (_sync)
        {
            player.Media = media;

            if (req.WindowHandle != IntPtr.Zero)
            {
                NativeMethods.libvlc_media_player_set_hwnd(player.NativeReference, req.WindowHandle);
            }

            var started = player.Play();
            if (!started)
            {
                _logger?.LogError("播放启动失败");
                return;
            }
        }

        // Initial volume / rate. libVLC keeps both per player across media, so this only
        // matters on the first play.
        SetVolume((int)Math.Clamp(req.InitialVolume, 0, 200));
        if (req.InitialSpeed > 0)
        {
            SetRate((float)req.InitialSpeed);
        }
    }

    public void Pause()
    {
        if (TryGetPlayer(out var player))
        {
            lock (_sync)
            {
                // SetPause is deterministic. MediaPlayer.Pause() toggles, which would
                // resume an already paused player (the host pauses before every new media).
                player.SetPause(true);
            }
        }
    }

    public void Resume()
    {
        if (TryGetPlayer(out var player))
        {
            lock (_sync)
            {
                player.SetPause(false);
                player.Play();
            }
        }
    }

    public void Stop()
    {
        if (!TryGetPlayer(out var player))
        {
            return;
        }

        lock (_sync)
        {
            player.Stop();
            _currentMedia?.Dispose();
            _currentMedia = null;
        }
    }

    public void SetRate(float rate)
    {
        if (TryGetPlayer(out var player))
        {
            lock (_sync)
            {
                player.SetRate(rate);
            }
        }
    }

    public float GetRate()
    {
        if (!TryGetPlayer(out var player))
        {
            return 1f;
        }

        lock (_sync)
        {
            return player.Rate;
        }
    }

    public void SetVolume(int volume)
    {
        if (TryGetPlayer(out var player))
        {
            lock (_sync)
            {
                player.Volume = volume;
            }
        }
    }

    public int GetVolume()
    {
        if (!TryGetPlayer(out var player))
        {
            return 0;
        }

        lock (_sync)
        {
            return player.Volume;
        }
    }

    public void SetMute(bool mute)
    {
        if (TryGetPlayer(out var player))
        {
            lock (_sync)
            {
                player.Mute = mute;
            }
        }
    }

    public void SetTime(long ms)
    {
        if (TryGetPlayer(out var player))
        {
            lock (_sync)
            {
                player.Time = ms;
            }
        }
    }

    public long GetTime()
    {
        if (!TryGetPlayer(out var player))
        {
            return 0;
        }

        lock (_sync)
        {
            return player.Time;
        }
    }

    public long GetLength()
    {
        if (!TryGetPlayer(out var player))
        {
            return 0;
        }

        lock (_sync)
        {
            return player.Length;
        }
    }

    public int GetState()
    {
        if (!TryGetPlayer(out var player))
        {
            return NativeMethods.LIBVLC_ENDED;
        }

        lock (_sync)
        {
            return (int)player.State;
        }
    }

    // Fullscreen / compact overlay are window-presenter concerns owned by the host
    // (WinUI AppWindow). libvlc must NOT toggle its embedded video window here; the host
    // polls this desired state and switches the presenter itself.
    public void SetFullscreen(bool full) => _fullscreen = full;

    public bool GetFullscreen() => _fullscreen;

    public void SetCompactOverlay(bool compactOverlay) => _compactOverlay = compactOverlay;

    public bool GetCompactOverlay() => _compactOverlay;

    public void SetAudioTrack(int track)
    {
        if (TryGetPlayer(out var player))
        {
            lock (_sync)
            {
                player.SetAudioTrack(track);
            }
        }
    }

    public void SetExternalSubtitle(string path)
    {
        _pendingSubtitlePath = path;

        // Selecting a subtitle while a stream is already playing has to be applied to the
        // running media player; an option added now only takes effect on the next Play().
        if (!TryGetPlayer(out var player) || !File.Exists(path))
        {
            return;
        }

        lock (_sync)
        {
            if (player.Media is null)
            {
                return;
            }

            try
            {
                var uri = new Uri(path).AbsoluteUri;
                if (player.AddSlave(MediaSlaveType.Subtitle, uri, true))
                {
                    _pendingSubtitlePath = null;
                }
            }
            catch (Exception ex)
            {
                _logger?.LogWarning(ex, "动态加载字幕失败, 将在下次播放时生效: {Path}", path);
            }
        }
    }

    public IntPtr PlayerHandle
    {
        get
        {
            if (!TryGetPlayer(out var player))
            {
                return IntPtr.Zero;
            }

            lock (_sync)
            {
                return player.NativeReference;
            }
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        // Dispose under the lock: a poll already inside a native call finishes first, and
        // any later poll sees _disposed and returns before reaching released memory.
        lock (_sync)
        {
            if (_player is not null)
            {
                _player.EncounteredError -= OnEncounteredError;
                _player.Dispose();
                _player = null;
            }

            _currentMedia?.Dispose();
            _currentMedia = null;

            if (_libvlc is not null)
            {
                _libvlc.Dispose();
                _libvlc = null;
            }
        }
    }
}
