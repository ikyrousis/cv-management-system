namespace CVManagement.Services;

/// The proxy(ies) whose X-Forwarded-* headers the API may believe. Entries are IPs or CIDR
/// networks, listed in configuration; a forwarded header arriving from anywhere else is
/// ignored outright, so an arbitrary sender cannot forge a client address. Empty or blank
/// entries are dropped, and with no entries configured nothing is ever trusted.
public sealed class TrustedProxyOptions
{
    public const string SectionName = "TrustedProxy";

    public string[] Proxies { get; set; } = [];
}
