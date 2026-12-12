using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
namespace OSTream.Core.Updates;

public interface IUpdateService
{
    Task<ReleaseInfo?> FetchLatestAsync(CancellationToken cancellationToken = default);
    Task<UpdateRelease?> FindUpdateAsync(CancellationToken cancellationToken = default);
    Task InstallAsync(UpdateRelease update, CancellationToken cancellationToken = default);
}

public sealed class UpdateService : IUpdateService
{
    private readonly HttpClient _http;
    public UpdateService(HttpClient http)
    {
        _http = http;
    }
    public async Task<ReleaseInfo?> FetchLatestAsync(CancellationToken cancellationToken = default)
    {
        using HttpRequestMessage request = new(HttpMethod.Get, Config.GitHubReleasesApi);
        _ = request.Headers.TryAddWithoutValidation("User-Agent", Config.UserAgent);
        using HttpResponseMessage response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException("GitHub returned " + (int)response.StatusCode);
        }
        string json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        return ReleaseJson.Parse(json);
    }
    public async Task<UpdateRelease?> FindUpdateAsync(CancellationToken cancellationToken = default)
    {
        ReleaseInfo? latest = await FetchLatestAsync(cancellationToken).ConfigureAwait(false);
        if (latest is null || !ReleaseVersion.IsNewer(AppVersion.Current, latest.Version))
        {
            return null;
        }
        ReleaseAsset? asset = ReleaseAssetFor.Match(latest);
        return asset is null ? null : new UpdateRelease(latest.Version, asset);
    }
    public async Task InstallAsync(UpdateRelease update, CancellationToken cancellationToken = default)
    {
        await new UpdateInstaller(_http).InstallAsync(update, cancellationToken).ConfigureAwait(false);
    }
}
