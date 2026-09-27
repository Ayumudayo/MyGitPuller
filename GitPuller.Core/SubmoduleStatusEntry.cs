namespace GitPuller;

internal readonly record struct SubmoduleStatusEntry(
    char Prefix,
    string Sha,
    string Path)
{
    public bool IsUninitialized => Prefix == '-';

    public static bool TryParse(string line, out SubmoduleStatusEntry entry)
    {
        entry = default;
        if (string.IsNullOrEmpty(line) || !IsStatusPrefix(line[0]))
        {
            return false;
        }

        var shaEnd = line.IndexOf(' ', 1);
        if (shaEnd <= 1)
        {
            return false;
        }

        var sha = line[1..shaEnd];
        if ((sha.Length != 40 && sha.Length != 64) || sha.Any(character => !Uri.IsHexDigit(character)))
        {
            return false;
        }

        var pathAndDescription = line[(shaEnd + 1)..];
        if (pathAndDescription.Length == 0)
        {
            return false;
        }

        var path = pathAndDescription;
        if (pathAndDescription.EndsWith(')'))
        {
            var descriptionStart = pathAndDescription.LastIndexOf(" (", StringComparison.Ordinal);
            if (descriptionStart > 0)
            {
                path = pathAndDescription[..descriptionStart];
            }
        }

        if (path.Length == 0)
        {
            return false;
        }

        entry = new SubmoduleStatusEntry(line[0], sha, path);
        return true;
    }

    private static bool IsStatusPrefix(char prefix)
    {
        return prefix is ' ' or '-' or '+' or 'U';
    }
}
