using OSTream.Core.Models;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
namespace OSTream.Core.ListenBrainz;

public sealed class ListenBrainzException(string message, int? status = null, bool offline = false, TimeSpan? retryAfter = null) : Exception(message)
{
    public int? Status { get; } = status;
    public bool Offline { get; } = offline;
    public TimeSpan? RetryAfter { get; } = retryAfter;
}
public enum ListenBrainzSubmission { Single, Import, PlayingNow }
public sealed class ListenBrainzClient : IDisposable
{
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(20);
    private static readonly string Version = typeof(ListenBrainzClient).Assembly.GetName().Version?.ToString(3) ?? "1.0.0";
    private readonly HttpClient _http;
    public ListenBrainzClient(HttpMessageHandler? handler = null)
    {
        _http = new HttpClient(handler ?? new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            ConnectTimeout = TimeSpan.FromSeconds(15),
        })
        {
            Timeout = Timeout.InfiniteTimeSpan,
            MaxResponseContentBufferSize = 1024 * 1024,
        };
    }
    private static HttpRequestMessage Request(HttpMethod method, string path, string token)
    {
        HttpRequestMessage request = new(method, Config.ListenBrainzApi + path);
        request.Headers.TryAddWithoutValidation("User-Agent", $"{Config.AppName}/{Version} ( {Config.RepoUrl} )");
        request.Headers.TryAddWithoutValidation("Accept", "application/json");
        request.Headers.TryAddWithoutValidation("Authorization", "Token " + token);
        return request;
    }
    public async Task<string> ValidateTokenAsync(string token, CancellationToken ct = default)
    {
        using HttpRequestMessage request = Request(HttpMethod.Get, "/1/validate-token", token);
        using HttpResponseMessage response = await SendAsync(request, ct).ConfigureAwait(false);
        string body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw Error(response, body);
        }
        try
        {
            using JsonDocument document = JsonDocument.Parse(body);
            JsonElement root = document.RootElement;
            if (root.TryGetProperty("valid", out JsonElement valid) && valid.ValueKind == JsonValueKind.True)
            {
                return root.TryGetProperty("user_name", out JsonElement name) && name.ValueKind == JsonValueKind.String
                    ? name.GetString() ?? ""
                    : "";
            }
        }
        catch (JsonException)
        {
            throw new ListenBrainzException("ListenBrainz sent a response OSTream could not read.");
        }
        throw new ListenBrainzException("ListenBrainz rejected this token. Copy the whole token from your ListenBrainz settings page.", 401);
    }
    public async Task SubmitAsync(string token, IReadOnlyList<ListenBrainzQueuedListen> listens, ListenBrainzSubmission kind, CancellationToken ct = default)
    {
        if (listens.Count == 0)
        {
            return;
        }
        byte[] payload = BuildPayload(kind, listens);
        using HttpRequestMessage request = Request(HttpMethod.Post, "/1/submit-listens", token);
        request.Content = new ByteArrayContent(payload);
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        using HttpResponseMessage response = await SendAsync(request, ct).ConfigureAwait(false);
        if (response.IsSuccessStatusCode)
        {
            return;
        }
        string body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        throw Error(response, body);
    }
    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(RequestTimeout);
        try
        {
            return await _http.SendAsync(request, HttpCompletionOption.ResponseContentRead, timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new ListenBrainzException("ListenBrainz took too long to respond.");
        }
        catch (HttpRequestException ex)
        {
            throw new ListenBrainzException($"Could not reach ListenBrainz: {ex.Message}", offline: true);
        }
    }
    private static byte[] BuildPayload(ListenBrainzSubmission kind, IReadOnlyList<ListenBrainzQueuedListen> listens)
    {
        using MemoryStream buffer = new();
        using (Utf8JsonWriter writer = new(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("listen_type", kind switch
            {
                ListenBrainzSubmission.PlayingNow => "playing_now",
                ListenBrainzSubmission.Single => "single",
                _ => "import",
            });
            writer.WriteStartArray("payload");
            foreach (ListenBrainzQueuedListen listen in listens)
            {
                writer.WriteStartObject();
                if (kind != ListenBrainzSubmission.PlayingNow)
                {
                    writer.WriteNumber("listened_at", listen.ListenedAt);
                }
                writer.WriteStartObject("track_metadata");
                writer.WriteString("artist_name", listen.Artist);
                writer.WriteString("track_name", listen.Track);
                if (listen.Release.Length > 0)
                {
                    writer.WriteString("release_name", listen.Release);
                }
                writer.WriteStartObject("additional_info");
                writer.WriteString("media_player", Config.AppName);
                writer.WriteString("media_player_version", Version);
                writer.WriteString("submission_client", Config.AppName);
                writer.WriteString("submission_client_version", Version);
                if (listen.DurationMs > 0)
                {
                    writer.WriteNumber("duration_ms", listen.DurationMs);
                }
                if (kind != ListenBrainzSubmission.PlayingNow && listen.PlayedSec > 0)
                {
                    writer.WriteNumber("duration_played", listen.PlayedSec);
                }
                if (listen.TrackNumber.Length > 0)
                {
                    writer.WriteString("tracknumber", listen.TrackNumber);
                }
                if (listen.RecordingMbid.Length > 0)
                {
                    writer.WriteString("recording_mbid", listen.RecordingMbid);
                }
                if (listen.ReleaseMbid.Length > 0)
                {
                    writer.WriteString("release_mbid", listen.ReleaseMbid);
                }
                if (listen.ArtistMbids.Count > 0)
                {
                    writer.WriteStartArray("artist_mbids");
                    foreach (string mbid in listen.ArtistMbids)
                    {
                        if (mbid.Length > 0)
                        {
                            writer.WriteStringValue(mbid);
                        }
                    }
                    writer.WriteEndArray();
                }
                if (listen.TrackUrl.Length > 0)
                {
                    writer.WriteString("music_service", Config.Host);
                    writer.WriteString("origin_url", listen.TrackUrl);
                }
                writer.WriteEndObject();
                writer.WriteEndObject();
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
            writer.WriteEndObject();
        }
        return buffer.ToArray();
    }
    private static ListenBrainzException Error(HttpResponseMessage response, string body)
    {
        int status = (int)response.StatusCode;
        string message = status switch
        {
            401 => ServerMessage(body, "ListenBrainz rejected the token. Reconnect ListenBrainz in Settings."),
            400 => "ListenBrainz rejected a listen: " + ServerMessage(body),
            429 => "ListenBrainz is rate limiting requests.",
            >= 500 => "ListenBrainz is unavailable right now.",
            _ => $"ListenBrainz returned HTTP {status}.",
        };
        return new ListenBrainzException(message.TrimEnd(' ', ':'), status, status >= 500 || status == 429, RetryDelay(response));
    }
    private static TimeSpan? RetryDelay(HttpResponseMessage response)
    {
        if (response.Headers.RetryAfter?.Delta is { } delta && delta > TimeSpan.Zero)
        {
            return delta;
        }
        if (response.Headers.RetryAfter?.Date is { } date && date > DateTimeOffset.UtcNow)
        {
            return date - DateTimeOffset.UtcNow;
        }
        if (response.Headers.TryGetValues("X-RateLimit-Reset-In", out IEnumerable<string>? values)
            && double.TryParse(values.FirstOrDefault(), NumberStyles.Float, CultureInfo.InvariantCulture, out double seconds)
            && seconds > 0)
        {
            return TimeSpan.FromSeconds(seconds);
        }
        return null;
    }
    private static string ServerMessage(string body, string fallback = "the server did not say why.")
    {
        try
        {
            using JsonDocument document = JsonDocument.Parse(body);
            foreach (string key in (ReadOnlySpan<string>)["error", "message"])
            {
                if (document.RootElement.TryGetProperty(key, out JsonElement value) && value.ValueKind == JsonValueKind.String)
                {
                    string message = (value.GetString() ?? "").Trim();
                    if (message.Length > 0)
                    {
                        return message.Length > 320 ? message[..317] + "..." : message;
                    }
                }
            }
        }
        catch (JsonException)
        {
        }
        return fallback;
    }
    public void Dispose()
    {
        _http.Dispose();
    }
}
