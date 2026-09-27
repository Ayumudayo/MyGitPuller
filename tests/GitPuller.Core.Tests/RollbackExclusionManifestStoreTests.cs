using System.Diagnostics;
using System.Text;
using System.Text.Json;
using GitPuller;

namespace GitPuller.Core.Tests;

public sealed class RollbackExclusionManifestStoreTests : IDisposable
{
    private readonly string tempRoot = Path.Combine(
        Path.GetTempPath(),
        "MyGitPuller.RollbackManifest.Tests",
        Guid.NewGuid().ToString("N"));

    public RollbackExclusionManifestStoreTests()
    {
        Directory.CreateDirectory(tempRoot);
    }

    [Fact]
    public void PreserveCurrentExclusions_CreatesNormalizedDeterministicManifest()
    {
        var libraryRoot = CreateLibraryRoot();
        var store = new RollbackExclusionManifestStore();

        store.PreserveCurrentExclusions(
            libraryRoot,
            ["Generated\\Cache\\", "Tools/../Archive"]);

        using var document = JsonDocument.Parse(File.ReadAllText(
            RollbackExclusionManifestStore.GetManifestPath(libraryRoot),
            Encoding.UTF8));
        Assert.Equal(1, document.RootElement.GetProperty("schemaVersion").GetInt32());
        Assert.Equal(
            ["Archive", "Generated/Cache"],
            document.RootElement
                .GetProperty("excludedPaths")
                .EnumerateArray()
                .Select(element => element.GetString()!)
                .ToArray());
    }

    [Fact]
    public void PreserveCurrentExclusions_UnionsExistingAndCurrentPathsWithoutDroppingHistory()
    {
        var libraryRoot = CreateLibraryRoot();
        var store = new RollbackExclusionManifestStore();
        store.PreserveCurrentExclusions(libraryRoot, ["Archive", "Legacy"]);

        store.PreserveCurrentExclusions(libraryRoot, ["archive", "Generated"]);

        Assert.Equal(
            ["Archive", "Generated", "Legacy"],
            ReadExcludedPaths(libraryRoot));
    }

    [Fact]
    public async Task PreserveCurrentExclusionsAsync_WhenManyCallsOverlap_PreservesEveryPath()
    {
        const int callCount = 64;
        var libraryRoot = CreateLibraryRoot();
        new RollbackExclusionManifestStore().PreserveCurrentExclusions(
            libraryRoot,
            ["Seed"]);
        var start = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = Enumerable.Range(0, callCount)
            .Select(index => PreserveAfterStartAsync(index))
            .ToArray();

        start.SetResult();
        await Task.WhenAll(calls).WaitAsync(TimeSpan.FromSeconds(30));

        var expected = Enumerable.Range(0, callCount)
            .Select(index => $"Concurrent-{index:D3}")
            .Append("Seed")
            .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        Assert.Equal(expected, ReadExcludedPaths(libraryRoot));
        var manifestDirectory = Path.GetDirectoryName(
            RollbackExclusionManifestStore.GetManifestPath(libraryRoot))!;
        Assert.Empty(Directory.EnumerateFiles(
            manifestDirectory,
            $".{RollbackExclusionManifestStore.FileName}.*.tmp"));

        async Task PreserveAfterStartAsync(int index)
        {
            await start.Task;
            await new RollbackExclusionManifestStore().PreserveCurrentExclusionsAsync(
                libraryRoot,
                [$"Concurrent-{index:D3}"],
                CancellationToken.None);
        }
    }

    [Fact]
    public async Task PreserveCurrentExclusionsAsync_DirectAndJunctionRoots_PreserveEveryPath()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        const int callCount = 64;
        var libraryRoot = CreateLibraryRoot();
        var aliasPath = Path.Combine(
            tempRoot,
            Guid.NewGuid().ToString("N"),
            "LibraryAlias");
        Directory.CreateDirectory(Path.GetDirectoryName(aliasPath)!);
        CreateJunction(aliasPath, libraryRoot);
        try
        {
            Assert.NotEqual(
                RollbackExclusionManifestStore.GetCoordinationMutexName(libraryRoot),
                RollbackExclusionManifestStore.GetCoordinationMutexName(aliasPath));
            new RollbackExclusionManifestStore().PreserveCurrentExclusions(
                libraryRoot,
                ["Seed"]);
            var start = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var calls = Enumerable.Range(0, callCount)
                .Select(index => PreserveAfterStartAsync(index))
                .ToArray();

            start.SetResult();
            await Task.WhenAll(calls).WaitAsync(TimeSpan.FromSeconds(30));

            var expected = Enumerable.Range(0, callCount)
                .Select(index => $"Alias-{index:D3}")
                .Append("Seed")
                .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
                .ToArray();
            Assert.Equal(expected, ReadExcludedPaths(libraryRoot));
            Assert.True(File.Exists(RollbackExclusionManifestStore.GetLockPath(libraryRoot)));
            Assert.True(File.Exists(RollbackExclusionManifestStore.GetLockPath(aliasPath)));

            async Task PreserveAfterStartAsync(int index)
            {
                await start.Task;
                var root = index % 2 == 0 ? libraryRoot : aliasPath;
                await new RollbackExclusionManifestStore().PreserveCurrentExclusionsAsync(
                    root,
                    [$"Alias-{index:D3}"],
                    CancellationToken.None);
            }
        }
        finally
        {
            try
            {
                if (Directory.Exists(aliasPath))
                {
                    Directory.Delete(aliasPath);
                }
            }
            catch
            {
            }
        }
    }

    [Fact]
    public async Task PreserveCurrentExclusionsAsync_WhenFileLockIsHeld_CancellationDoesNotLeakOrMutate()
    {
        var libraryRoot = CreateLibraryRoot();
        var store = new RollbackExclusionManifestStore();
        store.PreserveCurrentExclusions(libraryRoot, ["Seed"]);
        var manifestPath = RollbackExclusionManifestStore.GetManifestPath(libraryRoot);
        var lockPath = RollbackExclusionManifestStore.GetLockPath(libraryRoot);
        var before = File.ReadAllBytes(manifestPath);
        using var cancellation = new CancellationTokenSource();
        Task preserve;
        using (var heldLock = new FileStream(
                   lockPath,
                   FileMode.Open,
                   FileAccess.ReadWrite,
                   FileShare.None))
        {
            preserve = store.PreserveCurrentExclusionsAsync(
                libraryRoot,
                ["MustNotBeWritten"],
                cancellation.Token);
            await Task.Delay(100);
            Assert.False(preserve.IsCompleted);
            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => preserve.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Equal(before, File.ReadAllBytes(manifestPath));
        }

        await store.PreserveCurrentExclusionsAsync(
            libraryRoot,
            ["AfterCancellation"],
            CancellationToken.None);
        Assert.Equal(
            ["AfterCancellation", "Seed"],
            ReadExcludedPaths(libraryRoot));
        Assert.True(File.Exists(lockPath));
        Assert.Empty(Directory.EnumerateFiles(
            Path.GetDirectoryName(manifestPath)!,
            $".{RollbackExclusionManifestStore.FileName}.*.tmp"));
    }

    [Fact]
    public void GetCoordinationMutexName_EquivalentRootSpellingsShareOneMutex()
    {
        var libraryRoot = CreateLibraryRoot();
        var expected = RollbackExclusionManifestStore.GetCoordinationMutexName(libraryRoot);

        Assert.Equal(
            expected,
            RollbackExclusionManifestStore.GetCoordinationMutexName(
                libraryRoot + Path.DirectorySeparatorChar));
        Assert.Equal(
            expected,
            RollbackExclusionManifestStore.GetCoordinationMutexName(
                libraryRoot + Path.DirectorySeparatorChar + Path.DirectorySeparatorChar));
        Assert.Equal(
            expected,
            RollbackExclusionManifestStore.GetCoordinationMutexName(
                Path.Combine(libraryRoot, ".")));
        if (OperatingSystem.IsWindows())
        {
            Assert.Equal(
                expected,
                RollbackExclusionManifestStore.GetCoordinationMutexName(
                    libraryRoot.ToUpperInvariant()));
        }
    }

    [Fact]
    public async Task PreserveCurrentExclusionsAsync_WhenMutexIsHeld_CancellationStopsWithoutMutation()
    {
        var libraryRoot = CreateLibraryRoot();
        var store = new RollbackExclusionManifestStore();
        store.PreserveCurrentExclusions(libraryRoot, ["Seed"]);
        var before = File.ReadAllBytes(
            RollbackExclusionManifestStore.GetManifestPath(libraryRoot));
        using var holderReady = new ManualResetEventSlim();
        using var releaseHolder = new ManualResetEventSlim();
        Exception? holderFailure = null;
        var holder = new Thread(() =>
        {
            try
            {
                using var mutex = new Mutex(
                    initiallyOwned: false,
                    RollbackExclusionManifestStore.GetCoordinationMutexName(libraryRoot));
                mutex.WaitOne();
                try
                {
                    holderReady.Set();
                    releaseHolder.Wait();
                }
                finally
                {
                    mutex.ReleaseMutex();
                }
            }
            catch (Exception ex)
            {
                holderFailure = ex;
                holderReady.Set();
            }
        })
        {
            IsBackground = true
        };
        holder.Start();

        Assert.True(holderReady.Wait(TimeSpan.FromSeconds(5)));
        Assert.Null(holderFailure);
        try
        {
            using var cancellation = new CancellationTokenSource();
            var preserve = store.PreserveCurrentExclusionsAsync(
                libraryRoot,
                ["MustNotBeWritten"],
                cancellation.Token);

            await Task.Delay(100);
            Assert.False(preserve.IsCompleted);
            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => preserve.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Equal(
                before,
                File.ReadAllBytes(RollbackExclusionManifestStore.GetManifestPath(libraryRoot)));
        }
        finally
        {
            releaseHolder.Set();
            holder.Join(TimeSpan.FromSeconds(5));
        }

        Assert.True(holder.Join(TimeSpan.FromSeconds(5)));
        Assert.Null(holderFailure);
    }

    [Fact]
    public void PreserveCurrentExclusions_WhenMutexWasAbandoned_RecoversAndReleasesOwnership()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var libraryRoot = CreateLibraryRoot();
        Mutex? abandonedMutex = null;
        using var holderReady = new ManualResetEventSlim();
        var holder = new Thread(() =>
        {
            abandonedMutex = new Mutex(
                initiallyOwned: false,
                RollbackExclusionManifestStore.GetCoordinationMutexName(libraryRoot));
            abandonedMutex.WaitOne();
            holderReady.Set();
        })
        {
            IsBackground = true
        };
        holder.Start();

        Assert.True(holderReady.Wait(TimeSpan.FromSeconds(5)));
        Assert.True(holder.Join(TimeSpan.FromSeconds(5)));
        try
        {
            new RollbackExclusionManifestStore().PreserveCurrentExclusions(
                libraryRoot,
                ["Recovered"]);
        }
        finally
        {
            abandonedMutex?.Dispose();
        }

        Assert.Equal(["Recovered"], ReadExcludedPaths(libraryRoot));
        using var verificationMutex = new Mutex(
            initiallyOwned: false,
            RollbackExclusionManifestStore.GetCoordinationMutexName(libraryRoot));
        Assert.True(verificationMutex.WaitOne(TimeSpan.FromSeconds(1)));
        verificationMutex.ReleaseMutex();
    }

    [Fact]
    public void PreserveCurrentExclusions_WhenCurrentPathsAreEmpty_DoesNotDeleteOrRewriteManifest()
    {
        var libraryRoot = CreateLibraryRoot();
        var store = new RollbackExclusionManifestStore();
        store.PreserveCurrentExclusions(libraryRoot, ["Archive"]);
        var manifestPath = RollbackExclusionManifestStore.GetManifestPath(libraryRoot);
        var before = File.ReadAllBytes(manifestPath);

        store.PreserveCurrentExclusions(libraryRoot, []);

        Assert.True(File.Exists(manifestPath));
        Assert.Equal(before, File.ReadAllBytes(manifestPath));
    }

    [Theory]
    [InlineData("{not-json")]
    [InlineData("{\"schemaVersion\":2,\"excludedPaths\":[\"Archive\"]}")]
    [InlineData("{\"schemaVersion\":1,\"excludedPaths\":[]}")]
    [InlineData("{\"schemaVersion\":1,\"excludedPaths\":[\"Tools/../Archive\"]}")]
    [InlineData("{\"schemaVersion\":1,\"excludedPaths\":[\"Zulu\",\"Alpha\"]}")]
    public void PreserveCurrentExclusions_WhenExistingManifestIsMalformed_FailsClosedAndKeepsEvidence(
        string malformed)
    {
        var libraryRoot = CreateLibraryRoot();
        var manifestPath = RollbackExclusionManifestStore.GetManifestPath(libraryRoot);
        Directory.CreateDirectory(Path.GetDirectoryName(manifestPath)!);
        File.WriteAllText(manifestPath, malformed, Encoding.UTF8);

        var exception = Assert.Throws<InvalidOperationException>(() =>
            new RollbackExclusionManifestStore().PreserveCurrentExclusions(
                libraryRoot,
                ["Current"]));

        Assert.Contains(manifestPath, exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(malformed, File.ReadAllText(manifestPath, Encoding.UTF8));
    }

    [Fact]
    public void PreserveCurrentExclusions_WhenExistingManifestIsUnreadable_FailsClosed()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var libraryRoot = CreateLibraryRoot();
        var store = new RollbackExclusionManifestStore();
        store.PreserveCurrentExclusions(libraryRoot, ["Archive"]);
        var manifestPath = RollbackExclusionManifestStore.GetManifestPath(libraryRoot);
        using var manifestLock = new FileStream(
            manifestPath,
            FileMode.Open,
            FileAccess.ReadWrite,
            FileShare.None);

        var exception = Assert.Throws<InvalidOperationException>(() =>
            store.PreserveCurrentExclusions(libraryRoot, ["Current"]));

        Assert.Contains(manifestPath, exception.Message, StringComparison.OrdinalIgnoreCase);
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

    private string CreateLibraryRoot()
    {
        var libraryRoot = Path.Combine(tempRoot, Guid.NewGuid().ToString("N"), "Library");
        Directory.CreateDirectory(libraryRoot);
        return libraryRoot;
    }

    private static void CreateJunction(string junctionPath, string targetPath)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        startInfo.ArgumentList.Add("/d");
        startInfo.ArgumentList.Add("/c");
        startInfo.ArgumentList.Add("mklink");
        startInfo.ArgumentList.Add("/J");
        startInfo.ArgumentList.Add(junctionPath);
        startInfo.ArgumentList.Add(targetPath);

        using var process = Process.Start(startInfo)
                            ?? throw new InvalidOperationException("Could not start junction helper.");
        if (!process.WaitForExit(milliseconds: 5000))
        {
            process.Kill(entireProcessTree: true);
            throw new TimeoutException("Timed out while creating the test junction.");
        }

        var output = process.StandardOutput.ReadToEnd();
        var error = process.StandardError.ReadToEnd();
        Assert.True(
            process.ExitCode == 0,
            $"Could not create test junction. stdout={output} stderr={error}");
    }

    private static string[] ReadExcludedPaths(string libraryRoot)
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
