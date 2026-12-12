using BlenderLauncher.Core.Scraping.Stable;

namespace BlenderLauncher.Core.Tests.Scraping.Stable;

public sealed class StableLinksTests
{
    [Theory]
    [InlineData("https://download.blender.org/release/Blender5.3/blender-5.3.0-windows-x64.zip", true)]
    [InlineData("https://download.blender.org/release/Blender2.48a/blender-2.48a-windows64.zip", true)]
    [InlineData("https://download.blender.org/release/Blender2.53beta/blender-2.53-beta-windows64.zip", true)]
    [InlineData("http://download.blender.org/release/Blender5.3/blender-5.3.0-windows-x64.zip", false)]
    [InlineData("https://evil.example/release/Blender5.3/blender-5.3.0-windows-x64.zip", false)]
    [InlineData("https://download.blender.org.evil.example/release/Blender5.3/blender-5.3.0-windows-x64.zip", false)]
    [InlineData("https://evil.example@download.blender.org/release/Blender5.3/blender-5.3.0-windows-x64.zip", false)]
    [InlineData("https://download.blender.org@evil.example/release/Blender5.3/blender-5.3.0-windows-x64.zip", false)]
    [InlineData("https://download.blender.org:8443/release/Blender5.3/blender-5.3.0-windows-x64.zip", false)]
    [InlineData("https://DOWNLOAD.blender.org/release/Blender5.3/blender-5.3.0-windows-x64.zip", false)]
    [InlineData("https://download.blender.org/releases/Blender5.3/blender-5.3.0-windows-x64.zip", false)]
    [InlineData("https://download.blender.org/source/blender-5.3.0.tar.xz", false)]
    [InlineData("https://download.blender.org/release/../source/blender-5.3.0-windows-x64.zip", false)]
    [InlineData("https://download.blender.org/release/%2e%2e/source/blender-5.3.0-windows-x64.zip", false)]
    [InlineData("https://download.blender.org/release/Blender5.3\\blender-5.3.0-windows-x64.zip", false)]
    [InlineData("https://download.blender.org/release/Blender5.3/blender-5.3.0-windows-x64.zip?x=1", false)]
    [InlineData("https://download.blender.org/release/Blender5.3/blender-5.3.0-windows-x64.zip#x", false)]
    [InlineData("https://download.blender.org/release/", false)]
    [InlineData("https://download.blender.org/release/Blender5.3/", false)]
    [InlineData("/release/Blender5.3/blender-5.3.0-windows-x64.zip", false)]
    [InlineData("file:///C:/release/blender.zip", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void Only_https_download_blender_org_release_links_are_trusted(string? link, bool trusted) =>
        Assert.Equal(trusted, StableLinks.IsTrusted(link));
}
