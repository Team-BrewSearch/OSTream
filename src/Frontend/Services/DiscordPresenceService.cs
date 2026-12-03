using Avalonia.Threading;
using DiscordRPC;
using Microsoft.Extensions.Logging;
using OSTream.Core;
using OSTream.Core.Khinsider;
using OSTream.Core.Models;
using OSTream.Core.Player;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
namespace OSTream.Frontend.Services;

internal sealed class DiscordPresenceService : IDisposable
{
    private const string AppId = "1555014150030237777";
    private const string RepoUrl = "https://github.com/Team-BrewSearch/OSTream";
    private const char Filler = '\u3164';
    private const int MaxText = 128;
    private const int MaxUrlLength = 256;
    private const double SeekThresholdSeconds = 2;
    private static readonly TimeSpan PausedClearDelay = TimeSpan.FromMinutes(10);
    private const int SettleMs = 400;
    private const int SendLimit = 5;
    private const long SendWindowMs = 20000;
    private const int ReconnectDelayMs = 5000;
    private const int MaxReconnectDelayMs = 60000;
    private readonly AppServices _app;
    private readonly ILogger _log;
    private readonly object _presenceLock = new();
    private DiscordRpcClient? _client;
    private bool _disposed;
    private readonly Queue<long> _sends = new();
    private Card? _sent;
    private double _sentPosition;
    private long _sentAt;
    private bool _stale;
    private string? _albumFor;
    private Timer? _flushTimer;
    private long _flushDue;
    private Timer? _clearTimer;
    private int _reconnectDelay = ReconnectDelayMs;
    private Timer? _reconnectTimer;
    public DiscordPresenceService(AppServices app, ILogger log)
    {
        _app = app;
        _log = log;
        app.Player.Changed += OnPlayerChanged;
        app.Player.TimeChanged += OnTimeChanged;
        Connect();
    }
    private void ScheduleReconnect()
    {
        lock (_presenceLock)
        {
            if (_disposed || _reconnectTimer is not null)
            {
                return;
            }
            _log.LogInformation("Scheduling Discord RPC reconnect in {Delay}ms", _reconnectDelay);
            _reconnectTimer = new Timer(_ =>
            {
                lock (_presenceLock)
                {
                    _reconnectTimer?.Dispose();
                    _reconnectTimer = null;
                }
                Connect();
            }, null, _reconnectDelay, Timeout.Infinite);
            _reconnectDelay = Math.Min(_reconnectDelay * 2, MaxReconnectDelayMs);
        }
    }
    private void Connect()
    {
        DiscordRpcClient client;
        lock (_presenceLock)
        {
            if (_disposed || _client is not null)
            {
                return;
            }
            client = new DiscordRpcClient(AppId);
            _client = client;
        }
        client.OnReady += (_, _) =>
        {
            _log.LogInformation("Discord Rich Presence connected");
            _reconnectDelay = ReconnectDelayMs;
            Dispatcher.UIThread.Post(() =>
            {
                lock (_presenceLock)
                {
                    Forget();
                }
                Refresh();
            });
        };
        client.OnError += (_, e) => _log.LogWarning("Discord RPC error: {Error}", e.Message);
        client.OnClose += (_, _) =>
        {
            _log.LogWarning("Discord RPC connection closed");
            Drop(client);
        };
        try
        {
            _ = client.Initialize();
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "Discord RPC connection attempt failed");
            Drop(client);
        }
    }
    private void Drop(DiscordRpcClient client)
    {
        lock (_presenceLock)
        {
            if (_disposed || !ReferenceEquals(_client, client))
            {
                return;
            }
            _client = null;
        }
        client.Dispose();
        ScheduleReconnect();
    }
    private void OnPlayerChanged()
    {
        Refresh();
    }
    private void OnTimeChanged(PlaybackTime time)
    {
        Refresh();
    }
    private void Refresh()
    {
        lock (_presenceLock)
        {
            if (_disposed || _client is null)
            {
                return;
            }
            if (_app.Player.Current is { } track && track.Path != _albumFor)
            {
                _albumFor = track.Path;
                if (track.Album?.Slug is { Length: > 0 } slug && _app.Catalog.Cached(slug) is null)
                {
                    LoadAlbum(slug, track.Path);
                }
            }
            if (NeedsSend())
            {
                ScheduleFlush(SettleMs);
            }
        }
    }
    private bool NeedsSend()
    {
        PlayerService player = _app.Player;
        if (player.Status == PlayStatus.Loading)
        {
            return false;
        }
        if (player.Current is not { } track || player.Status == PlayStatus.Idle)
        {
            return _sent is not null;
        }
        bool paused = player.Status == PlayStatus.Paused;
        if (_stale || _sent is not { } sent || sent.Track != track.Path || sent.Paused != paused)
        {
            return true;
        }
        if (paused)
        {
            return false;
        }
        PlaybackTime time = player.Time;
        if (time.Duration > 0 && time.Current >= time.Duration)
        {
            return false;
        }
        double expected = _sentPosition + ((Environment.TickCount64 - _sentAt) / 1000.0);
        return Math.Abs(time.Current - expected) > SeekThresholdSeconds;
    }
    private void ScheduleFlush(long delayMs)
    {
        long due = Environment.TickCount64 + delayMs;
        if (_flushTimer is not null && due >= _flushDue)
        {
            return;
        }
        _flushDue = due;
        _flushTimer ??= new Timer(_ => Dispatcher.UIThread.Post(Flush));
        _ = _flushTimer.Change(delayMs, Timeout.Infinite);
    }
    private void Flush()
    {
        lock (_presenceLock)
        {
            _flushTimer?.Dispose();
            _flushTimer = null;
            if (_disposed || _client is not { } client || !NeedsSend())
            {
                return;
            }
            long now = Environment.TickCount64;
            while (_sends.Count > 0 && now - _sends.Peek() >= SendWindowMs)
            {
                _ = _sends.Dequeue();
            }
            if (_sends.Count >= SendLimit)
            {
                ScheduleFlush(_sends.Peek() + SendWindowMs - now);
                return;
            }
            _sends.Enqueue(now);
            try
            {
                Send(client);
            }
            catch (Exception ex)
            {
                _log.LogWarning(ex, "Discord presence update failed");
            }
        }
    }
    private void Send(DiscordRpcClient client)
    {
        PlayerService player = _app.Player;
        if (player.Current is not { } track || player.Status == PlayStatus.Idle)
        {
            client.ClearPresence();
            Forget();
            return;
        }
        bool paused = player.Status == PlayStatus.Paused;
        PlaybackTime time = player.Time;
        Album? album = _app.Catalog.Cached(track.Album?.Slug);
        client.SetPresence(Build(track, album, paused, time));
        _sent = new Card(track.Path, paused, album is not null);
        _stale = false;
        _sentPosition = time.Current;
        _sentAt = Environment.TickCount64;
        _clearTimer?.Dispose();
        _clearTimer = paused ? new Timer(_ => ClearPaused(client), null, PausedClearDelay, Timeout.InfiniteTimeSpan) : null;
    }
    private void LoadAlbum(string slug, string trackPath)
    {
        _ = _app.Catalog.GetAlbumAsync(slug).ContinueWith(t =>
        {
            if (!t.IsCompletedSuccessfully)
            {
                _ = t.Exception;
                return;
            }
            lock (_presenceLock)
            {
                if (_sent is { HasCredits: false } sent && sent.Track == trackPath)
                {
                    _stale = true;
                    ScheduleFlush(0);
                }
            }
        }, TaskScheduler.Default);
    }
    private void ClearPaused(DiscordRpcClient client)
    {
        lock (_presenceLock)
        {
            if (_disposed || !ReferenceEquals(_client, client) || _sent is not { Paused: true })
            {
                return;
            }
            _sends.Enqueue(Environment.TickCount64);
            client.ClearPresence();
            _clearTimer?.Dispose();
            _clearTimer = null;
        }
    }
    private void Forget()
    {
        _sent = null;
        _stale = false;
        _clearTimer?.Dispose();
        _clearTimer = null;
    }
    private static RichPresence Build(Track track, Album? info, bool paused, PlaybackTime time)
    {
        string? trackUrl = Link(Formatting.SiteUrl(track.Path));
        string album = Text(track.Album?.Title, "Unknown album");
        string? cover = Link(KhinsiderClient.SecureMediaUrl(Formatting.LargerThumb(track.Album?.Thumb)));
        RichPresence presence = new()
        {
            Type = ActivityType.Listening,
            StatusDisplay = StatusDisplayType.Details,
            Details = Text(track.Title, "Unknown track"),
            DetailsUrl = trackUrl,
            State = album,
            StateUrl = track.Album?.Slug is { Length: > 0 } slug ? Link(Formatting.AlbumUrl(slug)) : null,
            Assets = new Assets
            {
                LargeImageKey = cover ?? "logo",
                LargeImageText = Credits(info, paused),
            },
            Buttons = trackUrl is null
                ? [new Button { Label = "View App On GitHub", Url = RepoUrl }]
                : [new Button { Label = "Play on KHInsider", Url = trackUrl }, new Button { Label = "View App On GitHub", Url = RepoUrl }],
        };
        if (!paused && time.Duration > 0)
        {
            DateTime start = DateTime.UtcNow - TimeSpan.FromSeconds(Math.Max(0, time.Current));
            presence.Timestamps = new Timestamps(start, start + TimeSpan.FromSeconds(time.Duration));
        }
        return presence;
    }
    private static string? Credits(Album? album, bool paused)
    {
        if (album is null)
        {
            return paused ? "Paused" : null;
        }
        List<string> parts = paused ? ["Paused"] : [];
        if (album.Year.Trim() is { Length: > 0 } year)
        {
            parts.Add(year);
        }
        if (album.Developers.Count > 0 && new HashSet<string>(album.Developers, StringComparer.OrdinalIgnoreCase).SetEquals(album.Publishers))
        {
            parts.Add(Credit("Developer/Publisher", "Developers/Publishers", album.Developers));
        }
        else
        {
            if (album.Developers.Count > 0)
            {
                parts.Add(Credit("Developer", "Developers", album.Developers));
            }
            if (album.Publishers.Count > 0)
            {
                parts.Add(Credit("Publisher", "Publishers", album.Publishers));
            }
        }
        return parts.Count > 0 ? Text(string.Join(" ⋅ ", parts), "") : null;
    }
    private static string Credit(string one, string many, IReadOnlyList<string> names)
    {
        return $"{(names.Count == 1 ? one : many)}: {string.Join(", ", names)}";
    }
    private static string Text(string? input, string fallback)
    {
        string text = string.IsNullOrWhiteSpace(input) ? fallback : input.Trim();
        if (text.Length < 2)
        {
            return text.PadRight(2, Filler);
        }
        if (text.Length <= MaxText)
        {
            return text;
        }
        int keep = MaxText - 3;
        if (char.IsHighSurrogate(text[keep - 1]))
        {
            keep--;
        }
        return text[..keep] + "...";
    }
    private static string? Link(string? url)
    {
        return Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) && uri.Scheme == Uri.UriSchemeHttps && uri.AbsoluteUri.Length <= MaxUrlLength ? uri.AbsoluteUri : null;
    }
    private readonly record struct Card(string Track, bool Paused, bool HasCredits);
    public void Dispose()
    {
        lock (_presenceLock)
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
        }
        _app.Player.Changed -= OnPlayerChanged;
        _app.Player.TimeChanged -= OnTimeChanged;
        _reconnectTimer?.Dispose();
        _reconnectTimer = null;
        _clearTimer?.Dispose();
        _clearTimer = null;
        _flushTimer?.Dispose();
        _flushTimer = null;
        try
        {
            _client?.ClearPresence();
        }
        catch
        {
        }
        _client?.Dispose();
    }
}
