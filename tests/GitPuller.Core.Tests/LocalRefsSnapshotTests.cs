using GitPuller;

namespace GitPuller.Core.Tests;

public sealed class LocalRefsSnapshotTests
{
    private const string ShaA = "1111111111111111111111111111111111111111";
    private const string ShaB = "2222222222222222222222222222222222222222";
    private const string ShaC = "3333333333333333333333333333333333333333";

    [Fact]
    public void TryParse_ReadsNamesShasUpstreamsAndCurrentMarker_FromNulDelimitedOutput()
    {
        var output = string.Join(
            "\r\n",
            $"refs/heads/main\0{ShaA}\0origin/main\0*",
            $"refs/heads/feature/topic.with-dots\0{ShaB}\0upstream/feature/topic.with-dots\0 ",
            $"refs/heads/기능/한글\0{ShaC}\0\0 ");

        var parsed = LocalRefsSnapshot.TryParse(output, out var snapshot);

        Assert.True(parsed);
        Assert.True(snapshot.Succeeded);
        Assert.Equal("main", snapshot.CurrentBranchName);
        Assert.Equal(3, snapshot.Branches.Count);

        var main = snapshot.Branches["refs/heads/main"];
        Assert.Equal("main", main.BranchName);
        Assert.Equal(ShaA, main.Sha);
        Assert.Equal("origin/main", main.UpstreamShortName);
        Assert.True(main.IsCurrent);

        var dotted = snapshot.Branches["refs/heads/feature/topic.with-dots"];
        Assert.Equal("feature/topic.with-dots", dotted.BranchName);
        Assert.Equal(ShaB, dotted.Sha);
        Assert.Equal("upstream/feature/topic.with-dots", dotted.UpstreamShortName);
        Assert.False(dotted.IsCurrent);

        var unicode = snapshot.Branches["refs/heads/기능/한글"];
        Assert.Null(unicode.UpstreamShortName);
        Assert.False(unicode.IsCurrent);
    }

    [Fact]
    public void TryParse_AcceptsTrimmedFinalNonCurrentHeadMarker_AndDetachedHead()
    {
        var output = $"refs/heads/main\0{ShaA}\0origin/main\0 \nrefs/heads/topic\0{ShaB}\0\0";

        var parsed = LocalRefsSnapshot.TryParse(output, out var snapshot);

        Assert.True(parsed);
        Assert.True(snapshot.Succeeded);
        Assert.Null(snapshot.CurrentBranchName);
        Assert.All(snapshot.Branches.Values, branch => Assert.False(branch.IsCurrent));
    }

    [Fact]
    public void TryParse_EmptyOutput_IsSuccessfulEmptySnapshot()
    {
        var parsed = LocalRefsSnapshot.TryParse(string.Empty, out var snapshot);

        Assert.True(parsed);
        Assert.True(snapshot.Succeeded);
        Assert.Empty(snapshot.Branches);
        Assert.Null(snapshot.CurrentBranchName);
    }

    [Theory]
    [InlineData("refs/heads/main\0sha\0origin/main")]
    [InlineData("refs/tags/v1\0sha\0\0*")]
    [InlineData("refs/heads/main\0\0origin/main\0*")]
    [InlineData("refs/heads/main\0sha\0origin/main\0?")]
    public void TryParse_RejectsMalformedRecords(string output)
    {
        var parsed = LocalRefsSnapshot.TryParse(output, out var snapshot);

        Assert.False(parsed);
        Assert.False(snapshot.Succeeded);
        Assert.Empty(snapshot.Branches);
    }

    [Fact]
    public void TryParse_RejectsDuplicateRefsAndMultipleCurrentMarkers()
    {
        var duplicate = $"refs/heads/main\0{ShaA}\0\0*\nrefs/heads/main\0{ShaB}\0\0 ";
        var multipleCurrent = $"refs/heads/main\0{ShaA}\0\0*\nrefs/heads/topic\0{ShaB}\0\0*";

        Assert.False(LocalRefsSnapshot.TryParse(duplicate, out _));
        Assert.False(LocalRefsSnapshot.TryParse(multipleCurrent, out _));
    }
}
