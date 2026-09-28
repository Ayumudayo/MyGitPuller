using System.Text.RegularExpressions;

namespace GitPuller;

internal enum GitRetryCause
{
    PermanentActionRequired,
    Lock,
    TransientTransport,
    Unknown
}

internal readonly record struct GitRetryAssessment(
    GitRetryCause Cause,
    bool SshRewriteEligible);

/// <summary>
/// Classifies precise low-level Git transport evidence for retry control.
/// This policy is intentionally independent from the broader user-facing failure classifier.
/// </summary>
internal static class GitRetryPolicy
{
    public static GitRetryAssessment Assess(string? evidence, bool timedOut)
    {
        var text = evidence ?? string.Empty;
        var sshRewriteEligible = IsSshRewriteEligible(text);

        if (IsPermanentActionRequired(text))
        {
            return new GitRetryAssessment(GitRetryCause.PermanentActionRequired, sshRewriteEligible);
        }

        if (IsLockFailure(text))
        {
            return new GitRetryAssessment(GitRetryCause.Lock, sshRewriteEligible);
        }

        if (timedOut || IsTransientTransportFailure(text))
        {
            return new GitRetryAssessment(GitRetryCause.TransientTransport, sshRewriteEligible);
        }

        return new GitRetryAssessment(GitRetryCause.Unknown, sshRewriteEligible);
    }

    private static bool IsPermanentActionRequired(string text)
    {
        return IsRepositoryNotFound(text)
            || IsAuthenticationFailure(text)
            || IsInvalidConfigurationOrRefspec(text)
            || IsTlsCertificateFailure(text)
            || IsPermanentHttpStatus(text);
    }

    private static bool IsRepositoryNotFound(string text)
    {
        return Contains(text, "repository not found")
            || Contains(text, "project you were looking for could not be found")
            || Regex.IsMatch(
                text,
                @"fatal:\s*repository\s+['\""].+?['\""]\s+not found",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }

    private static bool IsAuthenticationFailure(string text)
    {
        return Contains(text, "authentication failed")
            || Contains(text, "invalid username or password")
            || Contains(text, "could not read username")
            || Contains(text, "permission denied (publickey")
            || Contains(text, "host key verification failed")
            || Contains(text, "no matching host key type found");
    }

    private static bool IsInvalidConfigurationOrRefspec(string text)
    {
        return Contains(text, "invalid refspec")
            || Contains(text, "bad config line")
            || Contains(text, "bad configuration option")
            || Contains(text, "invalid key:")
            || Contains(text, "no such remote")
            || Contains(text, "does not appear to be a git repository")
            || Contains(text, "couldn't find remote ref")
            || Contains(text, "remote ref does not exist");
    }

    private static bool IsTlsCertificateFailure(string text)
    {
        return Contains(text, "ssl certificate problem")
            || Contains(text, "server certificate verification failed")
            || Contains(text, "certificate verify failed")
            || Contains(text, "sec_e_untrusted_root")
            || Contains(text, "unable to get local issuer certificate")
            || Contains(text, "self-signed certificate")
            || Contains(text, "certificate has expired");
    }

    private static bool IsPermanentHttpStatus(string text)
    {
        return Regex.IsMatch(
            text,
            @"(?:returned\s+error:\s*|http(?:/\d(?:\.\d)?)?\s+)(?:401|403|404)\b",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }

    private static bool IsLockFailure(string text)
    {
        return Contains(text, "cannot lock ref")
            || Contains(text, "another git process seems to be running")
            || IsFetchRefAlreadyExistsFailure(text)
            || (Contains(text, ".lock")
                && (Contains(text, "file exists")
                    || Contains(text, "unable to create")
                    || Contains(text, "cannot lock")
                    || Contains(text, "could not lock")));
    }

    private static bool IsFetchRefAlreadyExistsFailure(string text)
    {
        // Git emits this fetch-specific diagnostic when an existing ref lock prevents an update.
        // Keep the match narrow so unrelated reference namespace conflicts remain unknown.
        return Regex.IsMatch(
            text,
            @"^[ \t]*error:[ \t]+fetching ref refs/[^\s]+[ \t]+failed:[ \t]+reference already exists[ \t]*\r?$",
            RegexOptions.IgnoreCase | RegexOptions.Multiline | RegexOptions.CultureInvariant);
    }

    private static bool IsTransientTransportFailure(string text)
    {
        return Contains(text, "connection was reset")
            || Contains(text, "connection reset by peer")
            || Contains(text, "recv failure")
            || Contains(text, "failed to receive")
            || Contains(text, "early eof")
            || Contains(text, "unexpected disconnect")
            || Contains(text, "remote end hung up")
            || Contains(text, "connection timed out")
            || Contains(text, "operation timed out")
            || Contains(text, "timeout (")
            || Contains(text, "failed to connect")
            || Contains(text, "connection refused")
            || Contains(text, "could not resolve host")
            || Contains(text, "temporary failure in name resolution")
            || Contains(text, "network is unreachable")
            || Contains(text, "tls connection was non-properly terminated")
            || Contains(text, "gnutls recv error")
            || Contains(text, "ssl connect error")
            || Contains(text, "too many requests")
            || IsTransientHttpStatus(text);
    }

    private static bool IsTransientHttpStatus(string text)
    {
        return Regex.IsMatch(
                   text,
                   @"(?:returned\s+error:\s*|http(?:/\d(?:\.\d)?)?\s+)(?:429|5\d\d)\b",
                   RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)
            || Regex.IsMatch(
                text,
                @"\b5\d\d\s+(?:internal\s+server\s+error|bad\s+gateway|service\s+unavailable|gateway\s+timeout)\b",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }

    private static bool IsSshRewriteEligible(string text)
    {
        return Contains(text, "host key verification failed")
            || Contains(text, "permission denied (publickey")
            || Contains(text, "no matching host key type found");
    }

    private static bool Contains(string text, string value)
    {
        return text.IndexOf(value, StringComparison.OrdinalIgnoreCase) >= 0;
    }
}
