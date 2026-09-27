using GitPuller;

namespace GitPuller.Core.Tests;

public sealed class SubmoduleStatusEntryTests
{
    private const string Sha = "1111111111111111111111111111111111111111";

    [Theory]
    [InlineData("-", true)]
    [InlineData(" ", false)]
    [InlineData("+", false)]
    [InlineData("U", false)]
    public void TryParse_PreservesStatusAndPathWithSpaces(string prefix, bool expectedUninitialized)
    {
        var line = $"{prefix}{Sha} deps/lib space (heads/main)";

        var parsed = SubmoduleStatusEntry.TryParse(line, out var entry);

        Assert.True(parsed);
        Assert.Equal(Sha, entry.Sha);
        Assert.Equal("deps/lib space", entry.Path);
        Assert.Equal(expectedUninitialized, entry.IsUninitialized);
    }

    [Fact]
    public void TryParse_UninitializedLineWithoutDescription_PreservesWholePath()
    {
        var parsed = SubmoduleStatusEntry.TryParse($"-{Sha} deps/lib space", out var entry);

        Assert.True(parsed);
        Assert.True(entry.IsUninitialized);
        Assert.Equal("deps/lib space", entry.Path);
    }

    [Fact]
    public void TryParse_NestedPathAndUnicode_ArePreserved()
    {
        var parsed = SubmoduleStatusEntry.TryParse($" {Sha} deps/기능/lib nested (v1.0-2-g1234567)", out var entry);

        Assert.True(parsed);
        Assert.Equal("deps/기능/lib nested", entry.Path);
    }

    [Theory]
    [InlineData("")]
    [InlineData("1111111 path")]
    [InlineData("?1111111111111111111111111111111111111111 path")]
    [InlineData("- path")]
    [InlineData("-1111111111111111111111111111111111111111")]
    public void TryParse_RejectsMalformedLines(string line)
    {
        Assert.False(SubmoduleStatusEntry.TryParse(line, out _));
    }
}
