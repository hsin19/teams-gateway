using System.Reflection;

namespace Microsoft.Extensions.Hosting;

/// <summary>
/// This program's version, from the <see cref="AssemblyInformationalVersionAttribute"/> the SDK puts in at build time:
/// a release passes <c>-p:Version</c>, followed by the commit Source Link gets from git. The commit is cut to 7
/// characters, for example <c>0.3.0+33be044</c>; a local build is <c>0.0.0-dev+…</c> (<c>Directory.Build.props</c> in
/// the root).
/// </summary>
public static class AppVersion
{
    private const int ShortShaLength = 7;

    public static string Value { get; } = Shorten(
        Assembly.GetEntryAssembly()?.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion);

    internal static string Shorten(string? informationalVersion)
    {
        if (string.IsNullOrEmpty(informationalVersion))
            return "unknown";
        var plus = informationalVersion.IndexOf('+');
        return plus >= 0 && informationalVersion.Length > plus + 1 + ShortShaLength
            ? informationalVersion[..(plus + 1 + ShortShaLength)]
            : informationalVersion;
    }
}
