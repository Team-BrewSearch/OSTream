using System;
using System.Collections.Generic;
namespace OSTream.Core;

public sealed record AlbumListInfo(string Id, string Label, string Title, string Path, bool Ranked);
public static class Config
{
    public const string AppName = "OSTream";
    public const string RepoSlug = "Team-BrewSearch/OSTream";
    public const string RepoUrl = "https://github.com/" + RepoSlug;
    public const string GitHubApiBase = "https://api.github.com/repos/";
    public const string GitHubReleasesApi = GitHubApiBase + RepoSlug + "/releases/latest";
    public const string BaseUrl = "https://downloads.khinsider.com";
    public const string Host = "downloads.khinsider.com";
    public const string ListenBrainzApi = "https://api.listenbrainz.org";
    public const string ListenBrainzSettingsUrl = "https://listenbrainz.org/settings/";
    public const int ListenBrainzQueueLimit = 500;
    public const int ListenBrainzBatchSize = 100;
    public const string MusicBrainzApi = "https://musicbrainz.org/ws/2";
    public const string MusicBrainzUserAgent = AppName + "/1.2.0 ( " + RepoUrl + " )";
    public const int MusicBrainzSearchLimit = 25;
    public const int MusicBrainzCacheSize = 512;
    public const string AlbumPath = "/game-soundtracks/album/";
    public static readonly IReadOnlyList<AlbumListInfo> Lists =
    [
        new("latest", "Latest", "Latest additions", "/", false),
        new("top40", "Top 40", "Top 40 this week", "/top40", true),
        new("favorites", "Most favorited", "Most favorited of all time", "/most-favorites", true),
        new("new", "New & popular", "Most popular new albums", "/top-100-newly-added", true),
    ];
    public const int GridPage = 24;
    public const int AlbumCacheSize = 20;
    public const int RecentLimit = 100;
    public const int SearchDebounceMs = 450;
    public const int FilterMinTracks = 20;
    public const int RelatedLimit = 12;
    public const int UpNextLimit = 200;
    public const int MaxToasts = 4;
    public static readonly TimeSpan PageTtl = TimeSpan.FromMinutes(10);
    public static readonly TimeSpan TrackUrlTtl = TimeSpan.FromMinutes(20);
    public const int ParallelTracks = 3;
    public const int MaxTracksPerJob = 2000;
    public static readonly string[] MediaHosts = ["downloads.khinsider.com", "vgmtreasurechest.com"];
    public const string UserAgent = "Mozilla/5.0 (X11; Linux x86_64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";
    public static AlbumListInfo ListFor(string? id)
    {
        foreach (AlbumListInfo list in Lists)
        {
            if (list.Id == id)
            {
                return list;
            }
        }
        return Lists[0];
    }
}