namespace GitPuller_WinUI.Services;

internal sealed class FileSystemRepositoryInventoryWatcherFactory : IRepositoryInventoryWatcherFactory
{
    public static FileSystemRepositoryInventoryWatcherFactory Instance { get; } = new();

    private FileSystemRepositoryInventoryWatcherFactory()
    {
    }

    public IRepositoryInventoryWatcher? TryCreate(
        string libraryRoot,
        Action<RepositoryWatcherChange> onChanged)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(libraryRoot);
        ArgumentNullException.ThrowIfNull(onChanged);

        try
        {
            if (!Directory.Exists(libraryRoot))
            {
                return null;
            }

            return new FileSystemRepositoryInventoryWatcher(libraryRoot, onChanged);
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}

internal sealed class FileSystemRepositoryInventoryWatcher : IRepositoryInventoryWatcher
{
    private readonly FileSystemWatcher watcher;
    private readonly Action<RepositoryWatcherChange> onChanged;
    private bool disposed;

    public FileSystemRepositoryInventoryWatcher(
        string libraryRoot,
        Action<RepositoryWatcherChange> onChanged)
    {
        this.onChanged = onChanged;
        watcher = new FileSystemWatcher(libraryRoot)
        {
            IncludeSubdirectories = true,
            NotifyFilter = NotifyFilters.DirectoryName
                | NotifyFilters.FileName
                | NotifyFilters.LastWrite
                | NotifyFilters.CreationTime,
            EnableRaisingEvents = false
        };
        watcher.Changed += OnChanged;
        watcher.Created += OnCreated;
        watcher.Deleted += OnDeleted;
        watcher.Renamed += OnRenamed;
        watcher.Error += OnError;
    }

    public void Start()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        watcher.EnableRaisingEvents = true;
    }

    public void Dispose()
    {
        if (disposed)
        {
            return;
        }

        watcher.EnableRaisingEvents = false;
        watcher.Changed -= OnChanged;
        watcher.Created -= OnCreated;
        watcher.Deleted -= OnDeleted;
        watcher.Renamed -= OnRenamed;
        watcher.Error -= OnError;
        watcher.Dispose();
        disposed = true;
    }

    private void OnChanged(object sender, FileSystemEventArgs args)
    {
        Publish(RepositoryWatcherChangeKind.Changed, args.FullPath);
    }

    private void OnCreated(object sender, FileSystemEventArgs args)
    {
        Publish(RepositoryWatcherChangeKind.Created, args.FullPath);
    }

    private void OnDeleted(object sender, FileSystemEventArgs args)
    {
        onChanged(new RepositoryWatcherChange(
            RepositoryWatcherChangeKind.Deleted,
            args.FullPath,
            IsDirectory: true));
    }

    private void OnRenamed(object sender, RenamedEventArgs args)
    {
        onChanged(new RepositoryWatcherChange(
            RepositoryWatcherChangeKind.Renamed,
            args.FullPath,
            args.OldFullPath,
            Directory.Exists(args.FullPath)));
    }

    private void OnError(object sender, ErrorEventArgs args)
    {
        onChanged(new RepositoryWatcherChange(RepositoryWatcherChangeKind.Error, Path: null));
    }

    private void Publish(RepositoryWatcherChangeKind kind, string path)
    {
        onChanged(new RepositoryWatcherChange(kind, path, IsDirectory: Directory.Exists(path)));
    }
}
