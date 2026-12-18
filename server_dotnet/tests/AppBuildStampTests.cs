using Yf.Api.Infrastructure;

namespace Yf.Api.Tests;

public sealed class AppBuildStampTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("yf_build_stamp_").FullName;

    [Fact]
    public void ReadsTheStampTheWebBuildWritesIntoIndexHtml()
    {
        File.WriteAllText(Path.Combine(root, "index.html"),
            """<!doctype html><html><head><meta name="yf-build" content="Ab3_x-9QzK1mN0pQ"><meta charset="UTF-8" /></head></html>""");
        Assert.Equal("Ab3_x-9QzK1mN0pQ", AppBuildStamp.Read(root));
    }

    [Fact]
    public void NoDeployedSpaOrNoStampMeansNoHeader()
    {
        Assert.Null(AppBuildStamp.Read(root));
        Assert.Null(AppBuildStamp.Read(Path.Combine(root, "missing")));
        File.WriteAllText(Path.Combine(root, "index.html"), "<!doctype html><title>dev</title>");
        Assert.Null(AppBuildStamp.Read(root));
    }

    [Theory]
    [InlineData("""<meta name="yf-build" content="">""")]
    [InlineData("""<meta name="yf-build" content="a b">""")]
    [InlineData("""<meta name="yf-build" content="<script>">""")]
    public void RefusesValuesThatAreNotAPlainToken(string html) => Assert.Null(AppBuildStamp.Parse(html));

    public void Dispose()
    {
        try { Directory.Delete(root, recursive: true); }
        catch (IOException) { }
    }
}
