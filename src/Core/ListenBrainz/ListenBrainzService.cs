using Microsoft.Extensions.Logging;
using OSTream.Core.Khinsider;
using OSTream.Core.Models;
using OSTream.Core.MusicBrainz;
using OSTream.Core.Player;
using OSTream.Core.Storage;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
namespace OSTream.Core.ListenBrainz;

public sealed class ListenBrainzService : IDisposable
{
    private static readonly TimeSpan InitialRetry = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan MaxRetry = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan MinRequestGap = TimeSpan.FromMilliseconds(1050);
    private readonly PlayerService _player;
    private readonly SettingsStore _settings;
    private readonly Catalog _catalog;
    private readonly INotifier _notifier;
    private readonly ILogger _log;
    private readonly ListenBrainzClient _client;
    private readonly ListenBrainzStore _store;
    private readonly MusicBrainzMatcher _matcher;
    private readonly ConcurrentDictionary<string, byte> _enriching = new();
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly CancellationTokenSource _cts = new();
    private readonly Lock _lock = new();
    private readonly Lock _retryLock = new();
    private readonly SynchronizationContext? _ui;
    private Track? _track;
    private long _startedAt;
    private double _played;
    private double _duration;
    private bool _submitted;
    private long _lastTick;
    private bool _wasPlaying;
    private volatile bool _disposed;
    private long _credentialGeneration;
    private int _flushing;
    private long _lastRequest;
    private long _nowPlayingVersion;
    private Timer? _retryTimer;
    private TimeSpan _retryDelay = InitialRetry;
    private string _notifiedToken = "";
    public ListenBrainzService(PlayerService player, SettingsStore settings, Catalog catalog, INotifier notifier, ILogger logger)
    {
        _player = player;
        _settings = settings;
        _catalog = catalog;
        _notifier = notifier;
        _log = logger;
        _ui = SynchronizationContext.Current;
        _client = new ListenBrainzClient();
        _store = new ListenBrainzStore(_log, _notifier);
        _matcher = new MusicBrainzMatcher();
        player.Changed += OnPlayerChanged;
        player.TimeChanged += OnTimeChanged;
        player.EngineEnded += OnEngineEnded;
        settings.Changed += OnSettingsChanged;
        if (Enabled)
        {
            _ = FlushAsync();
        }
    }
    public bool IsConnected => _settings.Value.ListenBrainzToken.Length > 0;
    private bool Enabled => _settings.Value.ListenBrainzEnabled && _settings.Value.ListenBrainzToken.Length > 0;
    public async Task<string> ConnectAsync(string token, CancellationToken ct = default)
    {
        string clean = token.Trim();
        if (clean.Length == 0)
        {
            throw new ListenBrainzException("Paste the user token from your ListenBrainz settings page.");
        }
        string user;
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await WaitTurnAsync(ct).ConfigureAwait(false);
            user = await _client.ValidateTokenAsync(clean, ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
        _notifiedToken = "";
        await UpdateSettingsAsync(s => s with { ListenBrainzToken = clean, ListenBrainzUser = user, ListenBrainzEnabled = true }).ConfigureAwait(false);
        _log.LogInformation("ListenBrainz connected as {User}", user.Length > 0 ? user : "(unknown user)");
        return user;
    }
    public async Task ReplaceTokenAsync(string token, CancellationToken ct = default)
    {
        string clean = token.Trim();
        if (clean.Length == 0)
        {
            throw new ListenBrainzException("Paste the user token from your ListenBrainz settings page.");
        }
        long generation = Volatile.Read(ref _credentialGeneration);
        string user;
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await WaitTurnAsync(ct).ConfigureAwait(false);
            user = await _client.ValidateTokenAsync(clean, ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
        if (generation != Volatile.Read(ref _credentialGeneration))
        {
            return;
        }
        _notifiedToken = "";
        await UpdateSettingsAsync(s => s with { ListenBrainzToken = clean, ListenBrainzUser = user, ListenBrainzEnabled = true }, generation).ConfigureAwait(false);
    }
    private Task UpdateSettingsAsync(Func<SettingsData, SettingsData> patch, long? expectedGeneration = null)
    {
        if (_ui is null || SynchronizationContext.Current == _ui)
        {
            if (expectedGeneration.HasValue && expectedGeneration.Value != Volatile.Read(ref _credentialGeneration))
            {
                return Task.CompletedTask;
            }
            _settings.Update(patch);
            return Task.CompletedTask;
        }
        TaskCompletionSource done = new(TaskCreationOptions.RunContinuationsAsynchronously);
        _ui.Post(_ =>
        {
            try
            {
                if (expectedGeneration.HasValue && expectedGeneration.Value != Volatile.Read(ref _credentialGeneration))
                {
                    done.SetResult();
                    return;
                }
                if (_disposed)
                {
                    done.SetResult();
                    return;
                }
                _settings.Update(patch);
                done.SetResult();
            }
            catch (Exception ex)
            {
                done.SetException(ex);
            }
        }, null);
        return done.Task;
    }
    public void Disconnect()
    {
        Interlocked.Increment(ref _nowPlayingVersion);
        Interlocked.Increment(ref _credentialGeneration);
        _store.Clear();
        _settings.Update(s => s with { ListenBrainzToken = "", ListenBrainzUser = "", ListenBrainzEnabled = true });
        _log.LogInformation("ListenBrainz disconnected");
    }
    public void SetEnabled(bool enabled)
    {
        if (_settings.Value.ListenBrainzEnabled != enabled)
        {
            _settings.Update(s => s with { ListenBrainzEnabled = enabled });
            _log.LogInformation("ListenBrainz scrobbling {State}", enabled ? "enabled" : "paused");
        }
    }
    private void OnSettingsChanged(SettingsData old, SettingsData now)
    {
        if (old.ListenBrainzToken == now.ListenBrainzToken && old.ListenBrainzEnabled == now.ListenBrainzEnabled)
        {
            return;
        }
        CancelRetry();
        bool accountChanged = !string.Equals(old.ListenBrainzUser, now.ListenBrainzUser, StringComparison.Ordinal);
        bool resetSession = accountChanged || old.ListenBrainzEnabled != now.ListenBrainzEnabled
            || !(now.ListenBrainzEnabled && now.ListenBrainzToken.Length > 0);
        _ui.PostOrRun(() => ApplySettings(now, resetSession, accountChanged));
    }
    private void ApplySettings(SettingsData now, bool resetSession, bool accountChanged)
    {
        bool enabled = now.ListenBrainzEnabled && now.ListenBrainzToken.Length > 0;
        if (resetSession)
        {
            Interlocked.Increment(ref _nowPlayingVersion);
        }
        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }
            if (resetSession)
            {
                if (accountChanged)
                {
                    _store.Clear();
                }
                ResetSession();
                if (enabled)
                {
                    BeginFromCurrent();
                }
            }
        }
        if (enabled)
        {
            _ = FlushAsync();
        }
    }
    private void CancelRetry()
    {
        lock (_retryLock)
        {
            _retryTimer?.Dispose();
            _retryTimer = null;
            _retryDelay = InitialRetry;
        }
    }
    private void OnPlayerChanged()
    {
        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }
            if (!Enabled)
            {
                ResetSession();
                return;
            }
            PlayerService player = _player;
            Track? current = player.Current;
            if (current is null || player.Status == PlayStatus.Idle)
            {
                FinishSession();
                return;
            }
            if (_track is null || current != _track)
            {
                FinishSession();
                Begin(current);
            }
            bool playing = player.Status == PlayStatus.Playing;
            if (playing && !_wasPlaying)
            {
                if (_startedAt == 0)
                {
                    StartPlayback();
                }
                _lastTick = Environment.TickCount64;
            }
            _wasPlaying = playing;
        }
    }
    private void OnTimeChanged(PlaybackTime time)
    {
        lock (_lock)
        {
            if (_disposed || _track is not { } track || !Enabled)
            {
                return;
            }
            if (_player.Status != PlayStatus.Playing)
            {
                _lastTick = 0;
                _wasPlaying = false;
                return;
            }
            long now = Environment.TickCount64;
            if (_startedAt == 0)
            {
                StartPlayback();
            }
            if (_lastTick == 0)
            {
                _lastTick = now;
            }
            double elapsed = (now - _lastTick) / 1000.0;
            if (elapsed > 0)
            {
                _played += Math.Min(elapsed, 5);
            }
            _lastTick = now;
            double duration = time.Duration > 0 ? time.Duration : track.DurationSec;
            if (duration > 0)
            {
                _duration = duration;
            }
            if (!_submitted && _played >= Threshold(_duration))
            {
                SubmitSession(track, _duration, Math.Min(_played, _duration > 0 ? _duration : _played));
            }
        }
    }
    private void OnEngineEnded()
    {
        lock (_lock)
        {
            FinishSession();
        }
    }
    private void BeginFromCurrent()
    {
        PlayerService player = _player;
        if (player.Current is not { } track || player.Status == PlayStatus.Idle)
        {
            return;
        }
        Begin(track);
        if (player.Status == PlayStatus.Playing)
        {
            StartPlayback();
        }
    }
    private void Begin(Track track)
    {
        InvalidateNowPlaying();
        _track = track;
        _startedAt = 0;
        _played = 0;
        _duration = track.DurationSec;
        _submitted = false;
        _lastTick = 0;
        _wasPlaying = false;
        EnsureAlbum(track.Album.Slug);
    }
    private void StartPlayback()
    {
        if (_track is not { } track)
        {
            return;
        }
        _startedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        _played = 0;
        _submitted = false;
        _lastTick = Environment.TickCount64;
        QueueNowPlaying(track);
    }
    private void FinishSession()
    {
        InvalidateNowPlaying();
        if (_track is { } track && _startedAt > 0 && !_submitted)
        {
            double duration = _duration > 0 ? _duration : track.DurationSec;
            if (_played >= Threshold(duration))
            {
                SubmitSession(track, duration, Math.Min(_played, duration > 0 ? duration : _played));
            }
        }
        ResetSession();
    }
    private void ResetSession()
    {
        _track = null;
        _startedAt = 0;
        _played = 0;
        _duration = 0;
        _submitted = false;
        _lastTick = 0;
        _wasPlaying = false;
    }
    private void InvalidateNowPlaying()
    {
        Interlocked.Increment(ref _nowPlayingVersion);
    }
    private static double Threshold(double duration)
    {
        return duration > 0 ? Math.Min(duration / 2, 240) : 30;
    }
    private void SubmitSession(Track track, double duration, double played)
    {
        _submitted = true;
        Album? album = _catalog.Cached(track.Album.Slug);
        ListenBrainzQueuedListen listen = Build(track, album, _startedAt, duration, played);
        _log.LogInformation("Queueing ListenBrainz listen for {Track}", track.Title);
        _store.Add(listen);
        _ = EnrichAndFlushAsync(listen);
    }
    private async Task EnrichAndFlushAsync(ListenBrainzQueuedListen listen)
    {
        _enriching.TryAdd(listen.Id, 0);
        try
        {
            using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
            timeout.CancelAfter(TimeSpan.FromSeconds(25));
            MusicBrainzMatch? match = await _matcher.MatchAsync(listen.Artist, listen.Track, listen.Release, listen.DurationMs, timeout.Token).ConfigureAwait(false);
            if (match is not null && !_disposed)
            {
                _store.Update(listen.Id, queued => queued with
                {
                    Artist = match.Artist.Length > 0 ? match.Artist : queued.Artist,
                    Track = match.Title.Length > 0 ? match.Title : queued.Track,
                    Release = match.Release.Length > 0 ? match.Release : queued.Release,
                    RecordingMbid = match.RecordingMbid,
                    ReleaseMbid = match.ReleaseMbid,
                    ArtistMbids = match.ArtistMbids,
                });
                _log.LogInformation("Matched ListenBrainz listen to {Artist} - {Track} ({Release}, score {Score:F2})",
                    match.Artist, match.Title, match.Release, match.Score);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
        catch (Exception ex)
        {
            _log.LogDebug(ex, "MusicBrainz matching failed");
        }
        finally
        {
            _enriching.TryRemove(listen.Id, out _);
        }
        if (!_disposed && Enabled)
        {
            _ = FlushAsync();
        }
    }
    private void QueueNowPlaying(Track track)
    {
        Album? album = _catalog.Cached(track.Album.Slug);
        ListenBrainzQueuedListen listen = Build(track, album, 0, track.DurationSec, 0);
        long version = Interlocked.Increment(ref _nowPlayingVersion);
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(250, _cts.Token).ConfigureAwait(false);
                if (version != Volatile.Read(ref _nowPlayingVersion) || !Enabled)
                {
                    return;
                }
                await SendAsync(listen, ListenBrainzSubmission.PlayingNow, _cts.Token, version).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
            catch (ObjectDisposedException)
            {
            }
            catch (ListenBrainzException ex)
            {
                _log.LogDebug("ListenBrainz now playing failed: {Message}", ex.Message);
                if (ex.Status == 401)
                {
                    NotifyRejected(ex.Message);
                }
            }
            catch (Exception ex)
            {
                _log.LogWarning(ex, "ListenBrainz now playing failed");
            }
        });
    }
    private async Task SendAsync(ListenBrainzQueuedListen listen, ListenBrainzSubmission kind, CancellationToken ct, long version)
    {
        string token = _settings.Value.ListenBrainzToken;
        if (token.Length == 0)
        {
            return;
        }
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await WaitTurnAsync(ct).ConfigureAwait(false);
            if (version != Volatile.Read(ref _nowPlayingVersion) || !Enabled)
            {
                return;
            }
            token = _settings.Value.ListenBrainzToken;
            if (token.Length == 0)
            {
                return;
            }
            await _client.SubmitAsync(token, [listen], kind, ct).ConfigureAwait(false);
            _notifiedToken = "";
        }
        finally
        {
            _gate.Release();
        }
    }
    private async Task FlushAsync()
    {
        if (_disposed || !Enabled)
        {
            return;
        }
        lock (_retryLock)
        {
            if (_retryTimer is not null)
            {
                return;
            }
        }
        if (Interlocked.Exchange(ref _flushing, 1) == 1)
        {
            return;
        }
        bool retry = false;
        TimeSpan? retryAfter = null;
        try
        {
            while (!_cts.IsCancellationRequested)
            {
                if (!Enabled)
                {
                    return;
                }
                IReadOnlyList<ListenBrainzQueuedListen> pending = _store.Pending;
                if (pending.Count == 0)
                {
                    ResetRetryDelay();
                    return;
                }
                ListenBrainzQueuedListen[] ready = [.. pending.Where(listen => !_enriching.ContainsKey(listen.Id))];
                if (ready.Length == 0)
                {
                    return;
                }
                string token = _settings.Value.ListenBrainzToken;
                if (token.Length == 0)
                {
                    return;
                }
                ListenBrainzQueuedListen[] batch = ready.Take(Config.ListenBrainzBatchSize).ToArray();
                string[] ids = batch.Select(listen => listen.Id).ToArray();
                bool dropped = false;
                try
                {
                    await _gate.WaitAsync(_cts.Token).ConfigureAwait(false);
                    try
                    {
                        await WaitTurnAsync(_cts.Token).ConfigureAwait(false);
                        await _client.SubmitAsync(token, batch, ListenBrainzSubmission.Import, _cts.Token).ConfigureAwait(false);
                        _notifiedToken = "";
                    }
                    finally
                    {
                        _gate.Release();
                    }
                }
                catch (ListenBrainzException ex) when (ex.Status == 400)
                {
                    dropped = true;
                    _log.LogError("ListenBrainz rejected {Count} listen(s): {Message}", batch.Length, ex.Message);
                }
                _store.Remove(ids);
                ResetRetryDelay();
                if (!dropped)
                {
                    _log.LogInformation("Submitted {Count} ListenBrainz listen(s)", batch.Length);
                }
            }
        }
        catch (OperationCanceledException) when (_cts.IsCancellationRequested)
        {
        }
        catch (ListenBrainzException ex)
        {
            if (ex.Status == 401)
            {
                NotifyRejected(ex.Message);
            }
            else
            {
                _log.LogWarning("ListenBrainz submission failed: {Message}", ex.Message);
            }
            retry = true;
            retryAfter = ex.RetryAfter;
        }
        catch (ObjectDisposedException) when (_disposed)
        {
        }
        catch (Exception ex)
        {
            retry = true;
            _log.LogWarning(ex, "ListenBrainz submission failed");
        }
        finally
        {
            Volatile.Write(ref _flushing, 0);
        }
        if (_disposed)
        {
            return;
        }
        if (retry)
        {
            ScheduleRetry(retryAfter);
        }
        else if (_store.Pending.Count > 0)
        {
            _ = FlushAsync();
        }
    }
    private async Task WaitTurnAsync(CancellationToken ct)
    {
        long due = Interlocked.Read(ref _lastRequest) + (long)MinRequestGap.TotalMilliseconds;
        long wait = due - Environment.TickCount64;
        if (wait > 0)
        {
            await Task.Delay((int)Math.Min(wait, int.MaxValue), ct).ConfigureAwait(false);
        }
        Interlocked.Exchange(ref _lastRequest, Environment.TickCount64);
    }
    private void ResetRetryDelay()
    {
        lock (_retryLock)
        {
            _retryDelay = InitialRetry;
        }
    }
    private void ScheduleRetry(TimeSpan? retryAfter)
    {
        lock (_retryLock)
        {
            if (_disposed || !Enabled || _retryTimer is not null)
            {
                return;
            }
            TimeSpan delay = _retryDelay;
            if (retryAfter is { } after && after > delay)
            {
                delay = after;
            }
            _retryDelay = TimeSpan.FromSeconds(Math.Min(_retryDelay.TotalSeconds * 2, MaxRetry.TotalSeconds));
            _retryTimer = new Timer(_ =>
            {
                lock (_retryLock)
                {
                    _retryTimer?.Dispose();
                    _retryTimer = null;
                }
                _ = FlushAsync();
            }, null, delay, Timeout.InfiniteTimeSpan);
            _log.LogInformation("ListenBrainz retry scheduled in {Delay}", delay);
        }
    }
    private void NotifyRejected(string message)
    {
        string token = _settings.Value.ListenBrainzToken;
        if (token.Length == 0 || _notifiedToken == token)
        {
            return;
        }
        _notifiedToken = token;
        _log.LogWarning("ListenBrainz rejected submissions: {Message}", message);
        _notifier.Toast("Could not scrobble to ListenBrainz", ToastKind.Error, message);
    }
    private void EnsureAlbum(string? slug)
    {
        if (slug is not { Length: > 0 } || _catalog.Cached(slug) is not null)
        {
            return;
        }
        _ = LoadAlbumAsync(slug);
    }
    private async Task LoadAlbumAsync(string slug)
    {
        try
        {
            _ = await _catalog.GetAlbumAsync(slug).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is KhinsiderException or OperationCanceledException or ObjectDisposedException)
        {
        }
    }
    private static ListenBrainzQueuedListen Build(Track track, Album? album, long listenedAt, double duration, double played)
    {
        return new()
        {
            Id = Formatting.NewId(),
            ListenedAt = listenedAt,
            Artist = Artist(album),
            Track = track.Title.Trim() is { Length: > 0 } title ? title : "Unknown track",
            Release = (album?.Title ?? track.Album.Title).Trim(),
            DurationMs = duration > 0 ? (long)Math.Round(duration * 1000) : 0,
            PlayedSec = played > 0 ? (int)Math.Round(played) : 0,
            TrackNumber = track.Number.Trim(),
            TrackUrl = Formatting.SiteUrl(track.Path),
        };
    }
    private static string Artist(Album? album)
    {
        if (album is not null && album.Title.Trim() is { Length: > 0 } title)
        {
            return title.Length > 300 ? title[..297] + "..." : title;
        }
        return "Various Artists";
    }
    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
            FinishSession();
        }
        _player.Changed -= OnPlayerChanged;
        _player.TimeChanged -= OnTimeChanged;
        _player.EngineEnded -= OnEngineEnded;
        _settings.Changed -= OnSettingsChanged;
        _cts.Cancel();
        lock (_retryLock)
        {
            _retryTimer?.Dispose();
            _retryTimer = null;
        }
        _store.Dispose();
        _client.Dispose();
        _matcher.Dispose();
        _cts.Dispose();
        _gate.Dispose();
    }
}
