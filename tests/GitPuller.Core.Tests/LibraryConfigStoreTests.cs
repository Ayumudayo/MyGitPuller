using System.Text;
using System.Text.Json;
using GitPuller;

namespace GitPuller.Core.Tests;

public sealed class LibraryConfigStoreTests : IDisposable
{
    private readonly string tempRoot = Path.Combine(Path.GetTempPath(), "MyGitPuller.Core.Tests", Guid.NewGuid().ToString("N"));

    public LibraryConfigStoreTests()
    {
        Directory.CreateDirectory(tempRoot);
    }

    [Fact]
    public async Task LoadAsync_WhenConfigIsMissing_ReturnsDefaults()
    {
        var libraryRoot = Path.Combine(tempRoot, "Library");
        Directory.CreateDirectory(libraryRoot);

        var store = new LibraryConfigStore();

        var config = await store.LoadAsync(libraryRoot, CancellationToken.None);

        Assert.Equal(Path.GetFullPath(libraryRoot), config.LibraryRoot);
        Assert.Empty(config.Categories);
        Assert.Empty(config.Repositories);
        Assert.Empty(config.RemovedRepositories);
        Assert.Empty(config.ExcludedPaths);
        Assert.Equal(new GitPullerOptions(), config.DefaultOptions);
    }

    [Fact]
    public async Task SaveAsync_ThenLoadAsync_RoundTripsConfigState()
    {
        var libraryRoot = Path.Combine(tempRoot, "Library");
        Directory.CreateDirectory(libraryRoot);

        var removedAt = new DateTimeOffset(2026, 5, 28, 10, 15, 30, TimeSpan.FromHours(9));
        var config = new LibraryConfig
        {
            LibraryRoot = libraryRoot,
            Categories = ["Plugins", "Tools"],
            Repositories =
            [
                new LibraryRepositoryConfig
                {
                    Name = "RepoA",
                    Path = Path.Combine(libraryRoot, "Plugins", "RepoA"),
                    Category = "Plugins",
                    RemoteUrl = "git@github.com:example/repo-a.git"
                }
            ],
            RemovedRepositories =
            [
                new RemovedRepositoryRecord
                {
                    Name = "RepoB",
                    OriginalPath = Path.Combine(libraryRoot, "Tools", "RepoB"),
                    RemovedPath = Path.Combine(libraryRoot, ".mygitpuller", "removed", "Tools", "RepoB"),
                    Category = "Tools",
                    RemoteUrl = "https://example.invalid/repo-b.git",
                    RemovedAt = removedAt
                }
            ],
            ExcludedPaths = ["Plugins/Generated", "Archive", "Plugins\\Generated\\", "Tools/../Archive"],
            DefaultOptions = new GitPullerOptions
            {
                MaxDegreeOfParallelism = 3,
                InitMissingSubmodules = false,
                ForceSync = false,
                CleanUntracked = false,
                PullFfOnly = false,
                SyncAllBranches = false,
                StaleGitLockCleanup = false,
                VerboseReport = true,
                GitTimeoutMilliseconds = 120000,
                StaleGitLockAge = TimeSpan.FromMinutes(30)
            }
        };

        var store = new LibraryConfigStore();
        await store.SaveAsync(config, CancellationToken.None);

        var loaded = await store.LoadAsync(libraryRoot, CancellationToken.None);

        Assert.Equal(Path.GetFullPath(libraryRoot), loaded.LibraryRoot);
        Assert.Equal(["Plugins", "Tools"], loaded.Categories);
        var repository = Assert.Single(loaded.Repositories);
        Assert.Equal("RepoA", repository.Name);
        Assert.Equal(Path.GetFullPath(Path.Combine(libraryRoot, "Plugins", "RepoA")), repository.Path);
        Assert.Equal("Plugins", repository.Category);
        Assert.Equal("git@github.com:example/repo-a.git", repository.RemoteUrl);

        var removed = Assert.Single(loaded.RemovedRepositories);
        Assert.Equal("RepoB", removed.Name);
        Assert.Equal(Path.GetFullPath(Path.Combine(libraryRoot, "Tools", "RepoB")), removed.OriginalPath);
        Assert.Equal(Path.GetFullPath(Path.Combine(libraryRoot, ".mygitpuller", "removed", "Tools", "RepoB")), removed.RemovedPath);
        Assert.Equal("Tools", removed.Category);
        Assert.Equal("https://example.invalid/repo-b.git", removed.RemoteUrl);
        Assert.Equal(removedAt, removed.RemovedAt);
        Assert.Equal(["Archive", "Plugins/Generated"], loaded.ExcludedPaths);
        Assert.Equal(config.DefaultOptions, loaded.DefaultOptions);
    }

    [Fact]
    public async Task SaveAsync_WhenWinUiOnlyExclusionIsCleared_PreservesRollbackHistory()
    {
        var libraryRoot = Path.Combine(tempRoot, "Library");
        var excludedDirectory = Path.Combine(libraryRoot, "Archive");
        var nextExcludedDirectory = Path.Combine(libraryRoot, "Generated");
        Directory.CreateDirectory(excludedDirectory);
        Directory.CreateDirectory(nextExcludedDirectory);
        var store = new LibraryConfigStore();

        await store.SaveAsync(
            new LibraryConfig
            {
                LibraryRoot = libraryRoot,
                ExcludedPaths = ["Archive"]
            },
            CancellationToken.None);

        Assert.Equal(["Archive"], ReadRollbackExcludedPaths(libraryRoot));

        await store.SaveAsync(
            new LibraryConfig
            {
                LibraryRoot = libraryRoot,
                ExcludedPaths = ["Generated"]
            },
            CancellationToken.None);

        Assert.Equal(["Archive", "Generated"], ReadRollbackExcludedPaths(libraryRoot));

        await store.SaveAsync(
            new LibraryConfig
            {
                LibraryRoot = libraryRoot,
                ExcludedPaths = []
            },
            CancellationToken.None);

        var loaded = await store.LoadAsync(libraryRoot, CancellationToken.None);
        Assert.Empty(loaded.ExcludedPaths);
        Assert.True(Directory.Exists(excludedDirectory));
        Assert.True(Directory.Exists(nextExcludedDirectory));
        Assert.Equal(["Archive", "Generated"], ReadRollbackExcludedPaths(libraryRoot));
    }

    [Fact]
    public async Task SaveAsync_WhenRollbackManifestCannotBePreserved_LeavesExistingConfigUnchanged()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var libraryRoot = Path.Combine(tempRoot, "Library");
        Directory.CreateDirectory(Path.Combine(libraryRoot, "Archive"));
        var store = new LibraryConfigStore();
        await store.SaveAsync(
            new LibraryConfig
            {
                LibraryRoot = libraryRoot,
                Categories = ["Before"],
                ExcludedPaths = ["Archive"]
            },
            CancellationToken.None);

        var configPath = LibraryConfigStore.GetDefaultConfigPath(libraryRoot);
        var configBeforeFailure = await File.ReadAllBytesAsync(configPath);
        var manifestPath = RollbackExclusionManifestStore.GetManifestPath(libraryRoot);
        using var manifestLock = new FileStream(
            manifestPath,
            FileMode.Open,
            FileAccess.ReadWrite,
            FileShare.None);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            store.SaveAsync(
                new LibraryConfig
                {
                    LibraryRoot = libraryRoot,
                    Categories = ["After"],
                    ExcludedPaths = []
                },
                CancellationToken.None));

        Assert.Contains(manifestPath, exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(configBeforeFailure, await File.ReadAllBytesAsync(configPath));
    }

    [Fact]
    public async Task LoadAsync_NormalizesAndDeduplicatesExcludedPaths()
    {
        var libraryRoot = Path.Combine(tempRoot, "Library");
        Directory.CreateDirectory(Path.Combine(libraryRoot, ".mygitpuller"));
        var configPath = LibraryConfigStore.GetDefaultConfigPath(libraryRoot);
        var json = JsonSerializer.Serialize(new
        {
            excludedPaths = new string?[]
            {
                "Generated\\Cache\\",
                "Generated/Cache",
                "Generated/Temp/../Cache",
                "Archive",
                null,
                " "
            }
        });
        await File.WriteAllTextAsync(configPath, json, Encoding.UTF8);

        var config = await new LibraryConfigStore().LoadAsync(libraryRoot, CancellationToken.None);

        Assert.Equal(["Archive", "Generated/Cache"], config.ExcludedPaths);
    }

    [Theory]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData("../Outside")]
    public async Task LoadAsync_WhenExcludedPathTargetsOrEscapesRoot_FailsClosed(string excludedPath)
    {
        var libraryRoot = Path.Combine(tempRoot, "Library");
        Directory.CreateDirectory(Path.Combine(libraryRoot, ".mygitpuller"));
        var configPath = LibraryConfigStore.GetDefaultConfigPath(libraryRoot);
        var json = JsonSerializer.Serialize(new { excludedPaths = new[] { excludedPath } });
        await File.WriteAllTextAsync(configPath, json, Encoding.UTF8);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new LibraryConfigStore().LoadAsync(libraryRoot, CancellationToken.None));

        Assert.Contains(configPath, exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.IsType<ArgumentException>(exception.InnerException);
    }

    [Theory]
    [InlineData("Archive/*")]
    [InlineData("Archive/?")]
    [InlineData("Archive/<generated>")]
    [InlineData("Archive/colon:name")]
    [InlineData("Archive/quote\"name")]
    [InlineData("Archive/pipe|name")]
    [InlineData("CON")]
    [InlineData("con.txt")]
    [InlineData("NUL.data")]
    [InlineData("Folder/COM1.log")]
    [InlineData("Folder/LPT9")]
    [InlineData("Folder/Trailing.")]
    [InlineData("Folder/Trailing ")]
    public async Task LoadAsync_WhenExcludedPathContainsInvalidWindowsSegment_FailsClosed(string excludedPath)
    {
        var libraryRoot = Path.Combine(tempRoot, "Library");
        Directory.CreateDirectory(Path.Combine(libraryRoot, ".mygitpuller"));
        var configPath = LibraryConfigStore.GetDefaultConfigPath(libraryRoot);
        var json = JsonSerializer.Serialize(new { excludedPaths = new[] { excludedPath } });
        await File.WriteAllTextAsync(configPath, json, Encoding.UTF8);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new LibraryConfigStore().LoadAsync(libraryRoot, CancellationToken.None));

        Assert.Contains(configPath, exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.IsType<ArgumentException>(exception.InnerException);
    }

    [Fact]
    public async Task LoadAsync_WhenExcludedPathIsRooted_FailsClosed()
    {
        var libraryRoot = Path.Combine(tempRoot, "Library");
        Directory.CreateDirectory(Path.Combine(libraryRoot, ".mygitpuller"));
        var configPath = LibraryConfigStore.GetDefaultConfigPath(libraryRoot);
        var rootedPath = Path.Combine(tempRoot, "Outside");
        var json = JsonSerializer.Serialize(new { excludedPaths = new[] { rootedPath } });
        await File.WriteAllTextAsync(configPath, json, Encoding.UTF8);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new LibraryConfigStore().LoadAsync(libraryRoot, CancellationToken.None));

        Assert.Contains(configPath, exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.IsType<ArgumentException>(exception.InnerException);
    }

    [Fact]
    public async Task LoadAsync_IgnoresUnknownJsonFields()
    {
        var libraryRoot = Path.Combine(tempRoot, "Library");
        Directory.CreateDirectory(Path.Combine(libraryRoot, ".mygitpuller"));

        var configPath = LibraryConfigStore.GetDefaultConfigPath(libraryRoot);
        var json = """
            {
              "libraryRoot": "LIBRARY_ROOT",
              "categories": ["Plugins"],
              "repositories": [
                {
                  "name": "RepoA",
                  "path": "REPO_PATH",
                  "category": "Plugins",
                  "remoteUrl": "https://example.invalid/repo-a.git",
                  "futureField": "ignored"
                }
              ],
              "defaultOptions": {
                "maxDegreeOfParallelism": 2,
                "mysteryFlag": true
              },
              "uiState": {
                "selectedCategory": "Plugins"
              }
            }
            """
            .Replace("LIBRARY_ROOT", libraryRoot.Replace("\\", "\\\\"))
            .Replace("REPO_PATH", Path.Combine(libraryRoot, "Plugins", "RepoA").Replace("\\", "\\\\"));

        await File.WriteAllTextAsync(configPath, json, Encoding.UTF8);

        var store = new LibraryConfigStore();
        var config = await store.LoadAsync(libraryRoot, CancellationToken.None);

        Assert.Equal(Path.GetFullPath(libraryRoot), config.LibraryRoot);
        Assert.Equal(["Plugins"], config.Categories);
        Assert.Equal(2, config.DefaultOptions.MaxDegreeOfParallelism);
        Assert.Single(config.Repositories);
    }

    [Fact]
    public async Task LoadAsync_WhenConfigJsonIsMalformed_ThrowsInvalidOperationExceptionWithConfigPath()
    {
        var libraryRoot = Path.Combine(tempRoot, "Library");
        Directory.CreateDirectory(Path.Combine(libraryRoot, ".mygitpuller"));

        var configPath = LibraryConfigStore.GetDefaultConfigPath(libraryRoot);
        await File.WriteAllTextAsync(configPath, "{ \"categories\": [", Encoding.UTF8);

        var store = new LibraryConfigStore();
        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => store.LoadAsync(libraryRoot, CancellationToken.None));

        Assert.Contains(configPath, exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.IsType<System.Text.Json.JsonException>(exception.InnerException);
    }

    [Fact]
    public async Task LoadAsync_IgnoresNullRepositoryEntriesWhilePreservingValidEntries()
    {
        var libraryRoot = Path.Combine(tempRoot, "Library");
        Directory.CreateDirectory(Path.Combine(libraryRoot, ".mygitpuller"));

        var configPath = LibraryConfigStore.GetDefaultConfigPath(libraryRoot);
        var json = """
            {
              "libraryRoot": "LIBRARY_ROOT",
              "repositories": [
                null,
                {
                  "name": "RepoA",
                  "path": "REPO_PATH",
                  "category": "Plugins",
                  "remoteUrl": "https://example.invalid/repo-a.git"
                }
              ],
              "removedRepositories": [
                null,
                {
                  "name": "RepoB",
                  "originalPath": "ORIGINAL_PATH",
                  "removedPath": "REMOVED_PATH",
                  "category": "Archive",
                  "remoteUrl": "https://example.invalid/repo-b.git",
                  "removedAt": "2026-05-28T01:02:03+09:00"
                }
              ]
            }
            """
            .Replace("LIBRARY_ROOT", libraryRoot.Replace("\\", "\\\\"))
            .Replace("REPO_PATH", Path.Combine(libraryRoot, "Plugins", "RepoA").Replace("\\", "\\\\"))
            .Replace("ORIGINAL_PATH", Path.Combine(libraryRoot, "Archive", "RepoB").Replace("\\", "\\\\"))
            .Replace("REMOVED_PATH", Path.Combine(libraryRoot, ".mygitpuller", "removed", "Archive", "RepoB").Replace("\\", "\\\\"));

        await File.WriteAllTextAsync(configPath, json, Encoding.UTF8);

        var store = new LibraryConfigStore();
        var config = await store.LoadAsync(libraryRoot, CancellationToken.None);

        var repository = Assert.Single(config.Repositories);
        Assert.Equal("RepoA", repository.Name);
        var removed = Assert.Single(config.RemovedRepositories);
        Assert.Equal("RepoB", removed.Name);
    }

    [Fact]
    public void GetDefaultConfigPath_ReturnsLibraryScopedConfigLocation()
    {
        var libraryRoot = Path.Combine(tempRoot, "Library");

        var configPath = LibraryConfigStore.GetDefaultConfigPath(libraryRoot);

        Assert.Equal(
            Path.Combine(Path.GetFullPath(libraryRoot), ".mygitpuller", "config.json"),
            configPath);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
        catch
        {
        }
    }

    private static string[] ReadRollbackExcludedPaths(string libraryRoot)
    {
        using var document = JsonDocument.Parse(File.ReadAllText(
            RollbackExclusionManifestStore.GetManifestPath(libraryRoot),
            Encoding.UTF8));
        return document.RootElement
            .GetProperty("excludedPaths")
            .EnumerateArray()
            .Select(element => element.GetString()!)
            .ToArray();
    }
}
