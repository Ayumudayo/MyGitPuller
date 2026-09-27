namespace GitPuller_WinUI.Services;

internal enum RepositoryWatcherChangeKind
{
    Changed,
    Created,
    Deleted,
    Renamed,
    Error
}

internal sealed record RepositoryWatcherChange(
    RepositoryWatcherChangeKind Kind,
    string? Path,
    string? OldPath = null,
    bool IsDirectory = false);

internal interface IRepositoryInventoryWatcher : IDisposable
{
    void Start();
}

internal interface IRepositoryInventoryWatcherFactory
{
    IRepositoryInventoryWatcher? TryCreate(
        string libraryRoot,
        Action<RepositoryWatcherChange> onChanged);
}
