using System.Reflection;

namespace Auralis.App;

internal static class AppVersion
{
    // InformationalVersion retains prerelease labels; the source hash is not a release number.
    internal static string Current { get; } = typeof(AppVersion).Assembly
        .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0]
        ?? typeof(AppVersion).Assembly.GetName().Version?.ToString(3) ?? "未知";
}