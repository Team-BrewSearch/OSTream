using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text.Json;
namespace OSTream.Core.Updates;

public sealed record ReleaseAsset(string Name, string Url, long Size);
public sealed record ReleaseInfo(string Version, string Tag, IReadOnlyList<ReleaseAsset> Assets);
public sealed record UpdateRelease(string Version, ReleaseAsset Asset);

public static class ReleaseVersion
{
    public static string Normalize(string version)
    {
        string trimmed = version.Trim();
        if (trimmed.Length > 0 && (trimmed[0] is 'v' or 'V'))
        {
            trimmed = trimmed[1..];
        }
        int build = trimmed.IndexOf('+');
        if (build >= 0)
        {
            trimmed = trimmed[..build];
        }
        return trimmed;
    }
    public static bool IsNewer(string current, string candidate)
    {
        return Compare(Normalize(candidate), Normalize(current)) > 0;
    }
    private static int Compare(string left, string right)
    {
        int[] a = Parse(left);
        int[] b = Parse(right);
        for (int i = 0; i < 3; i++)
        {
            int c = a[i].CompareTo(b[i]);
            if (c != 0)
            {
                return c;
            }
        }
        return 0;
    }
    private static int[] Parse(string version)
    {
        string[] parts = version.Split('.');
        int[] values = new int[3];
        for (int i = 0; i < 3; i++)
        {
            values[i] = i < parts.Length ? Number(parts[i]) : 0;
        }
        return values;
    }
    private static int Number(string part)
    {
        return int.TryParse(part, out int n) ? n : 0;
    }
}

public static class RuntimePlatform
{
    public static string CurrentRid
    {
        get
        {
            if (OperatingSystem.IsWindows())
            {
                return RuntimeInformation.ProcessArchitecture switch
                {
                    Architecture.X64 => "win-x64",
                    Architecture.Arm64 => "win-arm64",
                    _ => "win-x86",
                };
            }
            return RuntimeInformation.ProcessArchitecture switch
            {
                Architecture.X64 => "linux-x64",
                Architecture.Arm64 => "linux-arm64",
                _ => throw new PlatformNotSupportedException("Unsupported architecture."),
            };
        }
    }
}

public static class ReleaseJson
{
    public static ReleaseInfo? Parse(string json)
    {
        try
        {
            using JsonDocument document = JsonDocument.Parse(json);
            return Parse(document.RootElement);
        }
        catch (JsonException)
        {
            return null;
        }
    }
    public static ReleaseInfo? Parse(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object)
        {
            return null;
        }
        string? tag = GetString(root, "tag_name");
        if (string.IsNullOrEmpty(tag))
        {
            return null;
        }
        List<ReleaseAsset> assets = new();
        if (root.TryGetProperty("assets", out JsonElement assetsElement) && assetsElement.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement asset in assetsElement.EnumerateArray())
            {
                string? name = GetString(asset, "name");
                string? url = GetString(asset, "browser_download_url");
                if (name is null || url is null)
                {
                    continue;
                }
                long size = 0;
                if (asset.TryGetProperty("size", out JsonElement sizeElement) && sizeElement.ValueKind == JsonValueKind.Number)
                {
                    sizeElement.TryGetInt64(out long parsed);
                    size = parsed;
                }
                assets.Add(new ReleaseAsset(name, url, size));
            }
        }
        return new ReleaseInfo(ReleaseVersion.Normalize(tag), tag, assets);
    }
    private static string? GetString(JsonElement element, string name)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(name, out JsonElement property) || property.ValueKind != JsonValueKind.String)
        {
            return null;
        }
        return property.GetString();
    }
}

public static class ReleaseAssetFor
{
    public static ReleaseAsset? Match(ReleaseInfo release)
    {
        string rid = RuntimePlatform.CurrentRid;
        foreach (ReleaseAsset asset in release.Assets)
        {
            if (asset.Name.Contains(rid, StringComparison.OrdinalIgnoreCase))
            {
                return asset;
            }
        }
        return null;
    }
}
