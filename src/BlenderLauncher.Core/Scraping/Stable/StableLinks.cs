using BlenderLauncher.Core.Logging;

namespace BlenderLauncher.Core.Scraping.Stable;

/// <summary>
/// The rule for stable download links that come from somewhere other than a fresh scrape: the hosted or bundled
/// seed and the stable cache on disk. The hosted seed is fetched from a third-party repository and is written to
/// the cache as-is, so its links are checked before any of them is offered for download.
/// </summary>
public static class StableLinks
{
    /// <summary>The only host stable archives are downloaded from.</summary>
    public const string Host = "download.blender.org";

    /// <summary>Every stable archive lives under this path on <see cref="Host"/>.</summary>
    public const string PathPrefix = "/release/";

    /// <summary>
    /// True when <paramref name="link"/> is an absolute <c>https://download.blender.org/release/…</c> URL on the default
    /// port, with no user info, query or fragment, already in canonical form (so no dot segments, escaped dots or
    /// odd casing can move it elsewhere on the host), naming a file below <see cref="PathPrefix"/>.
    /// </summary>
    public static bool IsTrusted(string? link)
    {
        if (string.IsNullOrEmpty(link) || !Uri.TryCreate(link, UriKind.Absolute, out var uri))
        {
            return false;
        }

        return uri.Scheme == Uri.UriSchemeHttps &&
               uri.Host == Host &&
               uri.IsDefaultPort &&
               uri.UserInfo.Length == 0 &&
               uri.Query.Length == 0 &&
               uri.Fragment.Length == 0 &&
               uri.AbsolutePath.StartsWith(PathPrefix, StringComparison.Ordinal) &&
               uri.AbsolutePath.Length > PathPrefix.Length &&
               !uri.AbsolutePath.EndsWith('/') &&
               !link.Contains('%', StringComparison.Ordinal) &&
               !link.Contains('\\', StringComparison.Ordinal) &&
               string.Equals(uri.AbsoluteUri, link, StringComparison.Ordinal);
    }

    /// <summary>
    /// Removes every asset of <paramref name="cache"/> whose link fails <see cref="IsTrusted"/>, logging a warning
    /// for each (naming <paramref name="origin"/>). Returns how many were removed.
    /// </summary>
    public static int DropUntrusted(ScraperCache cache, string origin, Log? log)
    {
        ArgumentNullException.ThrowIfNull(cache);
        var dropped = 0;
        foreach (var (version, folder) in cache.Folders)
        {
            dropped += folder.Assets.RemoveAll(build =>
            {
                if (IsTrusted(build.Link))
                {
                    return false;
                }

                log?.Warning($"Dropped stable build {version} from {origin}: {build.Link} is not an https://{Host}{PathPrefix} link");
                return true;
            });
        }

        return dropped;
    }
}
