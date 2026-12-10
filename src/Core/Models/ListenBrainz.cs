using System.Collections.Generic;
namespace OSTream.Core.Models;

public sealed record ListenBrainzQueuedListen
{
    public string Id { get; init; } = "";
    public long ListenedAt { get; init; }
    public string Artist { get; init; } = "";
    public string Track { get; init; } = "";
    public string Release { get; init; } = "";
    public long DurationMs { get; init; }
    public int PlayedSec { get; init; }
    public string TrackNumber { get; init; } = "";
    public string TrackUrl { get; init; } = "";
    public string RecordingMbid { get; init; } = "";
    public string ReleaseMbid { get; init; } = "";
    public IReadOnlyList<string> ArtistMbids { get; init; } = [];
}
public sealed record ListenBrainzQueueData
{
    public IReadOnlyList<ListenBrainzQueuedListen> Pending { get; init; } = [];
}
