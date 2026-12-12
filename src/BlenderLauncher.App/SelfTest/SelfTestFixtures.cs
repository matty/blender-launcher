namespace BlenderLauncher.App.SelfTest;

/// <summary>
/// The test fixtures some checks read (saved pages, archives), embedded from tests/BlenderLauncher.Core.Tests/Fixtures
/// only when the exe is built with <c>IncludeSelfTestFixtures=true</c> (<c>scripts/publish.ps1
/// -IncludeSelfTestFixtures</c>, as CI does). Release builds leave them out, and the checks that need them report
/// themselves as skipped (<see cref="NotEmbedded"/>) rather than failed.
/// </summary>
internal static class SelfTestFixtures
{
    private const string Prefix = "Fixtures/";

    /// <summary>True when the fixtures are embedded in this build.</summary>
    public static bool Embedded { get; } =
        typeof(SelfTestFixtures).Assembly.GetManifestResourceNames().Any(n => n.StartsWith(Prefix, StringComparison.Ordinal));

    /// <summary>The result for a check that needs the fixtures when they are not embedded.</summary>
    public static SelfTestResult NotEmbedded() =>
        SelfTestResult.Skip("test fixtures not embedded (publish with -IncludeSelfTestFixtures to run this check)");

    /// <summary>Opens the embedded fixture <paramref name="name"/>; throws <see cref="FileNotFoundException"/> when it is missing.</summary>
    public static Stream Open(string name) =>
        typeof(SelfTestFixtures).Assembly.GetManifestResourceStream(Prefix + name)
        ?? throw new FileNotFoundException("embedded fixture missing", name);
}
