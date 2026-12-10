using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading.Channels;

namespace QuadrillionCarrotsCoop;

internal sealed class SessionTransport : IDisposable
{
    public const int MaxPlayers = 16;
    public const int HostId = 0;
    public const int ResumeWindowMs = 120_000;
    private const int MaxClientFrame = 4096;
    private const int MaxHostFrame = 8 * 1024 * 1024;
    private const int MaxWorldFrame = 4096;
    private const int MaxHandshakes = 4;
    private const int FingerprintLength = 32;
    private const int SecretLength = 16;
    private const int ResumeHelloLength = 16 + sizeof(int);
    private const int MaxResumeLeases = 64;
    private static readonly byte[] Protocol = { (byte)'Q', (byte)'C', (byte)'C', 1 };
    private static readonly byte[] SnapshotProtocol = { (byte)'Q', (byte)'C', (byte)'C', 4 };
    private static readonly byte[] ZoneSnapshotProtocol = { (byte)'Q', (byte)'C', (byte)'C', 5 };
    private static readonly byte[] WorldSnapshotProtocol = { (byte)'Q', (byte)'C', (byte)'C', 6 };
    private static readonly byte[] FarmSnapshotProtocol = { (byte)'Q', (byte)'C', (byte)'C', 7 };
    private static readonly byte[] UpgradeSnapshotProtocol = { (byte)'Q', (byte)'C', (byte)'C', 8 };
    private static readonly byte[] SharedWorldProtocol = { (byte)'Q', (byte)'C', (byte)'C', 9 };
    private static readonly byte[] PersonalWorldProtocol = { (byte)'Q', (byte)'C', (byte)'C', 10 };
    private static readonly byte[] FeedbackProtocol = { (byte)'Q', (byte)'C', (byte)'C', 11 };
    private static readonly byte[] RootHealthProtocol = { (byte)'Q', (byte)'C', (byte)'C', 12 };
    private static readonly byte[] EquipmentProtocol = { (byte)'Q', (byte)'C', (byte)'C', 13 };
    private static readonly byte[] TutorialProtocol = { (byte)'Q', (byte)'C', (byte)'C', 14 };
    private static readonly byte[] LooseDeltaProtocol = { (byte)'Q', (byte)'C', (byte)'C', 15 };
    private static readonly byte[] LooseDeltaAckProtocol = { (byte)'Q', (byte)'C', (byte)'C', 16 };
    private static readonly byte[] WorldExtrasProtocol = { (byte)'Q', (byte)'C', (byte)'C', 17 };
    private static readonly byte[] SocialProtocol = { (byte)'Q', (byte)'C', (byte)'C', 18 };

    private readonly CancellationTokenSource stopped = new();
    private readonly ConcurrentDictionary<int, Peer> peers = new();
    private readonly Dictionary<Guid, (int Id, long Until)> resumeLeases = new();
    private readonly SemaphoreSlim handshakes = new(MaxHandshakes);
    private readonly bool snapshotsOnly;
    private readonly bool zoneSnapshots;
    private readonly bool worldSnapshots;
    private readonly bool farmSnapshots;
    private readonly bool upgradeSnapshots;
    private readonly bool sharedWorld;
    private readonly bool personalWorld;
    private readonly bool feedback;
    private readonly bool rootHealth;
    private readonly bool equipment;
    private readonly bool tutorial;
    private readonly bool looseDelta;
    private readonly bool looseDeltaAck;
    private readonly bool worldExtras;
    private readonly bool social;
    private TcpListener? listener;
    private int guestCount;
    private int nextId;
    private int localId = -1;
    private string? failure;

    public int LocalId => Volatile.Read(ref localId);
    public bool IsHost => listener != null;
    public string? InviteCode { get; private set; }
    public string? Failure => Volatile.Read(ref failure);
    public ICollection<Peer> Peers => peers.Values;

    private SessionTransport(bool snapshotsOnly, bool zoneSnapshots, bool worldSnapshots, bool farmSnapshots, bool upgradeSnapshots,
        bool sharedWorld, bool personalWorld, bool feedback, bool rootHealth, bool equipment, bool tutorial, bool looseDelta,
        bool looseDeltaAck, bool worldExtras, bool social)
    {
        this.snapshotsOnly = snapshotsOnly;
        this.social = snapshotsOnly && social;
        this.worldExtras = snapshotsOnly && (worldExtras || this.social);
        this.looseDeltaAck = snapshotsOnly && (looseDeltaAck || this.worldExtras);
        this.looseDelta = snapshotsOnly && (looseDelta || this.looseDeltaAck);
        this.tutorial = snapshotsOnly && (tutorial || this.looseDelta);
        this.equipment = snapshotsOnly && (equipment || this.tutorial);
        this.rootHealth = snapshotsOnly && (rootHealth || this.equipment);
        this.feedback = snapshotsOnly && (feedback || this.rootHealth);
        this.personalWorld = snapshotsOnly && (personalWorld || this.feedback);
        this.sharedWorld = snapshotsOnly && (sharedWorld || this.personalWorld);
        this.upgradeSnapshots = snapshotsOnly && (upgradeSnapshots || this.sharedWorld);
        this.farmSnapshots = snapshotsOnly && (farmSnapshots || this.upgradeSnapshots);
        this.worldSnapshots = snapshotsOnly && (worldSnapshots || this.farmSnapshots);
        this.zoneSnapshots = snapshotsOnly && (zoneSnapshots || this.worldSnapshots);
    }

    public static SessionTransport Host(int port, bool snapshotsOnly = false, bool loopbackOnly = false,
        bool zoneSnapshots = false, bool worldSnapshots = false, bool farmSnapshots = false, bool upgradeSnapshots = false,
        bool sharedWorld = false, bool personalWorld = false, bool feedback = false, bool rootHealth = false, bool equipment = false,
        bool tutorial = false, bool looseDelta = false, bool looseDeltaAck = false, bool worldExtras = false, bool social = false)
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=Quadrillion Carrots Coop", key,
            HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var generated = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddDays(1));
        // A certificate imported with its private key is usable by Windows Schannel.
        var certificate = new X509Certificate2(generated.Export(X509ContentType.Pfx));
        var secret = RandomNumberGenerator.GetBytes(SecretLength);
        var invite = certificate.GetCertHash(HashAlgorithmName.SHA256).Concat(secret).ToArray();
        var server = new TcpListener(loopbackOnly ? IPAddress.Loopback : IPAddress.IPv6Any, port);
        SslStreamCertificateContext context;
        try
        {
            context = SslStreamCertificateContext.Create(certificate, null, offline: true);
            if (!loopbackOnly)
                server.Server.DualMode = true;
            server.Start(MaxPlayers);
        }
        catch
        {
            certificate.Dispose();
            server.Stop();
            throw;
        }

        var transport = new SessionTransport(snapshotsOnly, zoneSnapshots, worldSnapshots, farmSnapshots, upgradeSnapshots,
            sharedWorld, personalWorld, feedback, rootHealth, equipment, tutorial, looseDelta, looseDeltaAck, worldExtras, social)
        {
            listener = server,
            localId = HostId,
            InviteCode = Convert.ToBase64String(invite).Replace('+', '-').Replace('/', '_')
        };
        _ = transport.ListenAsync(server, certificate, context, secret);
        return transport;
    }

    public static SessionTransport Join(string address, int port, string code, bool snapshotsOnly = false,
        bool zoneSnapshots = false, bool worldSnapshots = false, bool farmSnapshots = false, bool upgradeSnapshots = false,
        Guid playerKey = default, int resumeId = 0, bool personalWorld = false, bool feedback = false, bool rootHealth = false,
        bool equipment = false, bool tutorial = false, bool looseDelta = false, bool looseDeltaAck = false, bool worldExtras = false, bool social = false)
    {
        var invite = Convert.FromBase64String(code.Trim().Replace('-', '+').Replace('_', '/'));
        if (invite.Length != FingerprintLength + SecretLength)
            throw new FormatException("Invalid invite code.");

        var transport = new SessionTransport(snapshotsOnly, zoneSnapshots, worldSnapshots, farmSnapshots, upgradeSnapshots,
            playerKey != Guid.Empty, personalWorld && playerKey != Guid.Empty, feedback && playerKey != Guid.Empty,
            rootHealth && playerKey != Guid.Empty, equipment && playerKey != Guid.Empty, tutorial && playerKey != Guid.Empty,
            looseDelta && playerKey != Guid.Empty, looseDeltaAck && playerKey != Guid.Empty, worldExtras && playerKey != Guid.Empty,
            social && playerKey != Guid.Empty);
        _ = transport.JoinAsync(address.Trim(), port, invite, playerKey, resumeId);
        return transport;
    }

    public bool HasResumeLease(int player)
    {
        lock (resumeLeases)
        {
            var now = Environment.TickCount64;
            return resumeLeases.Values.Any(lease => lease.Id == player && lease.Until > now);
        }
    }

    public void Dispose()
    {
        stopped.Cancel();
        listener?.Stop();
        foreach (var peer in peers.Values)
            peer.Close();
    }

    private async Task ListenAsync(TcpListener server, X509Certificate2 certificate,
        SslStreamCertificateContext context, byte[] secret)
    {
        try
        {
            while (!stopped.IsCancellationRequested)
            {
                var socket = await server.AcceptTcpClientAsync(stopped.Token).ConfigureAwait(false);
                if (!handshakes.Wait(0))
                {
                    socket.Dispose();
                    continue;
                }
                _ = AcceptAsync(socket, context, secret);
            }
        }
        catch (Exception error) when (IsConnectionError(error))
        {
            if (!stopped.IsCancellationRequested)
                Volatile.Write(ref failure, error.Message);
        }
        finally
        {
            // No more handshakes can start after the listener stops.
            for (var index = 0; index < MaxHandshakes; index++)
                await handshakes.WaitAsync().ConfigureAwait(false);
            certificate.Dispose();
        }
    }

    private async Task AcceptAsync(TcpClient socket, SslStreamCertificateContext certificate, byte[] secret)
    {
        using (socket)
        {
            var hasSlot = false;
            var handshaking = true;
            var playerKey = Guid.Empty;
            var leaseId = 0;
            try
            {
                socket.NoDelay = true;
                using var stream = new SslStream(socket.GetStream());
                int id;
                byte version;
                using (var timeout = HandshakeTimeout())
                {
                    await stream.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                    {
                        ServerCertificateContext = certificate,
                        AllowRenegotiation = false,
                        EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13
                    }, timeout.Token).ConfigureAwait(false);

                    var protocol = snapshotsOnly ? SnapshotProtocol : Protocol;
                    var hello = new byte[protocol.Length + SecretLength];
                    await ReadExactlyAsync(stream, hello, timeout.Token).ConfigureAwait(false);
                    version = ReadVersion(hello.AsSpan(0, protocol.Length), protocol);
                    if (version == 0 || !CryptographicOperations.FixedTimeEquals(secret, hello.AsSpan(protocol.Length)))
                    {
                        await WriteIdAsync(stream, -1, timeout.Token).ConfigureAwait(false);
                        return;
                    }

                    var requestedId = 0;
                    if (version >= SharedWorldProtocol[3])
                    {
                        var resume = new byte[ResumeHelloLength];
                        await ReadExactlyAsync(stream, resume, timeout.Token).ConfigureAwait(false);
                        playerKey = new Guid(resume.AsSpan(0, 16));
                        requestedId = BinaryPrimitives.ReadInt32LittleEndian(resume.AsSpan(16));
                        if (playerKey == Guid.Empty || requestedId < 0)
                            throw new IOException("Invalid player identity.");
                    }

                    var count = Interlocked.Increment(ref guestCount);
                    hasSlot = true;
                    if (count >= MaxPlayers)
                    {
                        await WriteIdAsync(stream, -2, timeout.Token).ConfigureAwait(false);
                        return;
                    }
                    id = playerKey == Guid.Empty ? Interlocked.Increment(ref nextId) : ClaimPlayer(playerKey, requestedId);
                    if (id > 0 && playerKey != Guid.Empty)
                        leaseId = id;
                    await WriteIdAsync(stream, id, timeout.Token).ConfigureAwait(false);
                    if (id < 1)
                        return;
                }

                handshakes.Release();
                handshaking = false;
                await RunPeerAsync(id, socket, stream, MaxClientFrame, HostFrameLimit(version), version)
                    .ConfigureAwait(false);
            }
            catch (Exception error) when (IsConnectionError(error))
            {
                // A failed handshake or disconnected guest does not end the host session.
            }
            finally
            {
                if (leaseId != 0)
                {
                    lock (resumeLeases)
                        resumeLeases[playerKey] = (leaseId, Environment.TickCount64 + ResumeWindowMs);
                }
                if (hasSlot)
                    Interlocked.Decrement(ref guestCount);
                if (handshaking)
                    handshakes.Release();
            }
        }
    }

    private int ClaimPlayer(Guid key, int requestedId)
    {
        lock (resumeLeases)
        {
            var now = Environment.TickCount64;
            foreach (var (expiredKey, lease) in resumeLeases)
            {
                if (lease.Until <= now)
                    resumeLeases.Remove(expiredKey);
            }

            if (resumeLeases.TryGetValue(key, out var previous))
            {
                if (previous.Id != requestedId || previous.Until == long.MaxValue)
                    return -3;
                resumeLeases[key] = (previous.Id, long.MaxValue);
                return previous.Id;
            }
            if (requestedId != 0)
                return -3;

            if (resumeLeases.Count >= MaxResumeLeases)
                resumeLeases.Remove(resumeLeases.MinBy(entry => entry.Value.Until).Key);
            var id = Interlocked.Increment(ref nextId);
            resumeLeases.Add(key, (id, long.MaxValue));
            return id;
        }
    }

    private byte ReadVersion(ReadOnlySpan<byte> hello, byte[] protocol)
    {
        if (hello.SequenceEqual(protocol)) return protocol[3];
        if (social && hello.SequenceEqual(SocialProtocol)) return SocialProtocol[3];
        if (worldExtras && hello.SequenceEqual(WorldExtrasProtocol)) return WorldExtrasProtocol[3];
        if (looseDeltaAck && hello.SequenceEqual(LooseDeltaAckProtocol)) return LooseDeltaAckProtocol[3];
        if (looseDelta && hello.SequenceEqual(LooseDeltaProtocol)) return LooseDeltaProtocol[3];
        if (tutorial && hello.SequenceEqual(TutorialProtocol)) return TutorialProtocol[3];
        if (equipment && hello.SequenceEqual(EquipmentProtocol)) return EquipmentProtocol[3];
        if (rootHealth && hello.SequenceEqual(RootHealthProtocol)) return RootHealthProtocol[3];
        if (feedback && hello.SequenceEqual(FeedbackProtocol)) return FeedbackProtocol[3];
        if (personalWorld && hello.SequenceEqual(PersonalWorldProtocol)) return PersonalWorldProtocol[3];
        if (sharedWorld && hello.SequenceEqual(SharedWorldProtocol)) return SharedWorldProtocol[3];
        if (upgradeSnapshots && hello.SequenceEqual(UpgradeSnapshotProtocol)) return UpgradeSnapshotProtocol[3];
        if (farmSnapshots && hello.SequenceEqual(FarmSnapshotProtocol)) return FarmSnapshotProtocol[3];
        if (worldSnapshots && hello.SequenceEqual(WorldSnapshotProtocol)) return WorldSnapshotProtocol[3];
        return zoneSnapshots && hello.SequenceEqual(ZoneSnapshotProtocol) ? ZoneSnapshotProtocol[3] : (byte)0;
    }

    private int HostFrameLimit(byte version)
    {
        if (!snapshotsOnly)
            return MaxHostFrame;
        if (version < SharedWorldProtocol[3])
            return version >= WorldSnapshotProtocol[3] ? MaxWorldFrame : MaxClientFrame;
        return MaxWorldFrame + SharedWorldPacket.MaxProjectionSize + SharedWorldPacket.HostEnvelopeSize +
            (version >= PersonalWorldProtocol[3] ? SharedWorldPacket.MaxTeamSize : 0) +
            (version >= FeedbackProtocol[3] ? SharedWorldPacket.MaxFeedbackSize : 0) +
            (version >= RootHealthProtocol[3] ? SharedWorldPacket.MaxRootHealthSize : 0) +
            (version >= EquipmentProtocol[3] ? MaxPlayers * PresencePacket.AvatarRosterSize : 0) +
            (version >= TutorialProtocol[3] ? SharedWorldPacket.MaxTutorialSize : 0) +
            (version >= LooseDeltaProtocol[3] ? SharedWorldPacket.MaxLooseDeltaSize : 0) +
            (version >= WorldExtrasProtocol[3] ? SharedWorldPacket.MaxWorldExtrasSize : 0) +
            (version >= SocialProtocol[3] ? SharedWorldPacket.MaxSocialHostSize : 0);
    }

    private async Task JoinAsync(string address, int port, byte[] invite, Guid playerKey, int resumeId)
    {
        try
        {
            using var timeout = HandshakeTimeout();
            // Retry older snapshot versions only if the host rejects the handshake before assigning an ID.
            var accepted = social && await TryJoinAsync(address, port, invite, SocialProtocol, timeout.Token, playerKey, resumeId).ConfigureAwait(false);
            if (!accepted && worldExtras)
                accepted = await TryJoinAsync(address, port, invite, WorldExtrasProtocol, timeout.Token, playerKey, resumeId).ConfigureAwait(false);
            if (!accepted && looseDeltaAck)
                accepted = await TryJoinAsync(address, port, invite, LooseDeltaAckProtocol, timeout.Token, playerKey, resumeId).ConfigureAwait(false);
            if (!accepted && looseDelta)
                accepted = await TryJoinAsync(address, port, invite, LooseDeltaProtocol, timeout.Token, playerKey, resumeId).ConfigureAwait(false);
            if (!accepted && tutorial)
                accepted = await TryJoinAsync(address, port, invite, TutorialProtocol, timeout.Token, playerKey, resumeId).ConfigureAwait(false);
            if (!accepted && equipment)
                accepted = await TryJoinAsync(address, port, invite, EquipmentProtocol, timeout.Token, playerKey, resumeId).ConfigureAwait(false);
            if (!accepted && rootHealth)
                accepted = await TryJoinAsync(address, port, invite, RootHealthProtocol, timeout.Token, playerKey, resumeId).ConfigureAwait(false);
            if (!accepted && feedback)
                accepted = await TryJoinAsync(address, port, invite, FeedbackProtocol, timeout.Token, playerKey, resumeId).ConfigureAwait(false);
            if (!accepted && personalWorld)
                accepted = await TryJoinAsync(address, port, invite, PersonalWorldProtocol, timeout.Token, playerKey, resumeId).ConfigureAwait(false);
            if (!accepted && sharedWorld)
                accepted = await TryJoinAsync(address, port, invite, SharedWorldProtocol, timeout.Token, playerKey, resumeId).ConfigureAwait(false);
            if (!accepted && resumeId != 0)
                throw new IOException("The room could not restore this guest.");
            if (!accepted && upgradeSnapshots)
                accepted = await TryJoinAsync(address, port, invite, UpgradeSnapshotProtocol, timeout.Token).ConfigureAwait(false);
            if (!accepted && farmSnapshots)
                accepted = await TryJoinAsync(address, port, invite, FarmSnapshotProtocol, timeout.Token).ConfigureAwait(false);
            if (!accepted && worldSnapshots)
                accepted = await TryJoinAsync(address, port, invite, WorldSnapshotProtocol, timeout.Token).ConfigureAwait(false);
            if (!accepted && zoneSnapshots)
                accepted = await TryJoinAsync(address, port, invite, ZoneSnapshotProtocol, timeout.Token).ConfigureAwait(false);
            if (!accepted)
                await TryJoinAsync(address, port, invite, snapshotsOnly ? SnapshotProtocol : Protocol, timeout.Token).ConfigureAwait(false);
            if (!stopped.IsCancellationRequested)
                Volatile.Write(ref failure, "Disconnected from host.");
        }
        catch (Exception error) when (IsConnectionError(error) || error is ArgumentException)
        {
            if (!stopped.IsCancellationRequested)
            {
                var message = LocalId > HostId ? "Disconnected from host."
                    : error is OperationCanceledException ? "Connection timed out." : error.Message;
                Volatile.Write(ref failure, message);
            }
        }
    }

    private async Task<bool> TryJoinAsync(string address, int port, byte[] invite, byte[] protocol, CancellationToken token,
        Guid playerKey = default, int resumeId = 0)
    {
        using var steamTunnel = SteamRelay.TryParseHost(address, out var hostSteamId)
            ? SteamRelay.OpenClientTunnel(hostSteamId)
            : null;
        using var socket = new TcpClient { NoDelay = true };
        await socket.ConnectAsync(steamTunnel != null ? IPAddress.Loopback.ToString() : address,
            steamTunnel?.LocalPort ?? port, token).ConfigureAwait(false);
        using var stream = new SslStream(socket.GetStream(), false, (_, certificate, _, _) =>
            certificate != null && CryptographicOperations.FixedTimeEquals(
                invite.AsSpan(0, FingerprintLength), certificate.GetCertHash(HashAlgorithmName.SHA256)));
        await stream.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
        {
            TargetHost = "Quadrillion Carrots Coop",
            AllowRenegotiation = false,
            EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13
        }, token).ConfigureAwait(false);

        var identityOffset = protocol.Length + SecretLength;
        var hello = new byte[identityOffset + (playerKey == Guid.Empty ? 0 : ResumeHelloLength)];
        protocol.CopyTo(hello, 0);
        invite.AsSpan(FingerprintLength, SecretLength).CopyTo(hello.AsSpan(protocol.Length));
        if (playerKey != Guid.Empty)
        {
            playerKey.TryWriteBytes(hello.AsSpan(identityOffset, 16));
            BinaryPrimitives.WriteInt32LittleEndian(hello.AsSpan(identityOffset + 16), resumeId);
        }
        await stream.WriteAsync(hello, token).ConfigureAwait(false);
        var reply = new byte[sizeof(int)];
        await ReadExactlyAsync(stream, reply, token).ConfigureAwait(false);
        var id = BinaryPrimitives.ReadInt32LittleEndian(reply);
        var version = protocol[3];
        if (id == -1 && version >= ZoneSnapshotProtocol[3])
            return false;
        if (id == -3 || (resumeId > 0 && id > 0 && id != resumeId))
            throw new IOException("The room could not restore this guest.");
        if (id < 1)
            throw new IOException(id == -2 ? "The room is full." : "Invalid invite code or incompatible mod version.");

        Volatile.Write(ref localId, id);
        await RunPeerAsync(HostId, socket, stream, HostFrameLimit(version), MaxClientFrame, version)
            .ConfigureAwait(false);
        return true;
    }

    private async Task RunPeerAsync(int id, TcpClient socket, SslStream stream, int receiveLimit, int sendLimit, byte version)
    {
        var peer = new Peer(id, socket, sendLimit, snapshotsOnly, version);
        if (!peers.TryAdd(id, peer))
            return;
        try
        {
            using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(stopped.Token);
            var read = peer.ReadAsync(stream, receiveLimit, cancellation.Token);
            var write = peer.WriteAsync(stream, cancellation.Token);
            await Task.WhenAny(read, write).ConfigureAwait(false);
            cancellation.Cancel();
            peer.Close();
            await Task.WhenAll(read, write).ConfigureAwait(false);
        }
        finally
        {
            peer.Close();
            peers.TryRemove(id, out _);
        }
    }

    private CancellationTokenSource HandshakeTimeout()
    {
        var timeout = CancellationTokenSource.CreateLinkedTokenSource(stopped.Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        return timeout;
    }

    private static bool IsConnectionError(Exception error) => error is IOException or SocketException
        or OperationCanceledException or ObjectDisposedException or AuthenticationException;

    private static ValueTask WriteIdAsync(SslStream stream, int id, CancellationToken token)
    {
        var reply = new byte[sizeof(int)];
        BinaryPrimitives.WriteInt32LittleEndian(reply, id);
        return stream.WriteAsync(reply, token);
    }

    private static async ValueTask ReadExactlyAsync(Stream stream, Memory<byte> data, CancellationToken token)
    {
        while (!data.IsEmpty)
        {
            var received = await stream.ReadAsync(data, token).ConfigureAwait(false);
            if (received == 0)
                throw new EndOfStreamException();
            data = data[received..];
        }
    }

    internal sealed class Peer
    {
        private readonly TcpClient socket;
        private readonly int sendLimit;
        private readonly Channel<byte[]> incoming;
        private readonly Channel<byte[]> outgoing;
        private int closed;

        internal Peer(int id, TcpClient socket, int sendLimit, bool snapshotsOnly, byte version)
        {
            Id = id;
            this.version = version;
            this.socket = socket;
            this.sendLimit = sendLimit;
            incoming = CreateQueue(snapshotsOnly);
            outgoing = CreateQueue(snapshotsOnly);
        }

        private readonly byte version;
        public int Id { get; }
        public bool ZoneSnapshots => version >= ZoneSnapshotProtocol[3];
        public bool WorldSnapshots => version >= WorldSnapshotProtocol[3];
        public bool FarmSnapshots => version >= FarmSnapshotProtocol[3];
        public bool UpgradeSnapshots => version >= UpgradeSnapshotProtocol[3];
        public bool SharedWorldSnapshots => version >= SharedWorldProtocol[3];
        public bool PersonalWorldSnapshots => version >= PersonalWorldProtocol[3];
        public bool FeedbackSnapshots => version >= FeedbackProtocol[3];
        public bool RootHealthSnapshots => version >= RootHealthProtocol[3];
        public bool EquipmentSnapshots => version >= EquipmentProtocol[3];
        public bool TutorialSnapshots => version >= TutorialProtocol[3];
        public bool LooseDeltaSnapshots => version >= LooseDeltaProtocol[3];
        public bool LooseDeltaAckSnapshots => version >= LooseDeltaAckProtocol[3];
        public bool WorldExtrasSnapshots => version >= WorldExtrasProtocol[3];
        public bool SocialSnapshots => version >= SocialProtocol[3];
        public bool IsOpen => Volatile.Read(ref closed) == 0;
        public bool TryRead([NotNullWhen(true)] out byte[]? payload) => incoming.Reader.TryRead(out payload);

        // A pose or roster replaces the previous one, including while Unity loads a scene.
        private static Channel<byte[]> CreateQueue(bool snapshotsOnly) => snapshotsOnly
            ? Channel.CreateBounded<byte[]>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropOldest })
            : Channel.CreateBounded<byte[]>(64);

        public void Send(byte[] payload)
        {
            if (payload.Length is 0 || payload.Length > sendLimit)
                throw new ArgumentOutOfRangeException(nameof(payload));
            if (!outgoing.Writer.TryWrite(payload))
                Close();
        }

        public void Close()
        {
            if (Interlocked.Exchange(ref closed, 1) != 0)
                return;
            outgoing.Writer.TryComplete();
            socket.Dispose();
        }

        internal async Task ReadAsync(SslStream stream, int limit, CancellationToken token)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            var header = new byte[sizeof(int)];
            while (!token.IsCancellationRequested)
            {
                deadline.CancelAfter(TimeSpan.FromSeconds(30));
                await ReadExactlyAsync(stream, header, deadline.Token).ConfigureAwait(false);
                var length = BinaryPrimitives.ReadInt32LittleEndian(header);
                if (length <= 0 || length > limit)
                    throw new IOException("Invalid packet length.");
                var payload = new byte[length];
                await ReadExactlyAsync(stream, payload, deadline.Token).ConfigureAwait(false);
                if (!incoming.Writer.TryWrite(payload))
                    throw new IOException("Too many pending packets.");
            }
        }

        internal async Task WriteAsync(SslStream stream, CancellationToken token)
        {
            var header = new byte[sizeof(int)];
            await foreach (var payload in outgoing.Reader.ReadAllAsync(token).ConfigureAwait(false))
            {
                BinaryPrimitives.WriteInt32LittleEndian(header, payload.Length);
                await stream.WriteAsync(header, token).ConfigureAwait(false);
                await stream.WriteAsync(payload, token).ConfigureAwait(false);
            }
        }
    }
}
