using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Channels;

namespace QuadrillionCarrotsCoop;

// Steam Networking Messages P2P relay tunnel for Spacewar (AppID 480) or native Steam.
// Steamworks flat C API bindings adapted in part from CarrotCoop (MIT).
internal static class SteamRelay
{
    public const uint SpacewarAppId = 480;
    private const string Lib = "steam_api64";
    private const int IdentitySize = 136;
    private const int MsgDataOffset = 0;
    private const int MsgSizeOffset = 8;
    private const int MsgPeerOffset = 16;
    private const int SendReliableAutoRestart = 8 | 32; // k_nSteamNetworkingSend_Reliable | AutoRestartBrokenSession
    private const int ConfigCallbackSessionRequest = 204;
    private const int Channel = 48;
    private const int HeaderSize = 5; // [byte type][uint connId]
    private const int MaxChunkSize = 32 * 1024;

    private const byte FrameOpen = 1;
    private const byte FrameData = 2;
    private const byte FrameClose = 3;

    private static readonly object SteamLock = new();
    private static readonly IntPtr[] ReceiveBuffer = new IntPtr[64];
    private static readonly byte[] RecvIdentityBuffer = new byte[IdentitySize];
    private static readonly byte[] SendIdentityBuffer = new byte[IdentitySize];
    private static readonly byte[] SessionReqIdentityBuffer = new byte[IdentitySize];
    private static byte[] sendFrameBuffer = new byte[HeaderSize + MaxChunkSize];
    private static readonly ConcurrentDictionary<(ulong SteamId, uint ConnId), BridgeConn> Connections = new();
    private static int nextConnId;

    private static bool initAttempted;
    private static bool weCalledInit;
    private static IntPtr userPtr;
    private static IntPtr friendsPtr;
    private static IntPtr utilsPtr;
    private static IntPtr appsPtr;
    private static IntPtr msgsPtr;
    private static IntPtr netUtilsPtr;
    private const int CallbackGameRichPresenceJoinRequested = 337;
    private const int RichPresenceJoinStructSize = 264; // 8-byte CSteamID + 256-byte char[256]
    private static SessionRequestDelegate? pinnedCallback;
    private static CallbackRunDelegate? rpRunDelegate;
    private static CallbackRunCallResultDelegate? rpRunCallResultDelegate;
    private static CallbackSizeDelegate? rpSizeDelegate;
    private static IntPtr rpVtablePtr;
    private static IntPtr rpCallbackPtr;
    private static string? pendingRichPresenceInvite;

    private static int hostTargetPort;
    private static string? activeInviteLink;

    public static bool IsAvailable => msgsPtr != IntPtr.Zero && MySteamId != 0;
    public static ulong MySteamId { get; private set; }
    public static string MyPersonaName { get; private set; } = "";
    public static uint AppId { get; private set; }
    public static (string FriendName, string InviteLink)? ActiveFriendHost { get; private set; }
    private static long nextFriendScan;
    public static bool IsSpacewar => AppId == SpacewarAppId;
    public static bool PreferSteamMode { get; set; }
    public static string? StatusError { get; private set; }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void SessionRequestDelegate(IntPtr pInfo);

    [UnmanagedFunctionPointer(CallingConvention.ThisCall)]
    private delegate void CallbackRunDelegate(IntPtr self, IntPtr pvParam);

    [UnmanagedFunctionPointer(CallingConvention.ThisCall)]
    private delegate void CallbackRunCallResultDelegate(IntPtr self, IntPtr pvParam, [MarshalAs(UnmanagedType.I1)] bool bIOFailure, ulong hSteamAPICall);

    [UnmanagedFunctionPointer(CallingConvention.ThisCall)]
    private delegate int CallbackSizeDelegate(IntPtr self);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    private static extern void SteamAPI_RegisterCallback(IntPtr pCallback, int iCallback);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    private static extern void SteamAPI_UnregisterCallback(IntPtr pCallback);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.I1)]
    private static extern bool SteamAPI_Init();

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    private static extern void SteamAPI_RunCallbacks();

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr SteamAPI_SteamUser_v023();

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr SteamAPI_SteamFriends_v018();

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr SteamAPI_SteamUtils_v010();

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr SteamAPI_SteamApps_v008();

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr SteamAPI_SteamNetworkingMessages_SteamAPI_v002();

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr SteamAPI_SteamNetworkingUtils_SteamAPI_v004();

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    private static extern ulong SteamAPI_ISteamUser_GetSteamID(IntPtr self);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    private static extern uint SteamAPI_ISteamUtils_GetAppID(IntPtr self);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    private static extern int SteamAPI_ISteamApps_GetLaunchCommandLine(IntPtr self, byte[] pszCommandLine, int cubCommandLine);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
    [return: MarshalAs(UnmanagedType.I1)]
    private static extern bool SteamAPI_ISteamFriends_SetRichPresence(IntPtr self, string pchKey, string? pchValue);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    private static extern void SteamAPI_ISteamFriends_ClearRichPresence(IntPtr self);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
    private static extern void SteamAPI_ISteamFriends_ActivateGameOverlayInviteDialogConnectString(IntPtr self, string pchConnectString);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr SteamAPI_ISteamFriends_GetPersonaName(IntPtr self);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    private static extern int SteamAPI_ISteamFriends_GetFriendCount(IntPtr self, int iFriendFlags);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    private static extern ulong SteamAPI_ISteamFriends_GetFriendByIndex(IntPtr self, int iFriend, int iFriendFlags);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr SteamAPI_ISteamFriends_GetFriendPersonaName(IntPtr self, ulong steamIDFriend);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
    private static extern IntPtr SteamAPI_ISteamFriends_GetFriendRichPresence(IntPtr self, ulong steamIDFriend, string pchKey);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    private static extern void SteamAPI_ISteamNetworkingUtils_InitRelayNetworkAccess(IntPtr self);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.I1)]
    private static extern bool SteamAPI_ISteamNetworkingUtils_SetGlobalConfigValuePtr(IntPtr self, int eValue, IntPtr pValue);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    private static extern int SteamAPI_ISteamNetworkingMessages_SendMessageToUser(
        IntPtr self, byte[] identityRemote, IntPtr pubData, uint cubData, int nSendFlags, int nRemoteChannel);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    private static extern int SteamAPI_ISteamNetworkingMessages_ReceiveMessagesOnChannel(
        IntPtr self, int nLocalChannel, IntPtr[] ppOutMessages, int nMaxMessages);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.I1)]
    private static extern bool SteamAPI_ISteamNetworkingMessages_AcceptSessionWithUser(IntPtr self, byte[] identityRemote);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    private static extern void SteamAPI_SteamNetworkingMessage_t_Release(IntPtr pMsg);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    private static extern void SteamAPI_SteamNetworkingIdentity_SetSteamID64(byte[] identity, ulong steamId);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    private static extern ulong SteamAPI_SteamNetworkingIdentity_GetSteamID64(byte[] identity);

    public static bool TryParseHost(string? address, out ulong steamId)
    {
        steamId = 0;
        if (string.IsNullOrWhiteSpace(address))
            return false;
        var span = address.AsSpan().Trim();
        if (!span.StartsWith("steam.", StringComparison.OrdinalIgnoreCase))
            return false;
        return ulong.TryParse(span[6..], out steamId) && steamId >= 76561197960265728UL;
    }

    public static string FormatHostAddress(ulong steamId) => $"steam.{steamId}";

    public static bool EnsureInitialized()
    {
        lock (SteamLock)
        {
            if (IsAvailable)
                return true;
            if (initAttempted)
                return false;
            initAttempted = true;
            try
            {
                userPtr = SteamAPI_SteamUser_v023();
                if (userPtr == IntPtr.Zero)
                {
                    if (!SteamAPI_Init())
                    {
                        StatusError = "Steam is not running (SteamAPI_Init failed).";
                        return false;
                    }
                    weCalledInit = true;
                    userPtr = SteamAPI_SteamUser_v023();
                }

                friendsPtr = SteamAPI_SteamFriends_v018();
                utilsPtr = SteamAPI_SteamUtils_v010();
                appsPtr = SteamAPI_SteamApps_v008();
                msgsPtr = SteamAPI_SteamNetworkingMessages_SteamAPI_v002();
                netUtilsPtr = SteamAPI_SteamNetworkingUtils_SteamAPI_v004();

                if (userPtr == IntPtr.Zero || msgsPtr == IntPtr.Zero)
                {
                    StatusError = "Steam Networking interfaces are unavailable.";
                    msgsPtr = IntPtr.Zero;
                    return false;
                }

                MySteamId = SteamAPI_ISteamUser_GetSteamID(userPtr);
                AppId = utilsPtr != IntPtr.Zero ? SteamAPI_ISteamUtils_GetAppID(utilsPtr) : 0;
                if (friendsPtr != IntPtr.Zero)
                    MyPersonaName = Marshal.PtrToStringUTF8(SteamAPI_ISteamFriends_GetPersonaName(friendsPtr)) ?? "";
                if (MySteamId == 0)
                {
                    StatusError = "Steam account is not logged in.";
                    msgsPtr = IntPtr.Zero;
                    return false;
                }

                if (netUtilsPtr != IntPtr.Zero)
                {
                    pinnedCallback = OnSessionRequest;
                    var cbPtr = Marshal.GetFunctionPointerForDelegate(pinnedCallback);
                    SteamAPI_ISteamNetworkingUtils_SetGlobalConfigValuePtr(netUtilsPtr, ConfigCallbackSessionRequest, cbPtr);
                    SteamAPI_ISteamNetworkingUtils_InitRelayNetworkAccess(netUtilsPtr);
                }

                RegisterRichPresenceJoinCallback();
                StatusError = null;
                CoopPlugin.Logger.LogInfo($"Steam relay ready: AppID={AppId}{(IsSpacewar ? " (Spacewar)" : "")}, SteamID={MySteamId}");
                return true;
            }
            catch (Exception error)
            {
                StatusError = $"Steam relay unavailable: {error.Message}";
                msgsPtr = IntPtr.Zero;
                CoopPlugin.Logger.LogWarning(StatusError);
                return false;
            }
        }
    }

    private static void OnSessionRequest(IntPtr pInfo)
    {
        if (pInfo == IntPtr.Zero || msgsPtr == IntPtr.Zero)
            return;
        try
        {
            Marshal.Copy(pInfo, SessionReqIdentityBuffer, 0, IdentitySize);
            SteamAPI_ISteamNetworkingMessages_AcceptSessionWithUser(msgsPtr, SessionReqIdentityBuffer);
        }
        catch { }
    }

    private static void RegisterRichPresenceJoinCallback()
    {
        if (rpCallbackPtr != IntPtr.Zero)
            return;
        try
        {
            rpRunDelegate = OnRichPresenceJoinRequested;
            rpRunCallResultDelegate = OnRichPresenceJoinCallResult;
            rpSizeDelegate = OnRichPresenceJoinSize;
            // MSVC x64 reverses overloaded virtual methods in the vtable:
            // [0]=Run(void*,bool,uint64), [1]=Run(void*), [2]=GetCallbackSizeBytes()
            rpVtablePtr = Marshal.AllocHGlobal(IntPtr.Size * 3);
            Marshal.WriteIntPtr(rpVtablePtr, 0, Marshal.GetFunctionPointerForDelegate(rpRunCallResultDelegate));
            Marshal.WriteIntPtr(rpVtablePtr, IntPtr.Size, Marshal.GetFunctionPointerForDelegate(rpRunDelegate));
            Marshal.WriteIntPtr(rpVtablePtr, IntPtr.Size * 2, Marshal.GetFunctionPointerForDelegate(rpSizeDelegate));
            // CCallbackBase layout (x64): [0]=vtable(8), [8]=m_nCallbackFlags(1), [9..11]=pad, [12]=m_iCallback(4)
            rpCallbackPtr = Marshal.AllocHGlobal(16);
            Marshal.WriteInt64(rpCallbackPtr, 0, 0);
            Marshal.WriteInt64(rpCallbackPtr, 8, 0);
            Marshal.WriteIntPtr(rpCallbackPtr, 0, rpVtablePtr);
            Marshal.WriteInt32(rpCallbackPtr, 12, CallbackGameRichPresenceJoinRequested);
            SteamAPI_RegisterCallback(rpCallbackPtr, CallbackGameRichPresenceJoinRequested);
        }
        catch (Exception error)
        {
            CoopPlugin.Logger.LogWarning($"Steam Rich Presence callback unavailable: {error.Message}");
        }
    }

    private static void OnRichPresenceJoinRequested(IntPtr self, IntPtr pvParam)
    {
        if (pvParam == IntPtr.Zero)
            return;
        try
        {
            // GameRichPresenceJoinRequested_t: [0..7]=m_steamIDFriend, [8..263]=m_rgchConnect[256]
            var connect = Marshal.PtrToStringUTF8(IntPtr.Add(pvParam, 8)) ?? "";
            if (TryExtractInviteFromText(connect, out var link))
            {
                Volatile.Write(ref pendingRichPresenceInvite, link);
                CoopPlugin.Logger.LogInfo("Received Steam Rich Presence join invite.");
            }
        }
        catch { }
    }

    private static void OnRichPresenceJoinCallResult(IntPtr self, IntPtr pvParam, bool bIOFailure, ulong hSteamAPICall)
    {
        if (!bIOFailure)
            OnRichPresenceJoinRequested(self, pvParam);
    }

    private static int OnRichPresenceJoinSize(IntPtr self) => RichPresenceJoinStructSize;

    public static bool TryConsumeRichPresenceInvite(out string invite)
    {
        var value = Interlocked.Exchange(ref pendingRichPresenceInvite, null);
        if (!string.IsNullOrWhiteSpace(value))
        {
            invite = value;
            return true;
        }
        invite = "";
        return false;
    }

    private static bool TryExtractInviteFromText(string text, out string invite)
    {
        invite = "";
        if (string.IsNullOrWhiteSpace(text))
            return false;
        var idx = text.IndexOf("qccoop://", StringComparison.OrdinalIgnoreCase);
        if (idx < 0)
            return false;
        var end = text.IndexOfAny(new[] { ' ', '"', '\r', '\n', '\0' }, idx);
        invite = end > idx ? text[idx..end] : text[idx..];
        return invite.Length > 10;
    }

    public static bool TryReadLaunchInvite(out string invite)
    {
        invite = "";
        // 1. Check OS command line args (e.g. +qccoop_join qccoop://...)
        foreach (var arg in Environment.GetCommandLineArgs())
        {
            if (TryExtractInviteFromText(arg, out invite))
                return true;
        }
        // 2. Check Steam launch command line
        if (!EnsureInitialized() || appsPtr == IntPtr.Zero)
            return false;
        try
        {
            var buf = new byte[512];
            var len = SteamAPI_ISteamApps_GetLaunchCommandLine(appsPtr, buf, buf.Length);
            if (len <= 0)
                return false;
            var cmd = Encoding.UTF8.GetString(buf, 0, Math.Min(len, buf.Length)).TrimEnd('\0');
            return TryExtractInviteFromText(cmd, out invite);
        }
        catch
        {
            return false;
        }
    }

    public static void StartHostBridge(int localPort)
    {
        if (!EnsureInitialized())
            return;
        Volatile.Write(ref hostTargetPort, localPort);
    }

    public static void SetHostInvite(string inviteLink)
    {
        activeInviteLink = inviteLink;
        if (!IsAvailable || friendsPtr == IntPtr.Zero)
            return;
        lock (SteamLock)
        {
            try
            {
                SteamAPI_ISteamFriends_SetRichPresence(friendsPtr, "status", "Hosting Quadrillion Carrots Coop");
                SteamAPI_ISteamFriends_SetRichPresence(friendsPtr, "connect", $"+qccoop_join {inviteLink}");
            }
            catch { }
        }
    }

    public static bool OpenInviteOverlay(string inviteLink)
    {
        if (!EnsureInitialized() || friendsPtr == IntPtr.Zero)
            return false;
        SetHostInvite(inviteLink);
        lock (SteamLock)
        {
            try
            {
                SteamAPI_ISteamFriends_ActivateGameOverlayInviteDialogConnectString(friendsPtr, $"+qccoop_join {inviteLink}");
                return true;
            }
            catch
            {
                return false;
            }
        }
    }

    public static void Shutdown()
    {
        StopHostBridge();
        lock (SteamLock)
        {
            if (rpCallbackPtr != IntPtr.Zero)
            {
                try { SteamAPI_UnregisterCallback(rpCallbackPtr); } catch { }
                Marshal.FreeHGlobal(rpCallbackPtr);
                rpCallbackPtr = IntPtr.Zero;
            }
            if (rpVtablePtr != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(rpVtablePtr);
                rpVtablePtr = IntPtr.Zero;
            }
        }
    }

    public static void StopHostBridge()
    {
        Volatile.Write(ref hostTargetPort, 0);
        activeInviteLink = null;
        if (IsAvailable && friendsPtr != IntPtr.Zero)
        {
            lock (SteamLock)
            {
                try { SteamAPI_ISteamFriends_ClearRichPresence(friendsPtr); } catch { }
            }
        }
        foreach (var (key, conn) in Connections)
        {
            if (conn.IsHostSide && Connections.TryRemove(key, out _))
                conn.Dispose();
        }
    }

    public static ClientTunnel OpenClientTunnel(ulong hostSteamId)
    {
        if (!EnsureInitialized())
            throw new IOException(StatusError ?? "Steam is not running. Start Steam and launch via Guest-Steam.bat.");

        var connId = unchecked((uint)Interlocked.Increment(ref nextConnId));
        if (connId == 0)
            connId = unchecked((uint)Interlocked.Increment(ref nextConnId));

        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start(1);
        var localPort = ((IPEndPoint)listener.LocalEndpoint).Port;
        var tunnel = new ClientTunnel(hostSteamId, connId, listener, localPort);
        _ = tunnel.RunAsync();
        return tunnel;
    }

    public static void ScanHostingFriends(long now)
    {
        if (!IsAvailable || friendsPtr == IntPtr.Zero || now < nextFriendScan)
            return;
        nextFriendScan = now + 2500;
        lock (SteamLock)
        {
            try
            {
                var count = SteamAPI_ISteamFriends_GetFriendCount(friendsPtr, 4); // k_EFriendFlagImmediate
                for (var i = 0; i < count; i++)
                {
                    var fid = SteamAPI_ISteamFriends_GetFriendByIndex(friendsPtr, i, 4);
                    if (fid == 0 || fid == MySteamId)
                        continue;
                    var connect = Marshal.PtrToStringUTF8(SteamAPI_ISteamFriends_GetFriendRichPresence(friendsPtr, fid, "connect"));
                    if (string.IsNullOrEmpty(connect))
                        continue;
                    var idx = connect.IndexOf("qccoop://", StringComparison.OrdinalIgnoreCase);
                    if (idx < 0)
                        continue;
                    var link = connect[idx..].Trim();
                    var fname = Marshal.PtrToStringUTF8(SteamAPI_ISteamFriends_GetFriendPersonaName(friendsPtr, fid)) ?? "Steam Friend";
                    ActiveFriendHost = (fname, link);
                    return;
                }
                ActiveFriendHost = null;
            }
            catch { }
        }
    }

    public static void Tick()
    {
        if (!IsAvailable)
            return;

        lock (SteamLock)
        {
            if (weCalledInit)
            {
                try { SteamAPI_RunCallbacks(); } catch { }
            }

            int count;
            try
            {
                count = SteamAPI_ISteamNetworkingMessages_ReceiveMessagesOnChannel(msgsPtr, Channel, ReceiveBuffer, ReceiveBuffer.Length);
            }
            catch
            {
                return;
            }

            for (var i = 0; i < count; i++)
            {
                var msgPtr = ReceiveBuffer[i];
                if (msgPtr == IntPtr.Zero)
                    continue;
                try
                {
                    var dataPtr = Marshal.ReadIntPtr(msgPtr, MsgDataOffset);
                    var size = Marshal.ReadInt32(msgPtr, MsgSizeOffset);
                    Marshal.Copy(IntPtr.Add(msgPtr, MsgPeerOffset), RecvIdentityBuffer, 0, IdentitySize);
                    var peerSteamId = SteamAPI_SteamNetworkingIdentity_GetSteamID64(RecvIdentityBuffer);
                    if (peerSteamId == 0 || size < HeaderSize || dataPtr == IntPtr.Zero)
                        continue;

                    var type = Marshal.ReadByte(dataPtr, 0);
                    var connId = unchecked((uint)Marshal.ReadInt32(dataPtr, 1));
                    HandleIncomingFrame(peerSteamId, type, connId, dataPtr, size);
                }
                finally
                {
                    SteamAPI_SteamNetworkingMessage_t_Release(msgPtr);
                }
            }
        }
    }

    private static void HandleIncomingFrame(ulong peerSteamId, byte type, uint connId, IntPtr dataPtr, int size)
    {
        var key = (peerSteamId, connId);
        if (type == FrameOpen)
        {
            var port = Volatile.Read(ref hostTargetPort);
            if (port <= 0)
            {
                SendFrame(peerSteamId, FrameClose, connId, ReadOnlySpan<byte>.Empty);
                return;
            }
            var conn = new BridgeConn(peerSteamId, connId, isHostSide: true);
            if (Connections.TryAdd(key, conn))
                _ = conn.StartHostForwardAsync(port);
            else
                conn.Dispose();
            return;
        }

        if (type == FrameClose)
        {
            if (Connections.TryRemove(key, out var closing))
                closing.Dispose();
            return;
        }

        if (type == FrameData && size > HeaderSize && Connections.TryGetValue(key, out var active))
        {
            var payloadLen = size - HeaderSize;
            var payload = new byte[payloadLen];
            Marshal.Copy(IntPtr.Add(dataPtr, HeaderSize), payload, 0, payloadLen);
            active.EnqueueFromSteam(payload);
        }
    }

    internal static unsafe bool SendFrame(ulong remoteSteamId, byte type, uint connId, ReadOnlySpan<byte> payload)
    {
        if (!IsAvailable)
            return false;
        var totalLen = HeaderSize + payload.Length;
        try
        {
            lock (SteamLock)
            {
                if (msgsPtr == IntPtr.Zero)
                    return false;
                if (sendFrameBuffer.Length < totalLen)
                    sendFrameBuffer = new byte[totalLen];
                sendFrameBuffer[0] = type;
                BinaryPrimitives.WriteUInt32LittleEndian(sendFrameBuffer.AsSpan(1), connId);
                if (!payload.IsEmpty)
                    payload.CopyTo(sendFrameBuffer.AsSpan(HeaderSize));
                Array.Clear(SendIdentityBuffer, 0, SendIdentityBuffer.Length);
                SteamAPI_SteamNetworkingIdentity_SetSteamID64(SendIdentityBuffer, remoteSteamId);
                fixed (byte* ptr = sendFrameBuffer)
                {
                    var res = SteamAPI_ISteamNetworkingMessages_SendMessageToUser(
                        msgsPtr, SendIdentityBuffer, (IntPtr)ptr, (uint)totalLen, SendReliableAutoRestart, Channel);
                    return res == 1; // k_EResultOK
                }
            }
        }
        catch
        {
            return false;
        }
    }

    internal sealed class ClientTunnel : IDisposable
    {
        private readonly ulong hostSteamId;
        private readonly uint connId;
        private readonly TcpListener listener;
        private readonly CancellationTokenSource cts = new();
        private BridgeConn? conn;
        private int disposed;

        public int LocalPort { get; }

        public ClientTunnel(ulong hostSteamId, uint connId, TcpListener listener, int localPort)
        {
            this.hostSteamId = hostSteamId;
            this.connId = connId;
            this.listener = listener;
            LocalPort = localPort;
        }

        public async Task RunAsync()
        {
            try
            {
                var tcp = await listener.AcceptTcpClientAsync(cts.Token).ConfigureAwait(false);
                tcp.NoDelay = true;
                listener.Stop();

                conn = new BridgeConn(hostSteamId, connId, isHostSide: false);
                Connections[(hostSteamId, connId)] = conn;
                if (!SendFrame(hostSteamId, FrameOpen, connId, ReadOnlySpan<byte>.Empty))
                {
                    tcp.Dispose();
                    Dispose();
                    return;
                }
                await conn.PumpTcpAsync(tcp).ConfigureAwait(false);
            }
            catch
            {
                Dispose();
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0)
                return;
            try { cts.Cancel(); } catch { }
            try { listener.Stop(); } catch { }
            if (Connections.TryRemove((hostSteamId, connId), out var removed))
                removed.Dispose();
            else
                conn?.Dispose();
            SendFrame(hostSteamId, FrameClose, connId, ReadOnlySpan<byte>.Empty);
            cts.Dispose();
        }
    }

    private sealed class BridgeConn : IDisposable
    {
        private readonly ulong remoteSteamId;
        private readonly uint connId;
        private readonly Channel<byte[]> fromSteam = System.Threading.Channels.Channel.CreateBounded<byte[]>(new BoundedChannelOptions(256)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.Wait
        });
        private readonly CancellationTokenSource cts = new();
        private TcpClient? tcp;
        private int disposed;

        public bool IsHostSide { get; }

        public BridgeConn(ulong remoteSteamId, uint connId, bool isHostSide)
        {
            this.remoteSteamId = remoteSteamId;
            this.connId = connId;
            IsHostSide = isHostSide;
        }

        public void EnqueueFromSteam(byte[] data)
        {
            if (Volatile.Read(ref disposed) == 0)
                fromSteam.Writer.TryWrite(data);
        }

        public async Task StartHostForwardAsync(int localPort)
        {
            try
            {
                var client = new TcpClient { NoDelay = true };
                await client.ConnectAsync(IPAddress.Loopback, localPort, cts.Token).ConfigureAwait(false);
                await PumpTcpAsync(client).ConfigureAwait(false);
            }
            catch
            {
                CloseAndNotify();
            }
        }

        public async Task PumpTcpAsync(TcpClient client)
        {
            tcp = client;
            try
            {
                using var stream = client.GetStream();
                var writeTask = Task.Run(async () =>
                {
                    await foreach (var chunk in fromSteam.Reader.ReadAllAsync(cts.Token).ConfigureAwait(false))
                        await stream.WriteAsync(chunk, cts.Token).ConfigureAwait(false);
                }, cts.Token);

                var buf = new byte[MaxChunkSize];
                while (!cts.IsCancellationRequested)
                {
                    var read = await stream.ReadAsync(buf, cts.Token).ConfigureAwait(false);
                    if (read <= 0)
                        break;
                    if (!SendFrame(remoteSteamId, FrameData, connId, buf.AsSpan(0, read)))
                        break;
                }
                CloseAndNotify();
                try { await writeTask.ConfigureAwait(false); } catch { }
            }
            catch
            {
                CloseAndNotify();
            }
        }

        private void CloseAndNotify()
        {
            if (Connections.TryRemove((remoteSteamId, connId), out _))
                SendFrame(remoteSteamId, FrameClose, connId, ReadOnlySpan<byte>.Empty);
            Dispose();
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0)
                return;
            fromSteam.Writer.TryComplete();
            try { cts.Cancel(); } catch { }
            try { tcp?.Dispose(); } catch { }
            cts.Dispose();
        }
    }
}
