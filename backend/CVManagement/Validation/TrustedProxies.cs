using System.Net;
using System.Net.Sockets;

namespace CVManagement.Validation;

/// The proxies whose X-Forwarded-* headers are believed, parsed from TrustedProxy:Proxies. Each entry is
/// an IP address or a CIDR network. Blank entries are dropped; an entry that is neither stops startup,
/// because skipping it would quietly change whom the API trusts.
public sealed class TrustedProxies
{
    private TrustedProxies(IReadOnlyList<IPAddress> addresses, IReadOnlyList<IPNetwork> networks)
    {
        Addresses = addresses;
        Networks = networks;
    }

    public IReadOnlyList<IPAddress> Addresses { get; }

    public IReadOnlyList<IPNetwork> Networks { get; }

    /// False means nobody is trusted, and then the forwarded-headers middleware must not run at all.
    public bool Any => Addresses.Count > 0 || Networks.Count > 0;

    public static TrustedProxies Parse(IEnumerable<string?> entries)
    {
        var addresses = new List<IPAddress>();
        var networks = new List<IPNetwork>();

        foreach (var entry in entries.Where(entry => !string.IsNullOrWhiteSpace(entry)).Select(entry => entry!.Trim()))
        {
            if (IPAddress.TryParse(entry, out var address))
            {
                addresses.Add(address);
                continue;
            }

            var parts = entry.Split('/', 2);
            if (parts.Length == 2 &&
                IPAddress.TryParse(parts[0], out var networkBase) &&
                int.TryParse(parts[1], out var prefixLength) &&
                prefixLength >= 0 &&
                prefixLength <= (networkBase.AddressFamily == AddressFamily.InterNetwork ? 32 : 128))
            {
                networks.Add(new IPNetwork(networkBase, prefixLength));
                continue;
            }

            throw new InvalidOperationException(
                $"Trusted proxy '{entry}' is not a valid IP address or CIDR network. Set 'TrustedProxy:Proxies' " +
                "to entries like '172.28.0.2' or '172.28.0.0/24'; forwarded headers from unlisted sources " +
                "are ignored, and an unparseable entry here is a configuration mistake, not a trust decision.");
        }

        return new TrustedProxies(addresses, networks);
    }
}
