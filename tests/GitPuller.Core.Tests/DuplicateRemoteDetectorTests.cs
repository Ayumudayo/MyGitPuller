using GitPuller;

namespace GitPuller.Core.Tests;

public sealed class DuplicateRemoteDetectorTests
{
    [Fact]
    public void FindDuplicateGroups_NormalizesTransportDefaultPortsAndCredentials()
    {
        var observations = new[]
        {
            Observation(
                @"C:\Library\one",
                "https://token:super-secret@example.com/org/repo.git?access_token=query-secret#fragment-secret",
                3),
            Observation(@"C:\Library\two", "git@example.com:org/repo/", 7),
            Observation(@"C:\Library\three", "ssh://deploy-key@example.com:22/org/repo.git", 11)
        };

        var group = Assert.Single(DuplicateRemoteDetector.FindDuplicateGroups(observations));

        Assert.Equal(3, group.RepositoryCount);
        Assert.Equal(TimeSpan.FromSeconds(21), group.AggregateElapsed);
        Assert.Equal(
            new[] { @"C:\Library\one", @"C:\Library\three", @"C:\Library\two" },
            group.Repositories.Select(repository => repository.RepositoryPath));
        Assert.StartsWith("sha256:", group.RemoteFingerprint, StringComparison.Ordinal);
        Assert.Equal("sha256:".Length + 64, group.RemoteFingerprint.Length);

        var diagnosticText = group.ToString() + string.Join('|', group.Repositories);
        Assert.DoesNotContain("super-secret", diagnosticText, StringComparison.Ordinal);
        Assert.DoesNotContain("query-secret", diagnosticText, StringComparison.Ordinal);
        Assert.DoesNotContain("fragment-secret", diagnosticText, StringComparison.Ordinal);
        Assert.DoesNotContain("example.com", diagnosticText, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("org/repo", diagnosticText, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void FindDuplicateGroups_DoesNotMergeDifferentPathsPathCaseOrNonDefaultPorts()
    {
        var observations = new[]
        {
            Observation("path-a-1", "https://example.com/Org/repo.git", 1),
            Observation("path-a-2", "ssh://example.com/Org/repo", 2),
            Observation("path-b-1", "https://example.com/org/repo.git", 3),
            Observation("path-b-2", "git@example.com:org/repo", 4),
            Observation("path-c-1", "ssh://example.com:2222/Org/repo.git", 5),
            Observation("path-c-2", "ssh://other@example.com:2222/Org/repo", 6)
        };

        var groups = DuplicateRemoteDetector.FindDuplicateGroups(observations);

        Assert.Equal(3, groups.Count);
        Assert.All(groups, group => Assert.Equal(2, group.RepositoryCount));
        Assert.Equal(3, groups.Select(group => group.RemoteFingerprint).Distinct(StringComparer.Ordinal).Count());
    }

    [Fact]
    public void FindDuplicateGroups_IgnoresMissingRelativeAndUnsupportedRemotes()
    {
        var observations = new[]
        {
            Observation("missing", null, 1),
            Observation("blank", "   ", 1),
            Observation("relative", "../shared/repo.git", 1),
            Observation("helper", "ext::helper %S repo", 1),
            Observation("unsupported", "ftp://example.com/org/repo.git", 1)
        };

        Assert.Empty(DuplicateRemoteDetector.FindDuplicateGroups(observations));
    }

    [Fact]
    public void FindDuplicateGroups_OrdersDominantCostFirstAndMembersByPath()
    {
        var observations = new[]
        {
            Observation("z-last", "https://first.example/team/repo.git", 8),
            Observation("a-first", "git@first.example:team/repo.git", 7),
            Observation("d", "https://second.example/team/repo.git", 2),
            Observation("c", "git@second.example:team/repo.git", 1)
        };

        var groups = DuplicateRemoteDetector.FindDuplicateGroups(observations);

        Assert.Equal(new[] { TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(3) }, groups.Select(group => group.AggregateElapsed));
        Assert.Equal(new[] { "a-first", "z-last" }, groups[0].Repositories.Select(repository => repository.RepositoryPath));
    }

    [Fact]
    public void FindDuplicateGroups_RejectsNegativeElapsedWithoutEchoingRemote()
    {
        const string secretRemote = "https://token:secret@example.com/org/repo.git";
        var exception = Assert.Throws<ArgumentOutOfRangeException>(() =>
            DuplicateRemoteDetector.FindDuplicateGroups(new[]
            {
                new RepositoryRemoteObservation("repo", secretRemote, TimeSpan.FromTicks(-1))
            }));

        Assert.DoesNotContain(secretRemote, exception.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("secret", exception.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void FindDuplicateGroups_RejectsDuplicateRepositoryPaths()
    {
        var observations = new[]
        {
            Observation(@"C:\Library\Repo", "https://example.com/org/repo.git", 1),
            Observation(@"c:\library\repo\", "https://example.com/org/repo.git", 2)
        };

        Assert.Throws<ArgumentException>(() => DuplicateRemoteDetector.FindDuplicateGroups(observations));
    }

    private static RepositoryRemoteObservation Observation(
        string repositoryPath,
        string? remoteUrl,
        double elapsedSeconds)
    {
        return new RepositoryRemoteObservation(repositoryPath, remoteUrl, TimeSpan.FromSeconds(elapsedSeconds));
    }
}
