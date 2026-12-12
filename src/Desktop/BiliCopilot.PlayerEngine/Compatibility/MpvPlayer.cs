// Copyright (c) Bili Copilot. All rights reserved.
// MpvPlayer mirror backed by libVLC. Resolves media via the host resolver and exposes
// playback state through INotifyPropertyChanged (driven by a polling timer).
// All property notifications, and therefore every UI binding update, are marshalled
// to the UI thread captured at construction time (see Post()).

using System;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using System.Timers;
using Microsoft.Extensions.Logging;
using Richasy.MpvKernel.Core;
using Richasy.MpvKernel.Core.Enums;
using Richasy.MpvKernel.Core.Models;
using Richasy.MpvKernel.Player.Models;
using BiliCopilot.PlayerEngine.LibVlc;

namespace Richasy.MpvKernel.Player;

/// <summary>
/// 播放器 (libVLC 引擎).
/// </summary>
public sealed class MpvPlayer : INotifyPropertyChanged, IAsyncDisposable, IDisposable
{
    private readonly MpvClient _client;
    private readonly ILogger? _logger;
    private readonly SynchronizationContext? _uiContext;
    private IMpvMediaSourceResolver? _sourceResolver;
    private IMpvMediaHistoryResolver? _historyResolver;
    private IMpvMediaSubtitleResolver? _subtitleResolver;
    private MpvMediaSource? _currentSource;
    private readonly System.Timers.Timer _poller;
    private readonly System.Timers.Timer _historyTimer;
    private bool _initialized;
    private bool _errorRaised;
    private bool _disposed;
    private double _position;
    private double _duration;
    private double _volume = 100;
    private double _playbackRate = 1;
    private bool _isPlaybackInitialized;
    private bool _isFullScreen;
    private bool _isCompactOverlay;

    public MpvPlayer(
        MpvClient client,
        IMpvMediaSourceResolver sourceResolver,
        IMpvMediaHistoryResolver historyResolver,
        IMpvMediaSubtitleResolver? subtitleResolver = null,
        ILogger? logger = null)
    {
        _client = client;
        _sourceResolver = sourceResolver;
        _historyResolver = historyResolver;
        _subtitleResolver = subtitleResolver;
        _logger = logger;
        _uiContext = SynchronizationContext.Current;
        _poller = new System.Timers.Timer(250) { AutoReset = true };
        _poller.Elapsed += OnPoll;
        _historyTimer = new System.Timers.Timer(10000) { AutoReset = true };
        _historyTimer.Elapsed += OnHistoryTimerElapsed;
    }

    public MpvClient Client => _client;

    public string Id { get; set; } = Guid.NewGuid().ToString("N");

    public bool PreferExtraLoader { get; set; }

    public bool IsInternalLoading { get; set; }

    public MpvPlayerState PlaybackState { get; private set; } = MpvPlayerState.Idle;

    public bool IsPlaying { get; private set; }

    public bool IsLoading { get; private set; }

    public bool IsBuffering { get; private set; }

    public bool IsStopped { get; private set; } = true;

    public double Volume
    {
        get => _volume;
        set
        {
            if (Math.Abs(_volume - value) < 0.01)
            {
                return;
            }

            _volume = value;
            _ = _client.SetVolumeAsync(value);
            RaisePropertyChanged();
        }
    }

    public double PlaybackRate
    {
        get => _playbackRate;
        set
        {
            if (Math.Abs(_playbackRate - value) < 0.001)
            {
                return;
            }

            _playbackRate = value;
            _ = _client.SetSpeedAsync(value);
            RaisePropertyChanged();
        }
    }

    public double Position
    {
        get => _position;
        set
        {
            if (Math.Abs(_position - value) < 0.01)
            {
                return;
            }

            _position = value;
            _ = _client.SetCurrentPositionAsync(value);
            RaisePropertyChanged();
        }
    }

    public double Duration
    {
        get => _duration;
        set
        {
            _duration = value;
            RaisePropertyChanged();
        }
    }

    public bool IsFullScreen
    {
        get => _isFullScreen;
        set
        {
            if (_isFullScreen == value)
            {
                return;
            }

            _isFullScreen = value;
            _ = _client.SetFullScreenStateAsync(value);
            RaisePropertyChanged();
        }
    }

    public bool IsCompactOverlay
    {
        get => _isCompactOverlay;
        set
        {
            if (_isCompactOverlay == value)
            {
                return;
            }

            _isCompactOverlay = value;
            _ = _client.SetCompactOverlayStateAsync(value);
            RaisePropertyChanged();
        }
    }

    public string? Title { get; private set; }

    public bool IsPlaybackInitialized
    {
        get => _isPlaybackInitialized;
        private set
        {
            _isPlaybackInitialized = value;
            RaisePropertyChanged();
        }
    }

    public double CacheSpeed { get; private set; }

    public event PropertyChangedEventHandler? PropertyChanged;

    public event EventHandler<MpvTrackUpdatedEventArgs>? TrackUpdated;

    public Task InitializeAsync(bool? useDefault = null)
    {
        if (!_initialized)
        {
            _initialized = true;
            _poller.Start();
            _historyTimer.Start();
        }

        Post(() => IsPlaybackInitialized = true);
        return PlayInternalAsync(null);
    }

    public void UpdateResolvers(IMpvMediaSourceResolver sourceResolver, IMpvMediaHistoryResolver historyResolver)
    {
        _sourceResolver = sourceResolver;
        _historyResolver = historyResolver;
    }

    public void UpdateResolvers(IMpvMediaSourceResolver sourceResolver, IMpvMediaHistoryResolver historyResolver, IMpvMediaSubtitleResolver subtitleResolver)
    {
        _sourceResolver = sourceResolver;
        _historyResolver = historyResolver;
        _subtitleResolver = subtitleResolver;
    }

    public Task ReplayAsync(double? position = null) => PlayInternalAsync(position);

    private async Task PlayInternalAsync(double? position)
    {
        if (_sourceResolver is null)
        {
            return;
        }

        try
        {
            _errorRaised = false;
            var source = await _sourceResolver.GetSourceAsync();
            _currentSource = source;

            var options = source.Options;
            if (position is > 0)
            {
                options.StartPosition = position.Value;
            }
            else if (_historyResolver is not null)
            {
                try
                {
                    var start = await _historyResolver.GetStartPositionAsync();
                    if (start > 0)
                    {
                        options.StartPosition = start;
                    }
                }
                catch (Exception ex)
                {
                    _logger?.LogWarning(ex, "读取播放进度失败");
                }
            }

            Title = source.Title;
            RaisePropertyChanged(nameof(Title));

            await _client.PlayAsync(source.Url, options);
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "解析或播放媒体失败");
            throw;
        }
    }

    public void RaisePropertyChanged([CallerMemberName] string? propertyName = null)
        => Post(() => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName)));

    /// <summary>
    /// Runs the given action on the UI thread that created this player. libVLC state is
    /// polled from a timer thread, and WinUI bindings must only be notified on the UI thread.
    /// </summary>
    private void Post(Action action)
    {
        var context = _uiContext;
        if (context is null || ReferenceEquals(SynchronizationContext.Current, context))
        {
            action();
            return;
        }

        context.Post(_ => action(), null);
    }

    private void OnPoll(object? sender, ElapsedEventArgs e)
    {
        if (_client.IsDisposed || _disposed)
        {
            return;
        }

        int state;
        long time;
        long length;
        float rate;
        int volume;

        try
        {
            state = _client.GetState();
            time = _client.GetTime();
            length = _client.GetLength();
            rate = _client.GetRate();
            volume = _client.GetVolume();
        }
        catch
        {
            return;
        }

        Post(() => ApplyPoll(state, time, length, rate, volume));
    }

    private void ApplyPoll(int state, long time, long length, float rate, int volume)
    {
        if (_client.IsDisposed || _disposed)
        {
            return;
        }

        var mapped = MapState(state);
        UpdateState(mapped);

        if (length > 0)
        {
            var duration = length / 1000d;
            if (Math.Abs(duration - _duration) > 0.01)
            {
                _duration = duration;
                RaisePropertyChanged(nameof(Duration));
            }
        }

        if (time >= 0)
        {
            var position = time / 1000d;
            if (Math.Abs(position - _position) > 0.05)
            {
                _position = position;
                RaisePropertyChanged(nameof(Position));
            }
        }

        if (Math.Abs(rate - _playbackRate) > 0.001)
        {
            _playbackRate = rate;
            RaisePropertyChanged(nameof(PlaybackRate));
        }

        if (Math.Abs(volume - _volume) > 0.01)
        {
            _volume = volume;
            RaisePropertyChanged(nameof(Volume));
        }

        // Fullscreen / compact overlay are owned by the window presenter in the host; the
        // host only ever reads these properties (Commands call Client.Set*Async), so the
        // state must be mirrored back here for CheckFullScreen/CheckCompactOverlay to fire.
        var fullScreen = _client.GetFullScreenState();
        if (_isFullScreen != fullScreen)
        {
            _isFullScreen = fullScreen;
            RaisePropertyChanged(nameof(IsFullScreen));
        }

        var compactOverlay = _client.GetCompactOverlayState();
        if (_isCompactOverlay != compactOverlay)
        {
            _isCompactOverlay = compactOverlay;
            RaisePropertyChanged(nameof(IsCompactOverlay));
        }

        // The host's auto-play-next logic triggers on Position reaching Duration; libVLC can
        // report 0 for Time once the media ends, so pin the position to the end there.
        if (state == NativeMethods.LIBVLC_ENDED && _duration > 0 && _position < _duration - 0.5)
        {
            _position = _duration;
            RaisePropertyChanged(nameof(Position));
        }

        if (state == NativeMethods.LIBVLC_ERROR && !_errorRaised)
        {
            _errorRaised = true;
            _client.RaiseError(MpvError.LoadingFailed);
        }
    }

    private void OnHistoryTimerElapsed(object? sender, ElapsedEventArgs e)
    {
        if (_historyResolver is null || _client.IsDisposed || _disposed)
        {
            return;
        }

        var position = _position;
        var duration = _duration;
        var state = PlaybackState;
        if (duration <= 0 || IsLoading)
        {
            return;
        }

        _ = SaveHistoryAsync(position, duration, state, false);
    }

    private async Task SaveHistoryAsync(double position, double duration, MpvPlayerState state, bool isExiting)
    {
        try
        {
            await _historyResolver!.SaveHistoryAsync(position, duration, state, isExiting);
        }
        catch (Exception ex)
        {
            _logger?.LogDebug(ex, "保存播放进度失败");
        }
    }

    private void UpdateState(MpvPlayerState state)
    {
        if (PlaybackState != state)
        {
            PlaybackState = state;
            RaisePropertyChanged(nameof(PlaybackState));
        }

        var playing = state == MpvPlayerState.Playing;
        var loading = state is MpvPlayerState.Buffering or MpvPlayerState.Seeking;
        var buffering = state == MpvPlayerState.Buffering;
        var stopped = state is MpvPlayerState.End or MpvPlayerState.Idle;

        if (IsPlaying != playing)
        {
            IsPlaying = playing;
            RaisePropertyChanged(nameof(IsPlaying));
        }

        if (IsLoading != loading)
        {
            IsLoading = loading;
            RaisePropertyChanged(nameof(IsLoading));
        }

        if (IsBuffering != buffering)
        {
            IsBuffering = buffering;
            RaisePropertyChanged(nameof(IsBuffering));
        }

        if (IsStopped != stopped)
        {
            IsStopped = stopped;
            RaisePropertyChanged(nameof(IsStopped));
        }
    }

    private static MpvPlayerState MapState(int state) => state switch
    {
        NativeMethods.LIBVLC_PLAYING => MpvPlayerState.Playing,
        NativeMethods.LIBVLC_PAUSED => MpvPlayerState.Paused,
        NativeMethods.LIBVLC_BUFFERING or NativeMethods.LIBVLC_OPENING => MpvPlayerState.Buffering,
        NativeMethods.LIBVLC_STOPPED or NativeMethods.LIBVLC_ENDED => MpvPlayerState.End,
        NativeMethods.LIBVLC_ERROR => MpvPlayerState.End,
        _ => MpvPlayerState.Idle,
    };

    public ValueTask DisposeAsync()
    {
        Dispose();
        return ValueTask.CompletedTask;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _poller.Stop();
        _poller.Elapsed -= OnPoll;
        _poller.Dispose();

        _historyTimer.Stop();
        _historyTimer.Elapsed -= OnHistoryTimerElapsed;
        _historyTimer.Dispose();

        if (_historyResolver is not null && _duration > 0)
        {
            _ = SaveHistoryAsync(_position, _duration, PlaybackState, true);
        }
    }
}
