using Microsoft.Extensions.Logging;
using OSTream.Core;
using OSTream.Core.Models;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
namespace OSTream.Core.Storage;

public sealed class ListenBrainzStore : IDisposable
{
    private readonly Lock _lock = new();
    private readonly ILogger _log;
    private readonly INotifier _notifier;
    public ListenBrainzStore(ILogger log, INotifier notifier) : this(Path.Combine(AppPaths.ConfigDir, "listenbrainz.json"), log, notifier) { }
    public ListenBrainzStore(string path, ILogger log, INotifier notifier)
    {
        _log = log;
        _notifier = notifier;
        Store = new(path, JsonContext.Default.ListenBrainzQueueData, new ListenBrainzQueueData(), Normalize);
        Store.FlushFailed += OnFlushFailed;
        ReportLoadIssue();
    }
    private void OnFlushFailed(Exception ex)
    {
        _log.LogError(ex, "ListenBrainz queue write failed");
        _notifier.Toast("Could not save the ListenBrainz queue", ToastKind.Error, ex.Message);
    }
    private void ReportLoadIssue()
    {
        if (Store.LoadError is not null)
        {
            _log.LogError(Store.LoadError, "Loading the ListenBrainz queue failed");
            _notifier.Toast("Your ListenBrainz queue could not be read", ToastKind.Error,
                Store.IsReadOnly ? "Changes will not be saved this session." : $"A copy was kept at {Store.BackupPath}.");
            return;
        }
        if (Store.IsReadOnly)
        {
            _log.LogWarning("ListenBrainz queue persistence is disabled");
            _notifier.Toast("ListenBrainz queue persistence is disabled", ToastKind.Error, "The queue file could not be read.");
        }
    }
    private static ListenBrainzQueueData Normalize(ListenBrainzQueueData data)
    {
        return new()
        {
            Pending = data.Pending?.OfType<ListenBrainzQueuedListen>().Select(listen => listen with
            {
                Id = listen.Id ?? "",
                Artist = listen.Artist ?? "",
                Track = listen.Track ?? "",
                Release = listen.Release ?? "",
                TrackNumber = listen.TrackNumber ?? "",
                TrackUrl = listen.TrackUrl ?? "",
                RecordingMbid = listen.RecordingMbid ?? "",
                ReleaseMbid = listen.ReleaseMbid ?? "",
                ArtistMbids = listen.ArtistMbids is null ? [] : [.. listen.ArtistMbids.Where(id => !string.IsNullOrEmpty(id))],
            }).ToArray() ?? [],
        };
    }
    internal JsonStore<ListenBrainzQueueData> Store { get; }
    public IReadOnlyList<ListenBrainzQueuedListen> Pending
    {
        get
        {
            lock (_lock)
            {
                return [.. Store.Value.Pending];
            }
        }
    }
    public void Add(ListenBrainzQueuedListen listen)
    {
        lock (_lock)
        {
            IReadOnlyList<ListenBrainzQueuedListen> pending = Store.Value.Pending;
            if (pending.Count >= Config.ListenBrainzQueueLimit)
            {
                pending = pending.Skip(pending.Count - Config.ListenBrainzQueueLimit + 1).ToArray();
            }
            Store.Set(Store.Value with { Pending = [.. pending, listen] });
        }
    }
    public void Update(string id, Func<ListenBrainzQueuedListen, ListenBrainzQueuedListen> patch)
    {
        if (id.Length == 0)
        {
            return;
        }
        lock (_lock)
        {
            IReadOnlyList<ListenBrainzQueuedListen> pending = Store.Value.Pending;
            int index = -1;
            for (int i = 0; i < pending.Count; i++)
            {
                if (pending[i].Id == id)
                {
                    index = i;
                    break;
                }
            }
            if (index < 0)
            {
                return;
            }
            ListenBrainzQueuedListen updated = patch(pending[index]);
            if (updated == pending[index])
            {
                return;
            }
            ListenBrainzQueuedListen[] next = [.. pending];
            next[index] = updated;
            Store.Set(Store.Value with { Pending = next });
        }
    }
    public void Remove(IReadOnlyCollection<string> ids)
    {
        if (ids.Count == 0)
        {
            return;
        }
        lock (_lock)
        {
            HashSet<string> drop = [.. ids];
            ListenBrainzQueuedListen[] keep = Store.Value.Pending.Where(listen => !drop.Contains(listen.Id)).ToArray();
            if (keep.Length != Store.Value.Pending.Count)
            {
                Store.Set(Store.Value with { Pending = keep });
                Store.Flush();
            }
        }
    }
    public void Clear()
    {
        lock (_lock)
        {
            if (Store.Value.Pending.Count > 0)
            {
                Store.Set(Store.Value with { Pending = [] });
            }
        }
    }
    public void Dispose()
    {
        Store.Dispose();
    }
}
