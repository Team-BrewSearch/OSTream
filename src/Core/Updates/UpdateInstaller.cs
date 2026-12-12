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
        string extractDir = Path.Combine(Path.GetTempPath(), "ostree-" + Guid.NewGuid().ToString("N"));
        try
        {
            await DownloadAsync(asset, archivePath, cancellationToken).ConfigureAwait(false);
            Directory.CreateDirectory(extractDir);
            await ExtractAsync(archivePath, extractDir, cancellationToken).ConfigureAwait(false);
            string exePath = FindExecutable(extractDir);
            ReplaceExecutable(exePath);
        }
        finally
        {
            TryDeleteFile(archivePath);
            TryDeleteDirectory(extractDir);
        }
        Environment.Exit(0);
    }
    private async Task DownloadAsync(ReleaseAsset asset, string path, CancellationToken cancellationToken)
    {
        using HttpRequestMessage request = new(HttpMethod.Get, asset.Url);
        _ = request.Headers.TryAddWithoutValidation("User-Agent", Config.UserAgent);
        using HttpResponseMessage response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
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
        string staged = exe + ".new";
        if (File.Exists(backup))
        {
            File.Delete(backup);
        }
        bool replaced = false;
        try
        {
            File.Copy(newPath, staged, true);
            SetUnixFileMode(staged);
            File.Move(exe, backup);
            File.Move(staged, exe);
            replaced = true;
            SetUnixFileMode(exe);
            ProcessStartInfo startInfo = new(exe) { UseShellExecute = false, CreateNoWindow = true };
            startInfo.ArgumentList.Add("--relaunch");
            Process.Start(startInfo);
        }
        catch
        {
            try
            {
                if (File.Exists(backup))
                {
                    if (replaced && File.Exists(exe))
                    {
                        File.Delete(exe);
                    }
                    File.Move(backup, exe);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
            TryDeleteFile(staged);
            throw;
        }
    }
    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
    private static void SetUnixFileMode(string path)
    {
        if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
        }
    }
}
