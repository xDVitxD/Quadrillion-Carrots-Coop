using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace QuadrillionCarrotsCoop;

internal readonly record struct RoomInvite(string Address, int Port, string Code)
{
    private const string Prefix = "qccoop://";

    public static bool TryParse(string? text, out RoomInvite invite)
    {
        invite = default;
        var input = text.AsSpan().Trim();
        if (input.Length > 340 || !input.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase))
            return false;

        var remainder = input[Prefix.Length..];
        var separator = remainder.IndexOf('/');
        if (separator <= 0)
            return false;

        var endpoint = remainder[..separator];
        var portSeparator = endpoint.LastIndexOf(':');
        if (portSeparator <= 0 || !int.TryParse(endpoint[(portSeparator + 1)..], NumberStyles.None,
            CultureInfo.InvariantCulture, out var port))
            return false;

        var host = endpoint[..portSeparator];
        if (host.Contains(':') && !(host[0] == '[' && host[^1] == ']'))
            return false;

        return TryCreate(host.ToString(), port, remainder[(separator + 1)..].ToString(), out invite);
    }

    public static bool TryCreateFromEndpoint(string addressOrEndpoint, int defaultPort, string code, out RoomInvite invite)
    {
        var input = addressOrEndpoint.Trim();
        var port = defaultPort;
        if (input.StartsWith('['))
        {
            var close = input.IndexOf(']');
            if (close > 1 && close + 2 <= input.Length && input[close + 1] == ':' &&
                int.TryParse(input[(close + 2)..], NumberStyles.None, CultureInfo.InvariantCulture, out var parsed))
            {
                input = input[1..close];
                port = parsed;
            }
        }
        else
        {
            var firstColon = input.IndexOf(':');
            var lastColon = input.LastIndexOf(':');
            if (firstColon > 0 && firstColon == lastColon &&
                int.TryParse(input[(lastColon + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out var parsed))
            {
                input = input[..lastColon];
                port = parsed;
            }
        }
        return TryCreate(input, port, code, out invite);
    }

    public static bool TryCreate(string address, int port, string code, out RoomInvite invite)
    {
        invite = default;
        var host = address.Trim();
        if (host.Length is 0 or > 253 || port is < 1 or > 65535 || code.Length != 64 ||
            code.Any(character => character is not (>= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '-' or '_')))
            return false;

        if (IPAddress.TryParse(host, out var ip))
            host = ip.ToString();
        else if (Uri.CheckHostName(host) != UriHostNameType.Dns)
            return false;

        invite = new RoomInvite(host, port, code);
        return true;
    }

    public override string ToString()
    {
        var host = Address.Contains(':') ? $"[{Address}]" : Address;
        return FormattableString.Invariant($"{Prefix}{host}:{Port}/{Code}");
    }

    public static string SuggestAddress(bool loopbackOnly)
    {
        if (loopbackOnly)
            return IPAddress.Loopback.ToString();

        try
        {
            return NetworkInterface.GetAllNetworkInterfaces()
                .Where(adapter => adapter.OperationalStatus == OperationalStatus.Up && adapter.NetworkInterfaceType != NetworkInterfaceType.Loopback)
                .Select(adapter => adapter.GetIPProperties())
                .OrderByDescending(properties => properties.GatewayAddresses.Any(gateway => gateway.Address.AddressFamily == AddressFamily.InterNetwork))
                .SelectMany(properties => properties.UnicastAddresses)
                .Select(entry => entry.Address)
                .FirstOrDefault(ip => ip.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(ip))?.ToString() ?? "";
        }
        catch (NetworkInformationException)
        {
            return "";
        }
    }
}
