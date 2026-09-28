namespace GitPuller;

internal sealed class RetainedProcessGitLockDeletionLease : IGitLockDeletionLease
{
    private IGitLockDeletionLease? fileLease;
    private IReadOnlyList<IDisposable>? processIdentityLeases;

    public RetainedProcessGitLockDeletionLease(
        IGitLockDeletionLease fileLease,
        IReadOnlyList<IDisposable> processIdentityLeases)
    {
        this.fileLease = fileLease ?? throw new ArgumentNullException(nameof(fileLease));
        this.processIdentityLeases = processIdentityLeases ?? throw new ArgumentNullException(nameof(processIdentityLeases));
    }

    public bool TryGetSnapshot(out GitLockFileSnapshot? snapshot, out string? failureReason)
    {
        var lease = fileLease;
        if (lease == null)
        {
            snapshot = null;
            failureReason = "The retained process and file deletion lease has been disposed.";
            return false;
        }

        return lease.TryGetSnapshot(out snapshot, out failureReason);
    }

    public bool TryDelete(string lockPath, out string? failureReason)
    {
        var lease = fileLease;
        if (lease == null)
        {
            failureReason = "The retained process and file deletion lease has been disposed.";
            return false;
        }

        return lease.TryDelete(lockPath, out failureReason);
    }

    public void Dispose()
    {
        try
        {
            Interlocked.Exchange(ref fileLease, null)?.Dispose();
        }
        finally
        {
            var leases = Interlocked.Exchange(ref processIdentityLeases, null);
            if (leases != null)
            {
                foreach (var processIdentityLease in leases)
                {
                    try
                    {
                        processIdentityLease.Dispose();
                    }
                    catch
                    {
                    }
                }
            }
        }
    }
}
