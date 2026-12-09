using OSTream.Core.Caching;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
namespace OSTream.Core.MusicBrainz;

public sealed record MusicBrainzMatch
{
    public string RecordingMbid { get; init; } = "";
    public string ReleaseMbid { get; init; } = "";
    public IReadOnlyList<string> ArtistMbids { get; init; } = [];
    public string Artist { get; init; } = "";
    public string Title { get; init; } = "";
    public string Release { get; init; } = "";
    public long DurationMs { get; init; }
    public double Score { get; init; }
}
public sealed class MusicBrainzMatcher : IDisposable
{
    private const double AcceptScore = 0.70;
    private const double StrongScore = 0.75;
    private const double AlbumReleaseScore = 0.75;
    private const int MaxAttempts = 4;
    private const int MaxAlbumReleases = 3;
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(6);
    private static readonly TimeSpan LookupTimeout = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan MinRequestGap = TimeSpan.FromMilliseconds(1100);
    private static readonly TimeSpan RetryDelay = TimeSpan.FromMilliseconds(1200);
    private readonly HttpClient _http;
    private readonly LruCache<string, MusicBrainzMatch?> _cache = new(Config.MusicBrainzCacheSize);
    private readonly SingleFlight<MusicBrainzMatch?> _pending = new();
    private readonly LruCache<string, AlbumLookup> _albums = new(128);
    private readonly SingleFlight<AlbumLookup?> _albumPending = new();
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly CancellationTokenSource _cts = new();
    private long _lastRequest;
    private bool _disposed;
    public MusicBrainzMatcher(HttpMessageHandler? handler = null)
    {
        _http = new HttpClient(handler ?? new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            ConnectTimeout = TimeSpan.FromSeconds(10),
        })
        {
            Timeout = Timeout.InfiniteTimeSpan,
            MaxResponseContentBufferSize = 4 * 1024 * 1024,
        };
    }
    public Task<MusicBrainzMatch?> MatchAsync(string artist, string title, string release, long durationMs, CancellationToken ct = default)
    {
        if (_disposed || QueryText(title).Length == 0)
        {
            return Task.FromResult<MusicBrainzMatch?>(null);
        }
        string key = Key(artist, title, release, durationMs);
        if (_cache.TryGet(key, out MusicBrainzMatch? cached))
        {
            return Task.FromResult(cached);
        }
        return _pending.Run(key, _ => LookupAsync(artist, title, release, durationMs, ct));
    }
    private async Task<MusicBrainzMatch?> LookupAsync(string artist, string title, string release, long durationMs, CancellationToken ct)
    {
        try
        {
            using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(ct, _cts.Token);
            timeout.CancelAfter(LookupTimeout);
            CancellationToken token = timeout.Token;
            bool hasRelease = QueryText(release).Length > 0;
            if (hasRelease && _albums.TryGet(Normalize(release), out AlbumLookup? known))
            {
                MusicBrainzMatch? knownMatch = Pick(known.Candidates, title, release, artist, durationMs);
                if (knownMatch is not null && knownMatch.Score >= AcceptScore)
                {
                    Remember(artist, title, release, durationMs, knownMatch);
                    return knownMatch;
                }
            }
            List<Candidate> candidates = [];
            bool allCompleted = true;
            string titleQuery = Field("recording", title);
            if (hasRelease)
            {
                SearchResult releaseSearch = await SearchAsync("recording", titleQuery + " AND " + Field("release", release), token).ConfigureAwait(false);
                allCompleted = releaseSearch.Completed;
                if (releaseSearch.Completed)
                {
                    candidates.AddRange(ParseRecordings(releaseSearch.Root));
                    MusicBrainzMatch? releaseMatch = Pick(candidates, title, release, artist, durationMs);
                    if (releaseMatch is not null && releaseMatch.Score >= StrongScore)
                    {
                        Remember(artist, title, release, durationMs, releaseMatch);
                        return releaseMatch;
                    }
                }
            }
            SearchResult titleSearch = await SearchAsync("recording", titleQuery, token).ConfigureAwait(false);
            allCompleted &= titleSearch.Completed;
            if (titleSearch.Completed)
            {
                candidates.AddRange(ParseRecordings(titleSearch.Root));
            }
            MusicBrainzMatch? match = Pick(candidates, title, release, artist, durationMs);
            if (match is not null && match.Score >= AcceptScore)
            {
                Remember(artist, title, release, durationMs, match);
                return match;
            }
            if (hasRelease)
            {
                AlbumLookup? album = await GetAlbumAsync(release, token).ConfigureAwait(false);
                if (album is null)
                {
                    allCompleted = false;
                }
                else
                {
                    allCompleted &= album.Complete;
                    MusicBrainzMatch? albumMatch = Pick(album.Candidates, title, release, artist, durationMs);
                    if (albumMatch is not null && albumMatch.Score >= AcceptScore)
                    {
                        Remember(artist, title, release, durationMs, albumMatch);
                        return albumMatch;
                    }
                }
            }
            if (allCompleted)
            {
                Remember(artist, title, release, durationMs, null);
            }
            return null;
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (ObjectDisposedException)
        {
            return null;
        }
        catch (Exception)
        {
            return null;
        }
    }
    private void Remember(string artist, string title, string release, long durationMs, MusicBrainzMatch? match)
    {
        if (!_disposed)
        {
            _cache.Set(Key(artist, title, release, durationMs), match);
        }
    }
    private Task<AlbumLookup?> GetAlbumAsync(string album, CancellationToken ct)
    {
        string key = Normalize(album);
        if (_albums.TryGet(key, out AlbumLookup? cached))
        {
            return Task.FromResult<AlbumLookup?>(cached);
        }
        return _albumPending.Run(key, _ => ResolveAlbumAsync(album, ct));
    }
    private async Task<AlbumLookup?> ResolveAlbumAsync(string album, CancellationToken ct)
    {
        SearchResult search = await SearchAsync("release", Field("release", album), ct).ConfigureAwait(false);
        if (!search.Completed)
        {
            return null;
        }
        List<Candidate> candidates = [];
        bool complete = true;
        int fetched = 0;
        foreach (ReleaseHit hit in ParseReleases(search.Root, album))
        {
            if (fetched >= MaxAlbumReleases)
            {
                break;
            }
            if (hit.Score < AlbumReleaseScore || IsBootleg(hit.Status))
            {
                continue;
            }
            fetched++;
            SearchResult release = await RequestAsync("/release/" + hit.Id + "?inc=recordings+artist-credits&fmt=json", ct).ConfigureAwait(false);
            if (!release.Completed)
            {
                complete = false;
                continue;
            }
            candidates.AddRange(ParseReleaseTracks(hit.Id, hit.Title, release.Root));
        }
        AlbumLookup lookup = new(candidates, complete);
        if (complete)
        {
            _albums.Set(Normalize(album), lookup);
        }
        return lookup;
    }
    private Task<SearchResult> SearchAsync(string entity, string query, CancellationToken ct)
    {
        return RequestAsync("/" + entity + "?query=" + Uri.EscapeDataString(query)
            + "&fmt=json&limit=" + Config.MusicBrainzSearchLimit.ToString(CultureInfo.InvariantCulture), ct);
    }
    private async Task<SearchResult> RequestAsync(string path, CancellationToken ct)
    {
        bool entered = false;
        try
        {
            await _gate.WaitAsync(ct).ConfigureAwait(false);
            entered = true;
            if (_disposed)
            {
                return new SearchResult(false, default);
            }
            for (int attempt = 1; attempt <= MaxAttempts; attempt++)
            {
                long due = Interlocked.Read(ref _lastRequest) + (long)MinRequestGap.TotalMilliseconds;
                long wait = due - Environment.TickCount64;
                if (wait > 0)
                {
                    await Task.Delay((int)Math.Min(wait, int.MaxValue), ct).ConfigureAwait(false);
                }
                Interlocked.Exchange(ref _lastRequest, Environment.TickCount64);
                try
                {
                    using CancellationTokenSource requestTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    requestTimeout.CancelAfter(RequestTimeout);
                    using HttpRequestMessage request = new(HttpMethod.Get, Config.MusicBrainzApi + path);
                    request.Headers.TryAddWithoutValidation("User-Agent", Config.MusicBrainzUserAgent);
                    request.Headers.TryAddWithoutValidation("Accept", "application/json");
                    using HttpResponseMessage response = await _http.SendAsync(request, HttpCompletionOption.ResponseContentRead, requestTimeout.Token).ConfigureAwait(false);
                    int status = (int)response.StatusCode;
                    if (status is 408 or 429 or >= 500)
                    {
                        if (attempt < MaxAttempts)
                        {
                            TimeSpan delay = RetryDelay * attempt;
                            if (response.Headers.RetryAfter is { Delta: { } retryAfter }
                                && retryAfter > TimeSpan.Zero && retryAfter <= TimeSpan.FromSeconds(30))
                            {
                                delay = retryAfter;
                            }
                            await Task.Delay(delay, ct).ConfigureAwait(false);
                            continue;
                        }
                        return new SearchResult(false, default);
                    }
                    if (!response.IsSuccessStatusCode)
                    {
                        return new SearchResult(true, default);
                    }
                    await using Stream stream = await response.Content.ReadAsStreamAsync(requestTimeout.Token).ConfigureAwait(false);
                    using JsonDocument document = await JsonDocument.ParseAsync(stream, default, requestTimeout.Token).ConfigureAwait(false);
                    return new SearchResult(true, document.RootElement.Clone());
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    if (attempt < MaxAttempts)
                    {
                        await Task.Delay(RetryDelay * attempt, ct).ConfigureAwait(false);
                        continue;
                    }
                    return new SearchResult(false, default);
                }
                catch (HttpRequestException)
                {
                    if (attempt < MaxAttempts)
                    {
                        await Task.Delay(RetryDelay * attempt, ct).ConfigureAwait(false);
                        continue;
                    }
                    return new SearchResult(false, default);
                }
                catch (JsonException)
                {
                    return new SearchResult(true, default);
                }
                catch (ObjectDisposedException)
                {
                    return new SearchResult(false, default);
                }
            }
            return new SearchResult(false, default);
        }
        finally
        {
            if (entered)
            {
                _gate.Release();
            }
        }
    }
    private static List<Candidate> ParseRecordings(JsonElement root)
    {
        List<Candidate> result = [];
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("recordings", out JsonElement recordings) || recordings.ValueKind != JsonValueKind.Array)
        {
            return result;
        }
        foreach (JsonElement recording in recordings.EnumerateArray())
        {
            if (recording.ValueKind != JsonValueKind.Object)
            {
                continue;
            }
            string id = String(recording, "id");
            string title = String(recording, "title");
            if (id.Length == 0 || title.Length == 0)
            {
                continue;
            }
            long length = 0;
            if (recording.TryGetProperty("length", out JsonElement lengthElement) && lengthElement.ValueKind == JsonValueKind.Number)
            {
                _ = lengthElement.TryGetInt64(out length);
            }
            List<string> artists = [];
            List<string> artistIds = [];
            ReadCredits(recording, artists, artistIds);
            List<ReleaseCandidate> releases = [];
            if (recording.TryGetProperty("releases", out JsonElement releaseArray) && releaseArray.ValueKind == JsonValueKind.Array)
            {
                HashSet<string> seen = [];
                foreach (JsonElement release in releaseArray.EnumerateArray())
                {
                    if (release.ValueKind != JsonValueKind.Object)
                    {
                        continue;
                    }
                    string releaseId = String(release, "id");
                    string releaseTitle = String(release, "title");
                    if (releaseId.Length == 0 || releaseTitle.Length == 0 || !seen.Add(releaseId))
                    {
                        continue;
                    }
                    releases.Add(new ReleaseCandidate(releaseId, releaseTitle, String(release, "status")));
                }
            }
            result.Add(new Candidate(id, title, length, artists, artistIds, releases));
        }
        return result;
    }
    private static List<ReleaseHit> ParseReleases(JsonElement root, string album)
    {
        List<ReleaseHit> result = [];
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("releases", out JsonElement releases) || releases.ValueKind != JsonValueKind.Array)
        {
            return result;
        }
        foreach (JsonElement release in releases.EnumerateArray())
        {
            if (release.ValueKind != JsonValueKind.Object)
            {
                continue;
            }
            string id = String(release, "id");
            string title = String(release, "title");
            if (id.Length == 0 || title.Length == 0)
            {
                continue;
            }
            string status = String(release, "status");
            double score = Similarity(album, title);
            score = status.ToLowerInvariant() switch
            {
                "official" => Math.Min(1, score + 0.05),
                "bootleg" => Math.Max(0, score - 0.2),
                "pseudo-release" => Math.Max(0, score - 0.02),
                _ => score,
            };
            int trackCount = 0;
            if (release.TryGetProperty("track-count", out JsonElement count) && count.ValueKind == JsonValueKind.Number)
            {
                _ = count.TryGetInt32(out trackCount);
            }
            result.Add(new ReleaseHit(id, title, status, score, trackCount));
        }
        result.Sort((left, right) =>
        {
            int byScore = right.Score.CompareTo(left.Score);
            return byScore != 0 ? byScore : right.TrackCount.CompareTo(left.TrackCount);
        });
        return result;
    }
    private static List<Candidate> ParseReleaseTracks(string releaseId, string releaseTitle, JsonElement root)
    {
        List<Candidate> result = [];
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("media", out JsonElement media) || media.ValueKind != JsonValueKind.Array)
        {
            return result;
        }
        foreach (JsonElement medium in media.EnumerateArray())
        {
            if (medium.ValueKind != JsonValueKind.Object || !medium.TryGetProperty("tracks", out JsonElement tracks) || tracks.ValueKind != JsonValueKind.Array)
            {
                continue;
            }
            foreach (JsonElement track in tracks.EnumerateArray())
            {
                if (track.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }
                string recordingId = "";
                string title = String(track, "title");
                long length = 0;
                JsonElement recording = default;
                if (track.TryGetProperty("recording", out JsonElement recordingElement) && recordingElement.ValueKind == JsonValueKind.Object)
                {
                    recording = recordingElement;
                    recordingId = String(recording, "id");
                    if (title.Length == 0)
                    {
                        title = String(recording, "title");
                    }
                    if (recording.TryGetProperty("length", out JsonElement recordingLength) && recordingLength.ValueKind == JsonValueKind.Number)
                    {
                        _ = recordingLength.TryGetInt64(out length);
                    }
                }
                if (recordingId.Length == 0 || title.Length == 0)
                {
                    continue;
                }
                if (length == 0 && track.TryGetProperty("length", out JsonElement trackLength) && trackLength.ValueKind == JsonValueKind.Number)
                {
                    _ = trackLength.TryGetInt64(out length);
                }
                List<string> artists = [];
                List<string> artistIds = [];
                ReadCredits(track, artists, artistIds);
                if (artists.Count == 0 && recording.ValueKind == JsonValueKind.Object)
                {
                    ReadCredits(recording, artists, artistIds);
                }
                result.Add(new Candidate(recordingId, title, length, artists, artistIds, [new ReleaseCandidate(releaseId, releaseTitle, "")]));
            }
        }
        return result;
    }
    private static void ReadCredits(JsonElement element, List<string> artists, List<string> artistIds)
    {
        if (!element.TryGetProperty("artist-credit", out JsonElement credits) || credits.ValueKind != JsonValueKind.Array)
        {
            return;
        }
        foreach (JsonElement credit in credits.EnumerateArray())
        {
            if (credit.ValueKind != JsonValueKind.Object)
            {
                continue;
            }
            string name = String(credit, "name");
            if (name.Length > 0 && !artists.Contains(name))
            {
                artists.Add(name);
            }
            if (credit.TryGetProperty("artist", out JsonElement artist) && artist.ValueKind == JsonValueKind.Object)
            {
                string artistId = String(artist, "id");
                if (artistId.Length > 0 && !artistIds.Contains(artistId))
                {
                    artistIds.Add(artistId);
                }
            }
        }
    }
    private static MusicBrainzMatch? Pick(IReadOnlyList<Candidate> candidates, string title, string album, string artist, long durationMs)
    {
        MusicBrainzMatch? best = null;
        double bestScore = 0;
        foreach (Candidate candidate in candidates)
        {
            double titleScore = Similarity(title, candidate.Title);
            if (titleScore < 0.8)
            {
                continue;
            }
            double durationScore = DurationScore(durationMs, candidate.DurationMs);
            if (durationScore < 0)
            {
                continue;
            }
            (ReleaseCandidate? release, double releaseScore) = BestRelease(album, candidate.Releases);
            if (releaseScore < 0.55)
            {
                bool exactDuration = durationScore >= 0.95 && candidate.DurationMs > 0;
                if (!exactDuration || release is null || IsBootleg(release.Status))
                {
                    continue;
                }
            }
            if (candidate.DurationMs == 0 && releaseScore < 0.75)
            {
                continue;
            }
            double artistScore = Similarity(artist, string.Join(", ", candidate.Artists));
            double score = (0.45 * titleScore) + (0.25 * releaseScore) + (0.25 * durationScore) + (0.05 * artistScore);
            if (score <= bestScore)
            {
                continue;
            }
            bestScore = score;
            best = new MusicBrainzMatch
            {
                RecordingMbid = candidate.Id,
                ReleaseMbid = release is not null && releaseScore >= 0.55 && !IsBootleg(release.Status) ? release.Id : "",
                ArtistMbids = candidate.ArtistIds,
                Artist = string.Join(", ", candidate.Artists),
                Title = candidate.Title,
                Release = release is not null && releaseScore >= 0.55 ? release.Title : album,
                DurationMs = candidate.DurationMs,
                Score = score,
            };
        }
        return best;
    }
    private static (ReleaseCandidate? Release, double Score) BestRelease(string album, IReadOnlyList<ReleaseCandidate> releases)
    {
        ReleaseCandidate? best = null;
        double bestScore = 0;
        foreach (ReleaseCandidate release in releases)
        {
            double score = Similarity(album, release.Title);
            score = release.Status.ToLowerInvariant() switch
            {
                "official" => Math.Min(1, score + 0.05),
                "bootleg" => Math.Max(0, score - 0.2),
                "pseudo-release" => Math.Max(0, score - 0.02),
                _ => score,
            };
            if (score > bestScore)
            {
                bestScore = score;
                best = release;
            }
        }
        return (best, bestScore);
    }
    private static bool IsBootleg(string status)
    {
        return string.Equals(status, "Bootleg", StringComparison.OrdinalIgnoreCase);
    }
    private static double DurationScore(long local, long candidate)
    {
        if (local <= 0 || candidate <= 0)
        {
            return 0.5;
        }
        long delta = Math.Abs(local - candidate);
        long tolerance = Math.Max(8000, (long)(local * 0.05));
        if (delta > tolerance)
        {
            return -1;
        }
        if (delta <= 2000)
        {
            return 1.0;
        }
        return 1.0 - (0.6 * (delta - 2000.0) / (tolerance - 2000.0));
    }
    private static double Similarity(string left, string right)
    {
        string a = Normalize(left);
        string b = Normalize(right);
        if (a.Length == 0 || b.Length == 0)
        {
            return 0;
        }
        if (a == b)
        {
            return 1;
        }
        HashSet<string> first = [.. a.Split(' ', StringSplitOptions.RemoveEmptyEntries)];
        HashSet<string> second = [.. b.Split(' ', StringSplitOptions.RemoveEmptyEntries)];
        int common = first.Count(second.Contains);
        double containment = common == 0 ? 0 : (double)common / Math.Min(first.Count, second.Count);
        double dice = common == 0 ? 0 : (double)(2 * common) / (first.Count + second.Count);
        double edit = 1 - ((double)Levenshtein(a, b) / Math.Max(a.Length, b.Length));
        return Math.Max(edit, Math.Max(containment, dice));
    }
    private static int Levenshtein(string a, string b)
    {
        int[] previous = new int[b.Length + 1];
        int[] current = new int[b.Length + 1];
        for (int j = 0; j <= b.Length; j++)
        {
            previous[j] = j;
        }
        for (int i = 1; i <= a.Length; i++)
        {
            current[0] = i;
            for (int j = 1; j <= b.Length; j++)
            {
                int cost = a[i - 1] == b[j - 1] ? 0 : 1;
                current[j] = Math.Min(Math.Min(current[j - 1] + 1, previous[j] + 1), previous[j - 1] + cost);
            }
            (previous, current) = (current, previous);
        }
        return previous[b.Length];
    }
    private static string Normalize(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return "";
        }
        string decomposed = value.Normalize(NormalizationForm.FormD);
        StringBuilder builder = new(decomposed.Length);
        bool space = false;
        foreach (char c in decomposed)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark)
            {
                continue;
            }
            if (char.IsLetterOrDigit(c))
            {
                builder.Append(char.ToLowerInvariant(c));
                space = false;
            }
            else if (!space && builder.Length > 0)
            {
                builder.Append(' ');
                space = true;
            }
        }
        List<string> tokens = [];
        foreach (string token in builder.ToString().TrimEnd().Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            if (token == "ost")
            {
                tokens.Add("original");
                tokens.Add("soundtrack");
            }
            else
            {
                tokens.Add(token);
            }
        }
        return string.Join(' ', tokens);
    }
    private static string QueryText(string value)
    {
        StringBuilder builder = new(value.Length);
        bool space = false;
        foreach (char c in value)
        {
            if (char.IsLetterOrDigit(c) || c == '\'')
            {
                builder.Append(c);
                space = false;
            }
            else if (!space && builder.Length > 0)
            {
                builder.Append(' ');
                space = true;
            }
        }
        return builder.ToString().Trim();
    }
    private static string Field(string name, string value)
    {
        return name + ":\"" + QueryText(value) + "\"";
    }
    private static string String(JsonElement element, string property)
    {
        return element.TryGetProperty(property, out JsonElement value) && value.ValueKind == JsonValueKind.String
            ? (value.GetString() ?? "").Trim()
            : "";
    }
    private static string Key(string artist, string title, string release, long durationMs)
    {
        return Normalize(artist) + "\n" + Normalize(title) + "\n" + Normalize(release) + "\n" + durationMs.ToString(CultureInfo.InvariantCulture);
    }
    private sealed record ReleaseCandidate(string Id, string Title, string Status);
    private sealed record Candidate(string Id, string Title, long DurationMs, IReadOnlyList<string> Artists,
        IReadOnlyList<string> ArtistIds, IReadOnlyList<ReleaseCandidate> Releases);
    private sealed record ReleaseHit(string Id, string Title, string Status, double Score, int TrackCount);
    private sealed record AlbumLookup(IReadOnlyList<Candidate> Candidates, bool Complete);
    private readonly record struct SearchResult(bool Completed, JsonElement Root);
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        _cts.Cancel();
        _cts.Dispose();
        _http.Dispose();
    }
}
