using ResponsivenessManager.Core;

namespace ResponsivenessManager.Tests;

public sealed class DefenderExclusionAuditTests
{
    [Fact]
    public void DirectoryExclusionCoversDescendantsButNotSiblingPrefixes()
    {
        Assert.True(DefenderExclusionAudit.MatchesPathExclusion(
            @"C:\Games\Title\game.exe", [@"C:\Games"]));
        Assert.False(DefenderExclusionAudit.MatchesPathExclusion(
            @"C:\GamesBackup\game.exe", [@"C:\Games"]));
    }

    [Fact]
    public void ExactProcessPathAndExecutableNameAreRecognized()
    {
        Assert.True(DefenderExclusionAudit.MatchesProcessExclusion(
            @"C:\Tools\rg.exe", [@"C:\Tools\rg.exe"]));
        Assert.True(DefenderExclusionAudit.MatchesProcessExclusion(
            @"C:\Tools\rg.exe", ["rg.exe"]));
        Assert.False(DefenderExclusionAudit.MatchesPathExclusion(@"C:\Tools\rg.exe", []));
    }

    [Fact]
    public void EmptyOrUnrelatedExclusionsDoNotClaimCoverage()
    {
        Assert.False(DefenderExclusionAudit.MatchesPathExclusion(
            @"C:\Program Files\Microsoft OneDrive\OneDrive.exe", []));
        Assert.False(DefenderExclusionAudit.MatchesPathExclusion(
            @"C:\Program Files\Microsoft OneDrive\OneDrive.exe", [@"C:\Games"]));
    }

    [Theory]
    [InlineData("")]
    [InlineData("relative.exe")]
    [InlineData(@"C:\Games\*.exe")]
    public void UnsupportedOrInvalidPathsDoNotClaimExactMatches(string path) =>
        Assert.False(DefenderExclusionAudit.MatchesPathExclusion(path, [@"C:\Games"]));
}
