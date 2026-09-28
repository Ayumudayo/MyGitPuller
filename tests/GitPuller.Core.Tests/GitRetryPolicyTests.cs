using GitPuller;

namespace GitPuller.Core.Tests;

public sealed class GitRetryPolicyTests
{
    [Theory]
    [InlineData("remote: Repository not found.")]
    [InlineData("fatal: repository 'https://example.test/owner/missing.git/' not found")]
    [InlineData("remote: The project you were looking for could not be found or you don't have permission to view it.")]
    [InlineData("fatal: Authentication failed for 'https://example.test/owner/repo.git/'")]
    [InlineData("remote: Invalid username or password.")]
    [InlineData("fatal: could not read Username for 'https://example.test': terminal prompts disabled")]
    [InlineData("fatal: invalid refspec 'refs/heads/main:'")]
    [InlineData("fatal: bad config line 4 in file .git/config")]
    [InlineData("fatal: no such remote 'upstream'")]
    [InlineData("fatal: couldn't find remote ref missing")]
    [InlineData("fatal: unable to access 'https://example.test/repo.git/': SSL certificate problem: unable to get local issuer certificate")]
    [InlineData("fatal: server certificate verification failed. CAfile: none CRLfile: none")]
    [InlineData("fatal: unable to access URL: The requested URL returned error: 401")]
    [InlineData("fatal: unable to access URL: The requested URL returned error: 403")]
    [InlineData("fatal: unable to access URL: The requested URL returned error: 404")]
    public void Assess_PrecisePermanentEvidence_RequiresActionWithoutBroadPresentationRules(string evidence)
    {
        var assessment = GitRetryPolicy.Assess(evidence, timedOut: false);

        Assert.Equal(GitRetryCause.PermanentActionRequired, assessment.Cause);
    }

    [Theory]
    [InlineData("fatal: Unable to create 'C:/repo/.git/index.lock': File exists.")]
    [InlineData("fatal: cannot lock ref 'refs/heads/main': is at aaaa but expected bbbb")]
    [InlineData("fatal: another git process seems to be running in this repository")]
    [InlineData("error: could not lock config file .git/config.lock: File exists")]
    [InlineData("error: fetching ref refs/tags/v1.2.3 failed: reference already exists")]
    [InlineData("warning: fetch failed\nerror: fetching ref refs/heads/main failed: reference already exists\n")]
    [InlineData("warning: fetch failed\r\nerror: fetching ref refs/heads/main failed: reference already exists\r\n")]
    public void Assess_PreciseLockEvidence_ReturnsLock(string evidence)
    {
        var assessment = GitRetryPolicy.Assess(evidence, timedOut: false);

        Assert.Equal(GitRetryCause.Lock, assessment.Cause);
        Assert.False(assessment.SshRewriteEligible);
    }

    [Theory]
    [InlineData("fatal: unable to access URL: Recv failure: Connection was reset")]
    [InlineData("error: RPC failed; curl 56 OpenSSL SSL_read: Connection was reset, errno 10054")]
    [InlineData("fetch-pack: unexpected disconnect while reading sideband packet\nfatal: early EOF")]
    [InlineData("fatal: the remote end hung up unexpectedly")]
    [InlineData("fatal: unable to access URL: Failed to connect to example.test port 443: Connection refused")]
    [InlineData("fatal: unable to access URL: Could not resolve host: example.test")]
    [InlineData("fatal: unable to access URL: The requested URL returned error: 429")]
    [InlineData("remote: Too Many Requests")]
    [InlineData("fatal: unable to access URL: The requested URL returned error: 500")]
    [InlineData("fatal: unable to access URL: The requested URL returned error: 502")]
    [InlineData("remote: 503 Service Unavailable")]
    [InlineData("remote: HTTP 599")]
    public void Assess_PreciseTransientTransportEvidence_ReturnsTransient(string evidence)
    {
        var assessment = GitRetryPolicy.Assess(evidence, timedOut: false);

        Assert.Equal(GitRetryCause.TransientTransport, assessment.Cause);
        Assert.False(assessment.SshRewriteEligible);
    }

    [Fact]
    public void Assess_ExplicitTimeoutWithoutText_ReturnsTransient()
    {
        var assessment = GitRetryPolicy.Assess(string.Empty, timedOut: true);

        Assert.Equal(GitRetryCause.TransientTransport, assessment.Cause);
    }

    [Theory]
    [InlineData("Host key verification failed.")]
    [InlineData("git@example.test: Permission denied (publickey).")]
    [InlineData("Unable to negotiate with example.test: no matching host key type found")]
    public void Assess_PreciseSshFailures_ArePermanentButIndependentlyRewriteEligible(string evidence)
    {
        var assessment = GitRetryPolicy.Assess(evidence, timedOut: false);

        Assert.Equal(GitRetryCause.PermanentActionRequired, assessment.Cause);
        Assert.True(assessment.SshRewriteEligible);
    }

    [Theory]
    [InlineData("")]
    [InlineData("fatal: bad object deadbeef")]
    [InlineData("helper executable not found while resolving optional tool")]
    [InlineData("fatal: Could not read from remote repository.")]
    [InlineData("fatal: Not a valid object name refs/remotes/origin/missing")]
    [InlineData("fatal: reference already exists")]
    [InlineData("error: update ref refs/heads/main failed: reference already exists")]
    public void Assess_AmbiguousOrBroadPresentationEvidence_RemainsUnknown(string evidence)
    {
        var assessment = GitRetryPolicy.Assess(evidence, timedOut: false);

        Assert.Equal(GitRetryCause.Unknown, assessment.Cause);
        Assert.False(assessment.SshRewriteEligible);
    }

    [Fact]
    public void Assess_RepositoryNotFoundIsPermanent_ButLocalRefNotFoundIsUnknown()
    {
        var repository = GitRetryPolicy.Assess("remote: Repository not found.", timedOut: false);
        var localRef = GitRetryPolicy.Assess("fatal: Not a valid object name refs/remotes/origin/missing", timedOut: false);

        Assert.Equal(GitRetryCause.PermanentActionRequired, repository.Cause);
        Assert.Equal(GitRetryCause.Unknown, localRef.Cause);
    }

    [Fact]
    public void Assess_AfterSshRewrite_UsesOnlyTheHttpsAttemptEvidenceForNextDecision()
    {
        var ssh = GitRetryPolicy.Assess("git@example.test: Permission denied (publickey).", timedOut: false);
        var https = GitRetryPolicy.Assess("remote: Repository not found.", timedOut: false);

        Assert.True(ssh.SshRewriteEligible);
        Assert.Equal(GitRetryCause.PermanentActionRequired, https.Cause);
        Assert.False(https.SshRewriteEligible);
    }

    [Fact]
    public void Assess_CertificateFailureOutranksConnectionReset()
    {
        const string evidence = "Recv failure: Connection was reset\nfatal: SSL certificate problem: certificate has expired";

        var assessment = GitRetryPolicy.Assess(evidence, timedOut: false);

        Assert.Equal(GitRetryCause.PermanentActionRequired, assessment.Cause);
    }

    [Fact]
    public void Assess_LockOutranksTimeoutAndServerFailure()
    {
        const string evidence = "fatal: Unable to create '.git/index.lock': File exists\nHTTP 503 Service Unavailable";

        var assessment = GitRetryPolicy.Assess(evidence, timedOut: true);

        Assert.Equal(GitRetryCause.Lock, assessment.Cause);
    }

    [Fact]
    public void Assess_PermanentAuthenticationOutranksTimeoutAndRateLimit()
    {
        const string evidence = "fatal: Authentication failed\nThe requested URL returned error: 429";

        var assessment = GitRetryPolicy.Assess(evidence, timedOut: true);

        Assert.Equal(GitRetryCause.PermanentActionRequired, assessment.Cause);
    }
}
