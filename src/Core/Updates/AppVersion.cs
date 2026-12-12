using System.Reflection;
namespace OSTream.Core.Updates;

public static class AppVersion
{
    public static string Current => Get();
    private static string Get()
    {
        Assembly assembly = Assembly.GetEntryAssembly() ?? typeof(AppVersion).Assembly;
        string? version = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (version is null && assembly.GetName().Version is { } v)
        {
            version = v.ToString();
        }
        if (!string.IsNullOrEmpty(version))
        {
            return ReleaseVersion.Normalize(version);
        }
        return "0.0.0";
    }
}
