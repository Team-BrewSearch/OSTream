using SharpCompress.Archives;
using SharpCompress.Archives.SevenZip;
using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using SharpCompress.Common;
namespace OSTream.Core.Updates;

public sealed class UpdateInstaller
{
    private readonly HttpClient _http;
    public UpdateInstaller(HttpClient http)
    {
        _http = http;
    }
    public async Task InstallAsync(UpdateRelease update, CancellationToken cancellationToken = default)
    {
        ReleaseAsset asset = update.Asset;
        string archivePath = Path.Combine(Path.GetTempPath(), "ostree-" + Path.GetFileNameWithoutExtension(asset.Name) + "-" + Guid.NewGuid().ToString("N") + Path.GetExtension(asset.Name));
        await DownloadAsync(asset, archivePath, cancellationToken).ConfigureAwait(false);
        string extractDir = Path.Combine(Path.GetTempPath(), "ostree-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(extractDir);
        await ExtractAsync(archivePath, extractDir, cancellationToken).ConfigureAwait(false);
        File.Delete(archivePath);
        string exePath = FindExecutable(extractDir);
        ReplaceExecutable(exePath);
    }
    private async Task DownloadAsync(ReleaseAsset asset, string path, CancellationToken cancellationToken)
    {
        using HttpRequestMessage request = new(HttpMethod.Get, asset.Url);
        _ = request.Headers.TryAddWithoutValidation("User-Agent", Config.UserAgent);
        using HttpResponseMessage response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        await using Stream stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        await using FileStream file = new(path, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);
        await stream.CopyToAsync(file, cancellationToken).ConfigureAwait(false);
    }
    private static async Task ExtractAsync(string archivePath, string extractDir, CancellationToken cancellationToken)
    {
        if (Path.GetExtension(archivePath) is ".zip" or ".ZIP")
        {
            await Task.Run(() => ZipFile.ExtractToDirectory(archivePath, extractDir, true), cancellationToken).ConfigureAwait(false);
            return;
        }
        await Task.Run(() => Extract7z(archivePath, extractDir), cancellationToken).ConfigureAwait(false);
    }
    private static void Extract7z(string archivePath, string extractDir)
    {
        using IArchive archive = SevenZipArchive.OpenArchive(archivePath);
        archive.WriteToDirectory(extractDir, new ExtractionOptions { ExtractFullPath = true, Overwrite = true });
    }
    private static string FindExecutable(string extractDir)
    {
        string? currentName = Environment.ProcessPath is { } processPath ? Path.GetFileName(processPath) : null;
        string? match = Directory.EnumerateFiles(extractDir).FirstOrDefault(file => string.Equals(Path.GetFileName(file), currentName, StringComparison.OrdinalIgnoreCase));
        if (match is not null)
        {
            return match;
        }
        string? single = Directory.EnumerateFiles(extractDir).FirstOrDefault();
        if (single is not null)
        {
            return single;
        }
        throw new InvalidOperationException("The update archive contains no executable.");
    }
    private static void ReplaceExecutable(string newPath)
    {
        string exe = Environment.ProcessPath ?? throw new InvalidOperationException("The current process has no executable path.");
        string backup = exe + ".old";
        File.Move(exe, backup);
        File.Move(newPath, exe);
        SetUnixFileMode(exe);
        Process.Start(new ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true });
        Environment.Exit(0);
    }
    private static void SetUnixFileMode(string path)
    {
        if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
        }
    }
}
