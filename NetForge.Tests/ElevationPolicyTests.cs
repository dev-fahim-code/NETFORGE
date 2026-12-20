using NETFORGE;
using Xunit;

namespace NetForge.Tests;

public class ElevationPolicyTests
{
    private static readonly string Root = Path.Combine(Path.GetTempPath(), "nf_pf_" + Guid.NewGuid().ToString("N"));
    private static readonly string ProgramFiles = Path.Combine(Root, "Program Files");
    private static readonly string Windows = Path.Combine(Root, "Windows");
    private static readonly string[] Roots = { ProgramFiles, Windows };

    [Fact]
    public void ExeInProgramFiles_MayOfferSelfElevation() =>
        Assert.True(ElevationPolicy.IsProtectedLocation(Path.Combine(ProgramFiles, "NETFORGE", "NETFORGE.exe"), Roots));

    [Fact]
    public void ExeInTheWindowsFolder_MayOfferSelfElevation() =>
        Assert.True(ElevationPolicy.IsProtectedLocation(Path.Combine(Windows, "NETFORGE.exe"), Roots));

    [Fact]
    public void ExeInAPerUserFolder_NeverOffersSelfElevation()
    {
        string local = Path.Combine(Root, "Users", "me", "AppData", "Local", "Programs", "NETFORGE", "NETFORGE.exe");
        Assert.False(ElevationPolicy.IsProtectedLocation(local, Roots));
    }

    [Fact]
    public void FolderWhoseNameOnlyStartsLikeProgramFiles_IsNotProtected() =>
        Assert.False(ElevationPolicy.IsProtectedLocation(Path.Combine(Root, "Program Files Evil", "NETFORGE.exe"), Roots));

    [Fact]
    public void DotDotSegments_AreResolvedBeforeComparing() =>
        Assert.False(ElevationPolicy.IsProtectedLocation(Path.Combine(ProgramFiles, "..", "Users", "me", "NETFORGE.exe"), Roots));

    [Fact]
    public void CaseDifferences_DoNotMatter_OnWindowsPaths()
    {
        if (!OperatingSystem.IsWindows()) return;   // paths are case-sensitive elsewhere
        Assert.True(ElevationPolicy.IsProtectedLocation(Path.Combine(ProgramFiles.ToUpperInvariant(), "x.exe"), Roots));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void NoPath_IsNotProtected(string? path) => Assert.False(ElevationPolicy.IsProtectedLocation(path, Roots));

    [Fact]
    public void EmptyOrMissingRoots_ProtectNothing()
    {
        Assert.False(ElevationPolicy.IsProtectedLocation(Path.Combine(ProgramFiles, "x.exe"), new string?[] { null, "", "  " }));
        Assert.False(ElevationPolicy.IsProtectedLocation(Path.Combine(ProgramFiles, "x.exe"), Array.Empty<string>()));
    }

    [Fact]
    public void ADriveRootIsNeverAProtectedRoot()
    {
        string driveRoot = Path.GetPathRoot(Path.GetTempPath())!;
        Assert.False(ElevationPolicy.IsProtectedLocation(Path.Combine(driveRoot, "Users", "me", "NETFORGE.exe"), new[] { driveRoot }));
    }
}
