extern alias UnityCore;

using QuadrillionCarrots;
using QuadrillionCarrots.UI;
using UnityEngine;
using UnityCore::UnityEngine;
using Object = UnityCore::UnityEngine.Object;

namespace QuadrillionCarrotsCoop;

internal sealed class SocialOverlay : IDisposable
{
    private static readonly string[] QuickPhrases =
    {
        "Follow me!",
        "Need help here!",
        "Selling carrots!",
        "Watch out — explosive!",
        "Gate / key ready!",
        "Nice!"
    };

    private readonly Dictionary<int, (string Text, long Until)> bubbles = new();
    private readonly Dictionary<int, (GameObject Node, WorldMapMarker? MapMarker, SocialMarker Data)> worldMarkers = new();
    private readonly HashSet<int> scratchSeenMarkers = new();
    private readonly List<int> scratchRemoveMarkers = new();
    private readonly List<int> scratchSortedPlayers = new();
    private Camera? cachedCamera;
    private const float NameplateMaxDistance = 50f;
    private readonly Material pingMaterial;
    private readonly Material waypointMaterial;
    private readonly string colorPrefPath;
    private readonly string skinPrefPath;
    private readonly string namePrefPath;

    private string chatDraft = "";
    private string customName = "";
    private bool chatOpen;
    private bool quickOpen;
    private int lastSeenChatSeq;
    private byte preferredColor;
    private byte preferredSkin;

    public bool IsChatOpen => chatOpen;
    public byte PreferredColor => preferredColor;
    public byte PreferredSkin => preferredSkin;
    public string CustomName => customName;
    public bool UsingSteamName => SteamRelay.IsAvailable && !string.IsNullOrWhiteSpace(SteamRelay.MyPersonaName);
    public string EffectiveName => UsingSteamName ? SteamRelay.MyPersonaName : (!string.IsNullOrWhiteSpace(customName) ? customName : Environment.UserName);

    public SocialOverlay()
    {
        pingMaterial = WorldMarker.CreateMaterial(new Color(1f, 0.85f, 0.2f, 1f));
        waypointMaterial = WorldMarker.CreateMaterial(new Color(0.25f, 0.9f, 1f, 1f));
        colorPrefPath = Path.Combine(BepInEx.Paths.ConfigPath, "QuadrillionCarrotsCoop-color.txt");
        skinPrefPath = Path.Combine(BepInEx.Paths.ConfigPath, "QuadrillionCarrotsCoop-skin.txt");
        namePrefPath = Path.Combine(BepInEx.Paths.ConfigPath, "QuadrillionCarrotsCoop-name.txt");
        LoadPreferredColor();
        LoadPreferredSkin();
        LoadCustomName();
    }

    public void SetCustomName(string name)
    {
        var cleaned = (name ?? "").Replace("\r", "").Replace("\n", "").Trim();
        if (cleaned.Length > 24)
            cleaned = cleaned[..24];
        if (cleaned == customName)
            return;
        customName = cleaned;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(namePrefPath)!);
            File.WriteAllText(namePrefPath, customName, System.Text.Encoding.UTF8);
        }
        catch { }
    }

    private void LoadCustomName()
    {
        try
        {
            if (File.Exists(namePrefPath))
            {
                var saved = File.ReadAllText(namePrefPath, System.Text.Encoding.UTF8).Trim();
                if (saved.Length > 24) saved = saved[..24];
                customName = saved;
            }
        }
        catch { }
        if (string.IsNullOrWhiteSpace(customName))
        {
            var fallback = (Environment.UserName ?? "Player").Trim();
            customName = fallback.Length > 24 ? fallback[..24] : fallback;
        }
    }

    public void SetPreferredColor(byte slot)
    {
        preferredColor = slot > 16 ? (byte)0 : slot;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(colorPrefPath)!);
            File.WriteAllText(colorPrefPath, preferredColor.ToString());
        }
        catch { }
    }

    private void LoadPreferredColor()
    {
        try
        {
            if (File.Exists(colorPrefPath) && byte.TryParse(File.ReadAllText(colorPrefPath).Trim(), out var parsed) && parsed <= 16)
                preferredColor = parsed;
        }
        catch { }
    }

    public void SetPreferredSkin(byte skin)
    {
        preferredSkin = skin < RemoteAvatar.SkinCount ? skin : (byte)0;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(skinPrefPath)!);
            File.WriteAllText(skinPrefPath, preferredSkin.ToString());
        }
        catch { }
    }

    private void LoadPreferredSkin()
    {
        try
        {
            if (File.Exists(skinPrefPath) && byte.TryParse(File.ReadAllText(skinPrefPath).Trim(), out var parsed) && parsed < RemoteAvatar.SkinCount)
                preferredSkin = parsed;
        }
        catch { }
    }

    public void Tick(PresenceSession? session, WorldService? world, PlayerPose? localPose, long now)
    {
        if (session == null)
        {
            ClearMarkers();
            chatOpen = false;
            quickOpen = false;
            return;
        }

        // Sync chat bubbles
        foreach (var msg in session.ChatMessages)
        {
            if (msg.Sequence > lastSeenChatSeq)
            {
                lastSeenChatSeq = msg.Sequence;
                bubbles[msg.SenderId] = (msg.Text, now + 5000);
            }
        }

        // Sync world ping / waypoint markers
        scratchSeenMarkers.Clear();
        var markers = session.SocialMarkers;
        for (var i = 0; i < markers.Count; i++)
        {
            var marker = markers[i];
            // Auto-clear local waypoint when arrived within 3m
            if (marker.Kind == 2 && marker.SenderId == session.LocalId && localPose is { } pose)
            {
                if (marker.Position.DistanceSquared(pose) <= 9f)
                {
                    session.ClearWaypoint();
                    continue;
                }
            }
            scratchSeenMarkers.Add(marker.Id);
            var pos = new Vector3(marker.Position.X, marker.Position.Y + 0.65f, marker.Position.Z);
            if (!worldMarkers.TryGetValue(marker.Id, out var existing) || existing.Node == null)
            {
                var mat = marker.Kind == 2 ? waypointMaterial : pingMaterial;
                var node = WorldMarker.Create(PrimitiveType.Cube);
                node.name = marker.Kind == 2 ? "Co-op Waypoint" : "Co-op Ping";
                node.GetComponent<Renderer>().sharedMaterial = mat;
                var tf = node.transform;
                tf.position = pos;
                tf.localScale = marker.Kind == 2 ? new Vector3(0.32f, 0.55f, 0.32f) : new Vector3(0.24f, 0.24f, 0.24f);
                tf.rotation = Quaternion.Euler(45f, 45f, 0f);
                WorldMapMarker? mapMarker = null;
                try
                {
                    mapMarker = node.AddComponent<WorldMapMarker>();
                    mapMarker._color = marker.Kind == 2 ? new Color(0.25f, 0.9f, 1f, 1f) : new Color(1f, 0.85f, 0.2f, 1f);
                }
                catch { }
                worldMarkers[marker.Id] = (node, mapMarker, marker);
            }
            else
            {
                existing.Node.transform.position = pos;
                existing.Node.transform.Rotate(0f, 90f * Time.unscaledDeltaTime, 0f, Space.World);
                worldMarkers[marker.Id] = (existing.Node, existing.MapMarker, marker);
            }
        }

        if (worldMarkers.Count > scratchSeenMarkers.Count)
        {
            scratchRemoveMarkers.Clear();
            foreach (var id in worldMarkers.Keys)
            {
                if (!scratchSeenMarkers.Contains(id))
                    scratchRemoveMarkers.Add(id);
            }
            for (var i = 0; i < scratchRemoveMarkers.Count; i++)
            {
                if (worldMarkers.Remove(scratchRemoveMarkers[i], out var entry) && entry.Node != null)
                    Object.Destroy(entry.Node);
            }
        }

        // Middle-click ping / Shift+Middle-click waypoint is handled via Event.current in DrawHud().
    }

    public void DrawHud(Event input, PresenceSession? session, WorldService? world,
        IReadOnlyDictionary<int, RemoteAvatar> avatars, CoopStats stats, long now, bool blockHotkeys = false)
    {
        if (session == null)
            return;

        if (blockHotkeys && chatOpen)
        {
            chatOpen = false;
            chatDraft = "";
        }
        if (blockHotkeys)
            quickOpen = false;

        // Middle-click ping / Shift+Middle-click waypoint (works without legacy UnityEngine.Input)
        if (!blockHotkeys && !chatOpen && input.type == EventType.MouseDown && input.button == 2 &&
            world != null && world.IsLoaded && !world.IsPaused)
        {
            var pingCam = GetMainCamera();
            if (pingCam != null)
            {
                var ray = pingCam.ViewportPointToRay(new Vector3(0.5f, 0.5f, 0f));
                Vector3 hitPoint;
                if (Physics.Raycast(ray, out var hit, 180f, ~0, QueryTriggerInteraction.Ignore))
                    hitPoint = hit.point;
                else
                    hitPoint = ray.origin + ray.direction * 25f;
                session.SendSocialMarker(input.shift ? (byte)2 : (byte)1, new BedPosition(hitPoint.x, hitPoint.y, hitPoint.z));
                input.Use();
            }
        }

        // Handle chat / quick-chat / stats hotkeys
        if (!blockHotkeys && input.type == EventType.KeyDown)
        {
            if (chatOpen)
            {
                if (input.keyCode == KeyCode.Escape)
                {
                    chatOpen = false;
                    chatDraft = "";
                    input.Use();
                }
                else if (input.keyCode is KeyCode.Return or KeyCode.KeypadEnter)
                {
                    var text = chatDraft.Trim();
                    if (text.Length > 0)
                        session.SendChat(text);
                    chatDraft = "";
                    chatOpen = false;
                    input.Use();
                }
            }
            else if (input.keyCode is KeyCode.Return or KeyCode.KeypadEnter && world != null && world.IsLoaded && !world.IsPaused)
            {
                chatOpen = true;
                quickOpen = false;
                chatDraft = "";
                input.Use();
            }
            else if (input.keyCode == KeyCode.F6 && world != null && world.IsLoaded && !world.IsPaused)
            {
                quickOpen = !quickOpen;
                input.Use();
            }
            else if (input.keyCode == KeyCode.F10 && world != null && world.IsLoaded)
            {
                stats.Toggle();
                input.Use();
            }
            else if (quickOpen && input.keyCode is >= KeyCode.Alpha1 and <= KeyCode.Alpha6)
            {
                var idx = input.keyCode - KeyCode.Alpha1;
                session.SendChat(QuickPhrases[idx]);
                quickOpen = false;
                input.Use();
            }
        }

        var cam = GetMainCamera();
        if (cam != null && world != null && world.IsLoaded)
        {
            var viewerPos = world.Player != null ? world.Player.transform.position : cam.transform.position;
            const float maxNameDistSq = NameplateMaxDistance * NameplateMaxDistance;
            // Overhead player names & chat bubbles (only within 50m)
            foreach (var (id, avatar) in avatars)
            {
                if (!avatar.Exists)
                    continue;
                var headPos = avatar.HeadWorldPosition;
                if ((headPos - viewerPos).sqrMagnitude > maxNameDistSq)
                    continue;
                var worldPos = headPos + Vector3.up * 0.45f;
                var screen = cam.WorldToScreenPoint(worldPos);
                if (screen.z <= 0.1f || screen.z > NameplateMaxDistance)
                    continue;
                var sx = screen.x;
                var sy = Screen.height - screen.y;
                var name = session.GetDisplayName(id);
                var ping = session.GetPingMs(id);
                var label = ping > 0 ? $"{name} ({ping}ms)" : name;
                var labelW = Math.Max(110f, label.Length * 7.5f + 16f);
                GUI.Box(new Rect(sx - labelW * 0.5f, sy - 22f, labelW, 20f), label);

                if (bubbles.TryGetValue(id, out var bubble) && now < bubble.Until)
                {
                    var bw = Math.Min(260f, Math.Max(90f, bubble.Text.Length * 7.5f + 18f));
                    GUI.Box(new Rect(sx - bw * 0.5f, sy - 46f, bw, 22f), bubble.Text);
                }
            }

            // World ping / waypoint screen labels with distance
            foreach (var (_, entry) in worldMarkers)
            {
                if (entry.Node == null)
                    continue;
                var mp = entry.Node.transform.position + Vector3.up * 0.4f;
                var sp = cam.WorldToScreenPoint(mp);
                if (sp.z <= 0.1f)
                    continue;
                var dist = Vector3.Distance(viewerPos, entry.Node.transform.position);
                var sender = session.GetDisplayName(entry.Data.SenderId);
                var tag = entry.Data.Kind == 2 ? $"[WP] {sender} ({dist:0}m)" : $"[Ping] {sender} ({dist:0}m)";
                var tw = Math.Max(110f, tag.Length * 7.2f + 14f);
                GUI.Box(new Rect(sp.x - tw * 0.5f, Screen.height - sp.y - 22f, tw, 20f), tag);
            }
        }

        // Chat box (bottom-right)
        var chatW = 360f;
        var chatH = chatOpen ? 190f : 156f;
        var chatX = Screen.width - chatW - 14f;
        var chatY = Screen.height - chatH - 14f;
        if (chatOpen || session.ChatMessages.Count > 0)
        {
            GUI.Box(new Rect(chatX, chatY, chatW, chatH), chatOpen ? "Chat (Enter = send, Esc = cancel)" : "Chat (Enter)");
            var lineY = chatY + 24f;
            var startIdx = Math.Max(0, session.ChatMessages.Count - 6);
            for (var i = startIdx; i < session.ChatMessages.Count; i++)
            {
                var msg = session.ChatMessages[i];
                var sender = session.GetDisplayName(msg.SenderId);
                GUI.Label(new Rect(chatX + 10f, lineY, chatW - 20f, 20f), $"{sender}: {msg.Text}");
                lineY += 20f;
            }
            if (chatOpen)
            {
                GUI.SetNextControlName("CoopChatInput");
                chatDraft = GUI.TextField(new Rect(chatX + 10f, chatY + chatH - 30f, chatW - 20f, 22f), chatDraft, 110);
                GUI.FocusControl("CoopChatInput");
            }
        }

        // Quick chat popup (F6)
        if (quickOpen)
        {
            var qw = 250f;
            var qh = 30f + QuickPhrases.Length * 26f;
            var qx = Screen.width - qw - 14f;
            var qy = chatY - qh - 10f;
            GUI.Box(new Rect(qx, qy, qw, qh), "Quick Chat (F6 / 1-6)");
            for (var i = 0; i < QuickPhrases.Length; i++)
            {
                if (GUI.Button(new Rect(qx + 10f, qy + 24f + i * 26f, qw - 20f, 23f), $"{i + 1}. {QuickPhrases[i]}"))
                {
                    session.SendChat(QuickPhrases[i]);
                    quickOpen = false;
                }
            }
        }

        // Team Statistics overlay (F10)
        if (stats.Visible)
        {
            var sw = 420f;
            var rows = session.Players.Count + 2;
            var sh = 56f + rows * 22f;
            var sx = 14f;
            var sy = 14f;
            var mode = stats.ShowAllTime ? "All Time" : $"This Session ({stats.FormatElapsed()})";
            GUI.Box(new Rect(sx, sy, sw, sh), $"Team Statistics — {mode} (F10)");
            var y = sy + 26f;
            GUI.Label(new Rect(sx + 12f, y, 160f, 20f), "Player");
            GUI.Label(new Rect(sx + 180f, y, 110f, 20f), "Carrots");
            GUI.Label(new Rect(sx + 295f, y, 110f, 20f), "Sales");
            y += 22f;
            long teamCarrots = 0;
            long teamSales = 0;
            scratchSortedPlayers.Clear();
            foreach (var pid in session.Players.Keys)
                scratchSortedPlayers.Add(pid);
            scratchSortedPlayers.Sort();
            for (var i = 0; i < scratchSortedPlayers.Count; i++)
            {
                var id = scratchSortedPlayers[i];
                var player = session.Players[id];
                var name = session.GetDisplayName(id);
                var sc = stats.GetSessionCarrots(id, player.TotalCarrotsCollected);
                var ss = stats.GetSessionSales(id);
                var (cVal, sVal) = stats.ShowAllTime ? stats.GetAllTime(name, sc, ss) : (sc, ss);
                teamCarrots += cVal;
                teamSales += sVal;
                GUI.Label(new Rect(sx + 12f, y, 160f, 20f), id == session.LocalId ? $"{name} (you)" : name);
                GUI.Label(new Rect(sx + 180f, y, 110f, 20f), $"{cVal:N0}");
                GUI.Label(new Rect(sx + 295f, y, 110f, 20f), $"{sVal:N0}");
                y += 22f;
            }
            GUI.Label(new Rect(sx + 12f, y + 4f, 160f, 20f), "TEAM TOTAL");
            GUI.Label(new Rect(sx + 180f, y + 4f, 110f, 20f), $"{teamCarrots:N0}");
            GUI.Label(new Rect(sx + 295f, y + 4f, 110f, 20f), $"{teamSales:N0}");
        }
    }

    private Camera? GetMainCamera()
    {
        if (cachedCamera == null || !cachedCamera.isActiveAndEnabled)
            cachedCamera = Camera.main;
        return cachedCamera;
    }

    private void ClearMarkers()
    {
        foreach (var entry in worldMarkers.Values)
        {
            if (entry.Node != null)
                Object.Destroy(entry.Node);
        }
        worldMarkers.Clear();
    }

    public void Dispose()
    {
        ClearMarkers();
        if (pingMaterial != null) Object.Destroy(pingMaterial);
        if (waypointMaterial != null) Object.Destroy(waypointMaterial);
    }
}
