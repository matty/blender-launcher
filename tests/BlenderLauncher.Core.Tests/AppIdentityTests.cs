using BlenderLauncher.Core;

namespace BlenderLauncher.Core.Tests;

public class AppIdentityTests
{
    [Fact]
    public void Version_comes_from_the_build()
    {
        // The build version without its "+commit" metadata, so the test does not need changing on every bump.
        var info = typeof(AppIdentity).Assembly
            .GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
            .Cast<System.Reflection.AssemblyInformationalVersionAttribute>().Single().InformationalVersion;
        Assert.Equal(info.Split('+')[0], AppIdentity.Version);
        Assert.True(BlenderLauncher.Core.Versioning.SemVer.TryParse(AppIdentity.Version, out _), AppIdentity.Version);
    }

    [Fact]
    public void Technical_id_differs_from_upstream()
    {
        Assert.Equal("BlenderLauncherNet", AppIdentity.TechnicalId);
        Assert.Equal("Blender Launcher.exe", AppIdentity.ExecutableName);
    }
}