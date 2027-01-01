namespace CVManagement.Validation;

/// The front-end origins the Origin check accepts. The CORS policy is gone - the app and the API share
/// one origin through the proxy - but its setting stays as this allow-list, and a typo in it would
/// silently lock the real frontend out of every guarded route. Entries can arrive blank or malformed
/// through the environment, so Parse, the only way to build one, drops blanks, trims the rest and
/// refuses the whole list unless every survivor is a bare absolute http or https origin.
public sealed class AllowedOrigins
{
    public const string SectionName = "Cors:AllowedOrigins";

    private AllowedOrigins(IEnumerable<string> origins)
        => Origins = origins.ToHashSet(StringComparer.OrdinalIgnoreCase);

    /// Matched whole, ignoring case; never by prefix.
    public IReadOnlySet<string> Origins { get; }

    public static AllowedOrigins Parse(IEnumerable<string?> entries)
    {
        var origins = entries
            .Where(entry => !string.IsNullOrWhiteSpace(entry))
            .Select(entry => entry!.Trim())
            .ToArray();

        if (!origins.All(IsHttpOrigin))
        {
            throw new InvalidOperationException(
                "Every entry in 'Cors:AllowedOrigins' must be an absolute http or https origin, such as " +
                "'https://cv.example.com', with no path or trailing slash.");
        }

        if (origins.Length == 0)
        {
            throw new InvalidOperationException(
                "No allowed frontend origins configured. Set 'Cors:AllowedOrigins' to the frontend URLs, for example with the " +
                "Cors__AllowedOrigins__0 environment variable; without it the Origin check would refuse every route it protects.");
        }

        return new AllowedOrigins(origins);
    }

    private static bool IsHttpOrigin(string origin) =>
        Uri.TryCreate(origin, UriKind.Absolute, out var parsed) &&
        (parsed.Scheme == Uri.UriSchemeHttp || parsed.Scheme == Uri.UriSchemeHttps) &&
        string.Equals(origin, parsed.GetLeftPart(UriPartial.Authority), StringComparison.OrdinalIgnoreCase);
}
