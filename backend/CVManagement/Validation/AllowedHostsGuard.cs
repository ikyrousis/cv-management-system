namespace CVManagement.Validation;

/// The host names the API answers to. ASP.NET Core reads the setting itself and answers 400 to any other
/// Host header, but without a value it quietly lets every host through, and an entry with a scheme or a
/// port never matches anything. Startup refuses both.
public static class AllowedHostsGuard
{
    public const string SettingName = "AllowedHosts";

    public static void Check(string? setting)
    {
        // Split as ASP.NET Core does, without trimming, so that what passes here is what it compares.
        var entries = string.IsNullOrWhiteSpace(setting) ? [] : setting.Split(';', StringSplitOptions.RemoveEmptyEntries);

        if (entries.Length == 0)
        {
            throw new InvalidOperationException(
                "No allowed host names configured. Set 'AllowedHosts' to the host names the frontend is reached by, " +
                "for example with the AllowedHosts environment variable; without it the API would answer to any Host header.");
        }

        if (!entries.All(IsHostName))
        {
            throw new InvalidOperationException(
                "Every entry in 'AllowedHosts' must be a host name, such as 'cv.example.com' or '*.example.com', with no " +
                "scheme, port or spaces, separated by ';'. A bare '*' is refused, because it would let any Host header through.");
        }
    }

    private static bool IsHostName(string entry)
    {
        // ASP.NET Core reads these two as "any host", like the bare '*'.
        if (entry is "0.0.0.0" or "[::]")
        {
            return false;
        }

        return entry.StartsWith("*.", StringComparison.Ordinal)
            ? Uri.CheckHostName(entry[2..]) == UriHostNameType.Dns
            : Uri.CheckHostName(entry) is UriHostNameType.Dns or UriHostNameType.IPv4
                // A Host header carries an IPv6 address in brackets.
                || (entry.StartsWith('[') && Uri.CheckHostName(entry) == UriHostNameType.IPv6);
    }
}
