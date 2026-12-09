using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace QuadrillionCarrotsCoop;

internal sealed class NatMapper : IDisposable
{
    private const int LeaseSeconds = 3600;
    private const int RenewIntervalMs = 25 * 60 * 1000;
    private static readonly Regex TunnelEndpointPattern = new(@"tcp://([a-zA-Z0-9.-]+):(\d+)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly string[] UpnpServices =
    {
        "urn:schemas-upnp-org:service:WANIPConnection:2",
        "urn:schemas-upnp-org:service:WANIPConnection:1",
        "urn:schemas-upnp-org:service:WANPPPConnection:1"
    };

    private readonly CancellationTokenSource stopped = new();
    private readonly int port;
    private readonly HttpClient http = new() { Timeout = TimeSpan.FromSeconds(4) };
    private string? controlUrl;
    private string? serviceType;
    private IPAddress? pmpGateway;
    private string? localIp;
    private string? externalAddress;
    private string status = "NAT: checking UPnP / NAT-PMP...";
    private Process? tunnelProcess;
    private int tunnelStarted;
    private int tunnelActive;
    private int disposed;

    private NatMapper(int port) => this.port = port;

    public string? ExternalAddress => Volatile.Read(ref externalAddress);
    public string Status => Volatile.Read(ref status);
    public bool IsTunnelActive => Volatile.Read(ref tunnelActive) != 0;

    public static NatMapper Start(int port)
    {
        var mapper = new NatMapper(port);
        _ = mapper.RunAsync();
        return mapper;
    }

    public void RequestTunnel()
    {
        if (Volatile.Read(ref disposed) != 0 || Interlocked.Exchange(ref tunnelStarted, 1) != 0)
            return;
        _ = StartTunnelAsync(stopped.Token);
    }

    private async Task RunAsync()
    {
        try
        {
            var (local, gateway) = FindPrimaryInterface();
            if (local == null)
            {
                SetStatus("NAT: no active IPv4 network found.");
                return;
            }
            localIp = local.ToString();

            var mapped = await TryUpnpAsync(local, stopped.Token).ConfigureAwait(false);
            if (!mapped && gateway != null)
                mapped = await TryNatPmpAsync(gateway, stopped.Token).ConfigureAwait(false);

            if (!mapped || string.IsNullOrEmpty(ExternalAddress))
            {
                // Router UPnP/NAT-PMP failed or ISP uses CGNAT — automatically start reverse TCP tunnel.
                if (Interlocked.Exchange(ref tunnelStarted, 1) == 0)
                    await StartTunnelAsync(stopped.Token).ConfigureAwait(false);
                return;
            }

            CoopPlugin.Logger.LogInfo(Status);
            while (!stopped.IsCancellationRequested)
            {
                await Task.Delay(RenewIntervalMs, stopped.Token).ConfigureAwait(false);
                if (IsTunnelActive)
                    return;
                if (controlUrl != null && serviceType != null)
                    await UpnpAddMappingAsync(controlUrl, serviceType, localIp, port, LeaseSeconds, stopped.Token).ConfigureAwait(false);
                else if (pmpGateway != null)
                    await NatPmpMapAsync(pmpGateway, port, LeaseSeconds, stopped.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception error)
        {
            CoopPlugin.Logger.LogWarning($"NAT mapper: {error.Message}");
            if (Interlocked.Exchange(ref tunnelStarted, 1) == 0 && !stopped.IsCancellationRequested)
                await StartTunnelAsync(stopped.Token).ConfigureAwait(false);
        }
    }

    private async Task StartTunnelAsync(CancellationToken token)
    {
        var sshPath = FindSshExecutable();
        if (sshPath == null)
        {
            SetStatus("NAT: UPnP unavailable and ssh.exe not found. Forward TCP " + port + " or use VPN.");
            CoopPlugin.Logger.LogWarning(Status);
            return;
        }

        var customHost = Environment.GetEnvironmentVariable("QC_COOP_SSH_HOST")?.Trim();
        var isCustom = !string.IsNullOrEmpty(customHost);
        SetStatus(isCustom
            ? $"NAT: connecting SSH tunnel to {customHost}..."
            : "NAT: starting automatic Internet tunnel (no port forwarding needed)...");
        CoopPlugin.Logger.LogInfo(Status);

        try
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = sshPath,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };

            if (isCustom)
            {
                foreach (var arg in new[]
                {
                    "-N",
                    "-o", "ExitOnForwardFailure=yes",
                    "-o", "StrictHostKeyChecking=no",
                    "-o", "ServerAliveInterval=30",
                    "-R", $"0.0.0.0:{port}:127.0.0.1:{port}",
                    customHost!
                })
                    startInfo.ArgumentList.Add(arg);
            }
            else
            {
                foreach (var arg in new[]
                {
                    "-p", "443",
                    "-o", "StrictHostKeyChecking=no",
                    "-o", "UserKnownHostsFile=NUL",
                    "-o", "ServerAliveInterval=30",
                    $"-R0:127.0.0.1:{port}",
                    "tcp@a.pinggy.io"
                })
                    startInfo.ArgumentList.Add(arg);
            }

            var process = Process.Start(startInfo);
            if (process == null)
            {
                SetStatus("NAT: could not start ssh.exe for Internet tunnel.");
                return;
            }
            tunnelProcess = process;
            if (Volatile.Read(ref disposed) != 0)
            {
                KillProcess(process);
                return;
            }

            if (isCustom)
            {
                await Task.Delay(2000, token).ConfigureAwait(false);
                if (!process.HasExited)
                {
                    var hostPart = customHost!.Contains('@') ? customHost[(customHost.LastIndexOf('@') + 1)..] : customHost;
                    var endpoint = $"{hostPart}:{port}";
                    Volatile.Write(ref externalAddress, endpoint);
                    Volatile.Write(ref tunnelActive, 1);
                    SetStatus($"NAT: SSH tunnel active ({endpoint}).");
                    CoopPlugin.Logger.LogInfo(Status);
                    return;
                }
                SetStatus("NAT: custom SSH tunnel exited. Check QC_COOP_SSH_HOST.");
                return;
            }

            var foundEndpoint = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            void HandleLine(string? line)
            {
                if (string.IsNullOrEmpty(line))
                    return;
                var match = TunnelEndpointPattern.Match(line);
                if (match.Success)
                    foundEndpoint.TrySetResult($"{match.Groups[1].Value}:{match.Groups[2].Value}");
            }

            process.OutputDataReceived += (_, args) => HandleLine(args.Data);
            process.ErrorDataReceived += (_, args) => HandleLine(args.Data);
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(12_000);
            var completed = await Task.WhenAny(foundEndpoint.Task, Task.Delay(Timeout.Infinite, timeout.Token)).ConfigureAwait(false);
            if (completed == foundEndpoint.Task && !process.HasExited)
            {
                var endpoint = await foundEndpoint.Task.ConfigureAwait(false);
                Volatile.Write(ref externalAddress, endpoint);
                Volatile.Write(ref tunnelActive, 1);
                SetStatus($"NAT: Internet tunnel active ({endpoint}). Copy invite link now.");
                CoopPlugin.Logger.LogInfo(Status);
            }
            else
            {
                KillProcess(process);
                tunnelProcess = null;
                Volatile.Write(ref tunnelStarted, 0);
                SetStatus("NAT: Internet tunnel failed to connect. Check firewall or use VPN (Radmin/ZeroTier).");
                CoopPlugin.Logger.LogWarning(Status);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception error)
        {
            Volatile.Write(ref tunnelStarted, 0);
            SetStatus($"NAT: Internet tunnel error ({error.Message}).");
            CoopPlugin.Logger.LogWarning($"NAT tunnel: {error.Message}");
        }
    }

    private static string? FindSshExecutable()
    {
        var systemSsh = Path.Combine(Environment.SystemDirectory, "OpenSSH", "ssh.exe");
        if (File.Exists(systemSsh))
            return systemSsh;
        var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                var candidate = Path.Combine(dir.Trim(), "ssh.exe");
                if (File.Exists(candidate))
                    return candidate;
            }
            catch
            {
            }
        }
        return null;
    }

    private static void KillProcess(Process? process)
    {
        if (process == null)
            return;
        try
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
        catch
        {
        }
        finally
        {
            try { process.Dispose(); } catch { }
        }
    }

    private async Task<bool> TryUpnpAsync(IPAddress local, CancellationToken token)
    {
        var locations = await DiscoverUpnpLocationsAsync(local, token).ConfigureAwait(false);
        foreach (var location in locations)
        {
            if (token.IsCancellationRequested)
                return false;
            var endpoint = await FindControlEndpointAsync(location, token).ConfigureAwait(false);
            if (endpoint is not var (url, service))
                continue;
            if (!await UpnpAddMappingAsync(url, service, local.ToString(), port, LeaseSeconds, token).ConfigureAwait(false))
                continue;

            controlUrl = url;
            serviceType = service;
            var ip = await UpnpGetExternalIpAsync(url, service, token).ConfigureAwait(false);
            PublishResult("UPnP", ip);
            return true;
        }
        return false;
    }

    private static async Task<List<Uri>> DiscoverUpnpLocationsAsync(IPAddress local, CancellationToken token)
    {
        var results = new List<Uri>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using var udp = new UdpClient(new IPEndPoint(local, 0));
        udp.Client.ReceiveTimeout = 1200;
        var multicast = new IPEndPoint(IPAddress.Parse("239.255.255.250"), 1900);

        foreach (var target in new[]
        {
            "urn:schemas-upnp-org:device:InternetGatewayDevice:1",
            "urn:schemas-upnp-org:device:InternetGatewayDevice:2",
            "urn:schemas-upnp-org:service:WANIPConnection:1"
        })
        {
            var payload = Encoding.ASCII.GetBytes(
                $"M-SEARCH * HTTP/1.1\r\nHOST: 239.255.255.250:1900\r\nMAN: \"ssdp:discover\"\r\nMX: 2\r\nST: {target}\r\n\r\n");
            try
            {
                await udp.SendAsync(payload, payload.Length, multicast).ConfigureAwait(false);
            }
            catch (SocketException)
            {
                break;
            }
        }

        using var window = CancellationTokenSource.CreateLinkedTokenSource(token);
        window.CancelAfter(2200);
        while (!window.IsCancellationRequested)
        {
            try
            {
                var received = await udp.ReceiveAsync(window.Token).ConfigureAwait(false);
                var text = Encoding.ASCII.GetString(received.Buffer);
                foreach (var line in text.Split('\n'))
                {
                    if (!line.StartsWith("LOCATION:", StringComparison.OrdinalIgnoreCase))
                        continue;
                    var raw = line["LOCATION:".Length..].Trim();
                    if (seen.Add(raw) && Uri.TryCreate(raw, UriKind.Absolute, out var uri) &&
                        uri.Scheme is "http" or "https")
                        results.Add(uri);
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (SocketException)
            {
                break;
            }
        }
        return results;
    }

    private async Task<(string ControlUrl, string ServiceType)?> FindControlEndpointAsync(Uri descriptionUri, CancellationToken token)
    {
        try
        {
            var xml = await http.GetStringAsync(descriptionUri, token).ConfigureAwait(false);
            var doc = XDocument.Parse(xml);
            foreach (var wanted in UpnpServices)
            {
                foreach (var service in doc.Descendants().Where(el => el.Name.LocalName == "service"))
                {
                    var type = service.Elements().FirstOrDefault(el => el.Name.LocalName == "serviceType")?.Value?.Trim();
                    var control = service.Elements().FirstOrDefault(el => el.Name.LocalName == "controlURL")?.Value?.Trim();
                    if (!string.Equals(type, wanted, StringComparison.OrdinalIgnoreCase) || string.IsNullOrEmpty(control))
                        continue;
                    var resolved = new Uri(descriptionUri, control).ToString();
                    return (resolved, type!);
                }
            }
        }
        catch
        {
        }
        return null;
    }

    private async Task<bool> UpnpAddMappingAsync(string url, string service, string clientIp, int tcpPort, int lease, CancellationToken token)
    {
        var body =
            "<?xml version=\"1.0\"?>" +
            "<s:Envelope xmlns:s=\"http://schemas.xmlsoap.org/soap/envelope/\" s:encodingStyle=\"http://schemas.xmlsoap.org/soap/encoding/\">" +
            "<s:Body>" +
            $"<u:AddPortMapping xmlns:u=\"{service}\">" +
            "<NewRemoteHost></NewRemoteHost>" +
            $"<NewExternalPort>{tcpPort}</NewExternalPort>" +
            "<NewProtocol>TCP</NewProtocol>" +
            $"<NewInternalPort>{tcpPort}</NewInternalPort>" +
            $"<NewInternalClient>{clientIp}</NewInternalClient>" +
            "<NewEnabled>1</NewEnabled>" +
            "<NewPortMappingDescription>Quadrillion Carrots Coop</NewPortMappingDescription>" +
            $"<NewLeaseDuration>{lease}</NewLeaseDuration>" +
            "</u:AddPortMapping>" +
            "</s:Body></s:Envelope>";
        if (await SendSoapAsync(url, service, "AddPortMapping", body, token).ConfigureAwait(false) != null)
            return true;
        if (lease > 0)
            return await UpnpAddMappingAsync(url, service, clientIp, tcpPort, 0, token).ConfigureAwait(false);
        return false;
    }

    private async Task UpnpDeleteMappingAsync(string url, string service, int tcpPort, CancellationToken token)
    {
        var body =
            "<?xml version=\"1.0\"?>" +
            "<s:Envelope xmlns:s=\"http://schemas.xmlsoap.org/soap/envelope/\" s:encodingStyle=\"http://schemas.xmlsoap.org/soap/encoding/\">" +
            "<s:Body>" +
            $"<u:DeletePortMapping xmlns:u=\"{service}\">" +
            "<NewRemoteHost></NewRemoteHost>" +
            $"<NewExternalPort>{tcpPort}</NewExternalPort>" +
            "<NewProtocol>TCP</NewProtocol>" +
            "</u:DeletePortMapping>" +
            "</s:Body></s:Envelope>";
        await SendSoapAsync(url, service, "DeletePortMapping", body, token).ConfigureAwait(false);
    }

    private async Task<IPAddress?> UpnpGetExternalIpAsync(string url, string service, CancellationToken token)
    {
        var body =
            "<?xml version=\"1.0\"?>" +
            "<s:Envelope xmlns:s=\"http://schemas.xmlsoap.org/soap/envelope/\" s:encodingStyle=\"http://schemas.xmlsoap.org/soap/encoding/\">" +
            "<s:Body>" +
            $"<u:GetExternalIPAddress xmlns:u=\"{service}\"/>" +
            "</s:Body></s:Envelope>";
        var response = await SendSoapAsync(url, service, "GetExternalIPAddress", body, token).ConfigureAwait(false);
        if (response == null)
            return null;
        try
        {
            var doc = XDocument.Parse(response);
            var raw = doc.Descendants().FirstOrDefault(el => el.Name.LocalName == "NewExternalIPAddress")?.Value?.Trim();
            return IPAddress.TryParse(raw, out var ip) ? ip : null;
        }
        catch
        {
            return null;
        }
    }

    private async Task<string?> SendSoapAsync(string url, string service, string action, string body, CancellationToken token)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = new StringContent(body, Encoding.UTF8, "text/xml")
            };
            request.Headers.Add("SOAPAction", $"\"{service}#{action}\"");
            using var response = await http.SendAsync(request, token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                return null;
            return await response.Content.ReadAsStringAsync(token).ConfigureAwait(false);
        }
        catch
        {
            return null;
        }
    }

    private async Task<bool> TryNatPmpAsync(IPAddress gateway, CancellationToken token)
    {
        if (!await NatPmpMapAsync(gateway, port, LeaseSeconds, token).ConfigureAwait(false))
            return false;
        pmpGateway = gateway;
        var ip = await NatPmpGetExternalIpAsync(gateway, token).ConfigureAwait(false);
        PublishResult("NAT-PMP", ip);
        return true;
    }

    private static async Task<bool> NatPmpMapAsync(IPAddress gateway, int tcpPort, int lifetime, CancellationToken token)
    {
        try
        {
            using var udp = new UdpClient();
            var endpoint = new IPEndPoint(gateway, 5351);
            var req = new byte[12];
            req[0] = 0; // NAT-PMP v0
            req[1] = 2; // Map TCP
            BinaryPrimitives.WriteUInt16BigEndian(req.AsSpan(4), (ushort)tcpPort);
            BinaryPrimitives.WriteUInt16BigEndian(req.AsSpan(6), (ushort)tcpPort);
            BinaryPrimitives.WriteUInt32BigEndian(req.AsSpan(8), (uint)lifetime);
            await udp.SendAsync(req, req.Length, endpoint).ConfigureAwait(false);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(1500);
            var reply = await udp.ReceiveAsync(timeout.Token).ConfigureAwait(false);
            return reply.Buffer.Length >= 16 && reply.Buffer[1] == 130 &&
                BinaryPrimitives.ReadUInt16BigEndian(reply.Buffer.AsSpan(2)) == 0;
        }
        catch
        {
            return false;
        }
    }

    private static async Task<IPAddress?> NatPmpGetExternalIpAsync(IPAddress gateway, CancellationToken token)
    {
        try
        {
            using var udp = new UdpClient();
            var endpoint = new IPEndPoint(gateway, 5351);
            var req = new byte[] { 0, 0 };
            await udp.SendAsync(req, req.Length, endpoint).ConfigureAwait(false);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(1500);
            var reply = await udp.ReceiveAsync(timeout.Token).ConfigureAwait(false);
            if (reply.Buffer.Length >= 12 && reply.Buffer[1] == 128 &&
                BinaryPrimitives.ReadUInt16BigEndian(reply.Buffer.AsSpan(2)) == 0)
                return new IPAddress(reply.Buffer.AsSpan(8, 4));
        }
        catch
        {
        }
        return null;
    }

    private void PublishResult(string method, IPAddress? ip)
    {
        if (ip == null || ip.Equals(IPAddress.Any))
        {
            SetStatus($"NAT: {method} opened TCP {port}, external IP unknown. Starting tunnel...");
            return;
        }
        if (IsPrivateOrCgnat(ip))
        {
            SetStatus($"NAT: ISP uses CGNAT ({ip}). Starting Internet tunnel...");
            return;
        }
        Volatile.Write(ref externalAddress, ip.ToString());
        SetStatus($"NAT: {method} opened TCP {port} ({ip}). Click 'Internet tunnel' if guests time out.");
    }

    private void SetStatus(string message) => Volatile.Write(ref status, message);

    private static bool IsPrivateOrCgnat(IPAddress ip)
    {
        if (ip.AddressFamily != AddressFamily.InterNetwork)
            return false;
        var bytes = ip.GetAddressBytes();
        return bytes[0] is 0 or 10 or 127 ||
            (bytes[0] == 100 && bytes[1] is >= 64 and <= 127) ||
            (bytes[0] == 169 && bytes[1] == 254) ||
            (bytes[0] == 172 && bytes[1] is >= 16 and <= 31) ||
            (bytes[0] == 192 && bytes[1] == 168);
    }

    private static (IPAddress? Local, IPAddress? Gateway) FindPrimaryInterface()
    {
        try
        {
            foreach (var adapter in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (adapter.OperationalStatus != OperationalStatus.Up ||
                    adapter.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                    continue;
                var props = adapter.GetIPProperties();
                var gateway = props.GatewayAddresses
                    .Select(entry => entry.Address)
                    .FirstOrDefault(addr => addr.AddressFamily == AddressFamily.InterNetwork && !addr.Equals(IPAddress.Any));
                if (gateway == null)
                    continue;
                var local = props.UnicastAddresses
                    .Select(entry => entry.Address)
                    .FirstOrDefault(addr => addr.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(addr));
                if (local != null)
                    return (local, gateway);
            }
        }
        catch (NetworkInformationException)
        {
        }
        return (null, null);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
            return;
        stopped.Cancel();
        KillProcess(tunnelProcess);
        tunnelProcess = null;
        var url = controlUrl;
        var service = serviceType;
        var gateway = pmpGateway;
        var mappedPort = port;
        _ = Task.Run(async () =>
        {
            try
            {
                using var cleanupTimeout = new CancellationTokenSource(1500);
                if (url != null && service != null)
                    await UpnpDeleteMappingAsync(url, service, mappedPort, cleanupTimeout.Token).ConfigureAwait(false);
                else if (gateway != null)
                    await NatPmpMapAsync(gateway, mappedPort, 0, cleanupTimeout.Token).ConfigureAwait(false);
            }
            catch
            {
            }
            finally
            {
                http.Dispose();
                stopped.Dispose();
            }
        });
    }
}
