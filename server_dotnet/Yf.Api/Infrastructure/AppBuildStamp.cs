using System.Text.RegularExpressions;

namespace Yf.Api.Infrastructure;

/// <summary>
/// The build stamp of the deployed SPA. The web build writes <c>&lt;meta name="yf-build"&gt;</c> into index.html;
/// every <c>/api</c> response repeats it so a tab that stayed open across a release can tell that its code is
/// older than the site's and reload. No deployed SPA (development, a bare API) means no stamp and no header.
/// </summary>
internal static partial class AppBuildStamp
{
    public const string HeaderName = "X-Yf-Build";

    [GeneratedRegex("""<meta\s+name="yf-build"\s+content="([A-Za-z0-9_-]{1,64})"\s*/?>""", RegexOptions.IgnoreCase)]
    private static partial Regex MetaPattern();

    /// <summary>Read once at startup: a release replaces the site and restarts the process.</summary>
    public static string? Read(string webRoot)
    {
        try
        {
            var index = Path.Combine(webRoot, "index.html");
            return File.Exists(index) ? Parse(File.ReadAllText(index)) : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    internal static string? Parse(string html)
    {
        var match = MetaPattern().Match(html);
        return match.Success ? match.Groups[1].Value : null;
    }
}
