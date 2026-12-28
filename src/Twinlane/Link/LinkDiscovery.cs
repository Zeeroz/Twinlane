using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using Twinlane.Core;
using Twinlane.Util;
using static Twinlane.Util.Loc;

namespace Twinlane.Link;

/// <summary>Un autre Twinlane vu sur le réseau local.</summary>
public sealed record LinkPeer(string InstanceId, string Machine, PcRole Role, bool WantsReturn, bool WantsMic, IPAddress Address, DateTime LastSeenUtc, bool StreamActive = false, bool WantsGameAudio = false)
{
    /// <summary>Dernière annonce reçue depuis <see cref="Address"/> (le même PC peut s'annoncer depuis plusieurs cartes).</summary>
    public DateTime AddressSeenUtc { get; init; } = LastSeenUtc;
}

/// <summary>
/// Découverte des PC sans configuration : chaque Twinlane annonce son rôle par diffusion UDP
/// sur chaque carte réseau IPv4 active toutes les secondes, et écoute les annonces des autres.
/// </summary>
internal sealed class LinkDiscovery : IDisposable
{
    public const int BeaconPort = 47810;
    public const int AudioPort = 47811;
    /// <summary>Micro du PC de jeu vers le PC de stream.</summary>
    public const int MicPort = 47812;
    /// <summary>Son du PC de jeu vers un câble audio virtuel sur le PC de stream (partage Discord).</summary>
    public const int GameAudioPort = 47813;
    // Magic conservé pour compatibilité réseau avec les plugins OBS existants.
    private const string Magic = "FENIXLINK1";
    // Le Wi-Fi perd facilement plusieurs diffusions de suite : trop court, le son serait coupé pour rien.
    private static readonly TimeSpan Expiry = TimeSpan.FromSeconds(7);
    private static readonly TimeSpan AddressHold = TimeSpan.FromSeconds(3.5);

    private readonly string _instanceId = Guid.NewGuid().ToString("N");
    private readonly ConcurrentDictionary<string, LinkPeer> _peers = new();
    private readonly UdpClient _rx;
    private readonly UdpClient _loopTx;
    private readonly Thread _rxThread;
    private readonly Thread _txThread;
    private volatile bool _running = true;
    private volatile bool _bound;

    public PcRole Role { get; set; }
    /// <summary>PC de jeu : demande au PC de stream de lui envoyer son son.</summary>
    public bool WantsReturn { get; set; }
    /// <summary>PC de stream : demande au PC de jeu de lui envoyer son micro (pour Discord via VB-CABLE).</summary>
    public bool WantsMic { get; set; }
    /// <summary>PC de stream : demande au PC de jeu de lui envoyer le son du jeu vers un câble virtuel (partage Discord).</summary>
    public bool WantsGameAudio { get; set; }
    /// <summary>PC de jeu : annonce un flux Direct actif pour la découverte automatique par le plugin OBS.</summary>
    public bool StreamActive { get; set; }
    public string StreamSourceName { get; set; } = "Twinlane";
    public int DirectPort { get; set; } = Direct.DirectProtocol.DefaultPort;
    public string? Error { get; private set; }

    public LinkDiscovery()
    {
        _rx = new UdpClient { ExclusiveAddressUse = false };
        _rx.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        _rx.EnableBroadcast = true;
        TryBind();

        _loopTx = new UdpClient { EnableBroadcast = true };

        _rxThread = new Thread(Listen) { IsBackground = true, Name = "Twinlane découverte (écoute)" };
        _txThread = new Thread(Announce) { IsBackground = true, Name = "Twinlane découverte (annonce)" };
        _rxThread.Start();
        _txThread.Start();
    }

    private bool TryBind()
    {
        try
        {
            _rx.Client.Bind(new IPEndPoint(IPAddress.Any, BeaconPort));
            if (Error != null) Log.Info("Découverte réseau rétablie");
            Error = null;
            _bound = true;
        }
        catch (Exception ex)
        {
            if (Error == null) Log.Warn("Découverte réseau indisponible, nouvelle tentative toutes les 2 s : " + ex.Message);
            Error = T("Découverte réseau indisponible : ", "Network discovery unavailable: ") + ex.Message;
        }
        return _bound;
    }

    /// <summary>Les pairs encore actifs ayant ce rôle.</summary>
    public IReadOnlyList<LinkPeer> Peers(PcRole role)
    {
        var now = DateTime.UtcNow;
        return _peers.Values.Where(p => p.Role == role && now - p.LastSeenUtc < Expiry).OrderBy(p => p.Machine).ToList();
    }

    public string? NameOf(IPAddress address)
    {
        var now = DateTime.UtcNow;
        return _peers.Values.FirstOrDefault(p => p.Address.Equals(address) && now - p.LastSeenUtc < Expiry)?.Machine;
    }

    /// <summary>Adresse IPv4 locale principale du PC (Ethernet/Wi-Fi LAN en priorité, sinon câble direct).</summary>
    public static string? GetPrimaryLanIp()
    {
        try
        {
            string? bestWithGateway = null;
            int bestScore = int.MinValue;
            string? fallback = null;

            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up ||
                    nic.NetworkInterfaceType == NetworkInterfaceType.Loopback ||
                    nic.NetworkInterfaceType == NetworkInterfaceType.Tunnel)
                    continue;

                var props = nic.GetIPProperties();
                bool hasGateway = props.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.Any.Equals(g.Address));

                foreach (var ua in props.UnicastAddresses)
                {
                    if (ua.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                    var bytes = ua.Address.GetAddressBytes();
                    bool isApipa = bytes[0] == 169 && bytes[1] == 254;
                    string ip = ua.Address.ToString();

                    int score = ScoreOf(nic, hasGateway) - (isApipa ? 40 : 0);

                    if (score > bestScore)
                    {
                        bestScore = score;
                        bestWithGateway = ip;
                    }
                    fallback ??= ip;
                }
            }
            return bestWithGateway ?? fallback;
        }
        catch
        {
            return null;
        }
    }

    private static int ScoreOf(NetworkInterface nic, bool hasGateway)
    {
        int score = 0;
        if (hasGateway) score += 100;
        if (!IsVirtualAdapter(nic)) score += 50;
        if (nic.NetworkInterfaceType == NetworkInterfaceType.Ethernet) score += 20;
        else if (nic.NetworkInterfaceType == NetworkInterfaceType.Wireless80211) score += 10;
        return score;
    }

    private static bool IsVirtualAdapter(NetworkInterface nic)
    {
        string d = (nic.Description + " " + nic.Name).ToLowerInvariant();
        return d.Contains("virtual") || d.Contains("hyper-v") || d.Contains("vmware") ||
               d.Contains("vbox") || d.Contains("wsl") || d.Contains("docker") ||
               d.Contains("vpn") || d.Contains("wireguard") || d.Contains("tailscale") ||
               d.Contains("zerotier") || d.Contains("hamachi") || d.Contains("tap-") ||
               d.Contains("wintun") || d.Contains("bluetooth");
    }

    private string? _lastWrittenPeerHint;
    private string? _hintPeerId;

    /// <summary>Adresse du PC de jeu pour le plugin OBS et la caméra virtuelle, quand le pare-feu leur cache les annonces.</summary>
    private void WriteGamePeerHint(LinkPeer peer, int port)
    {
        // Plusieurs PC de jeu : on garde le premier, sauf s'il se tait ou si l'autre est le seul en direct.
        if (_hintPeerId != null && _hintPeerId != peer.InstanceId && _peers.TryGetValue(_hintPeerId, out var current) &&
            DateTime.UtcNow - current.LastSeenUtc < Expiry && (current.StreamActive || !peer.StreamActive))
            return;
        _hintPeerId = peer.InstanceId;

        string content = $"{peer.Address}:{port}";
        if (string.Equals(content, _lastWrittenPeerHint, StringComparison.Ordinal)) return;
        try
        {
            System.IO.Directory.CreateDirectory(AppSettings.Folder);
            string path = System.IO.Path.Combine(AppSettings.Folder, "game-peer.txt");
            // Remplacement en une fois : OBS et Discord peuvent lire ce fichier à tout moment.
            System.IO.File.WriteAllText(path + ".tmp", content);
            System.IO.File.Move(path + ".tmp", path, overwrite: true);
            _lastWrittenPeerHint = content;
        }
        catch { /* fichier en cours de lecture : nouvel essai à la prochaine annonce */ }
    }

    /// <summary>
    /// Un PC avec Ethernet et Wi-Fi s'annonce depuis les deux : on garde la première adresse tant qu'elle répond,
    /// sinon le son changerait de route à chaque annonce.
    /// </summary>
    internal static LinkPeer KeepAddress(LinkPeer? known, LinkPeer fresh)
    {
        if (known == null || known.Address.Equals(fresh.Address) || fresh.LastSeenUtc - known.AddressSeenUtc >= AddressHold) return fresh;
        return fresh with { Address = known.Address, AddressSeenUtc = known.AddressSeenUtc };
    }

    private void Listen()
    {
        var from = new IPEndPoint(IPAddress.Any, 0);
        while (_running)
        {
            try
            {
                if (!_bound && !TryBind())
                {
                    for (int i = 0; i < 20 && _running; i++) Thread.Sleep(100);
                    continue;
                }
                var data = _rx.Receive(ref from);
                var parts = Encoding.UTF8.GetString(data).Split('|');
                if (parts.Length < 5 || parts[0] != Magic || parts[1] == _instanceId) continue;
                var role = parts[2] == "stream" ? PcRole.Stream : PcRole.Game;
                var peer = new LinkPeer(
                    parts[1], parts[3], role,
                    parts[4] == "1",
                    parts.Length > 5 && parts[5] == "1",
                    from.Address, DateTime.UtcNow,
                    parts.Length > 6 && parts[6] == "1",
                    parts.Length > 9 && parts[9] == "1");
                _peers.TryGetValue(peer.InstanceId, out var known);
                peer = KeepAddress(known, peer);
                if (known == null)
                {
                    // Chaque redémarrage de Twinlane change d'identifiant : on oublie les anciens.
                    foreach (var old in _peers.Values.Where(p => DateTime.UtcNow - p.LastSeenUtc > TimeSpan.FromMinutes(1)).ToList())
                        _peers.TryRemove(old.InstanceId, out _);
                    Log.Info($"Découverte : {peer.Machine} ({peer.Role}, {peer.Address}) retour={peer.WantsReturn} micro={peer.WantsMic}");
                }
                _peers[peer.InstanceId] = peer;
                if (role == PcRole.Game)
                {
                    int port = parts.Length > 8 && int.TryParse(parts[8], out int p) && p is > 0 and < 65536
                        ? p : Direct.DirectProtocol.DefaultPort;
                    WriteGamePeerHint(peer, port);
                }
            }
            catch when (!_running) { return; }
            catch (SocketException) { Thread.Sleep(200); }
            catch { /* paquet invalide */ }
        }
    }

    private sealed record NicSender(IPAddress LocalIp, IPAddress SubnetBroadcast, UdpClient Client);

    private void Announce()
    {
        var senders = new List<NicSender>();
        DateTime nextRefresh = DateTime.MinValue;
        var loopTarget = new IPEndPoint(IPAddress.Loopback, BeaconPort);
        var limitedBroadcast = new IPEndPoint(IPAddress.Broadcast, BeaconPort);

        try
        {
            while (_running)
            {
                try
                {
                    // Actualise la liste des cartes réseau toutes les 10 s (gère VPN, branchement Ethernet, Wi-Fi).
                    if (DateTime.UtcNow >= nextRefresh)
                    {
                        RebuildNicSenders(senders);
                        nextRefresh = DateTime.UtcNow.AddSeconds(10);
                    }

                    var safeSource = (StreamSourceName ?? "Twinlane").Replace('|', ' ');
                    var msg = Encoding.UTF8.GetBytes(string.Join('|', Magic, _instanceId,
                        Role == PcRole.Stream ? "stream" : "game", Environment.MachineName.ToUpperInvariant(),
                        WantsReturn ? "1" : "0", WantsMic ? "1" : "0",
                        StreamActive ? "1" : "0", safeSource, DirectPort.ToString(),
                        WantsGameAudio ? "1" : "0"));

                    // Boucle locale (deux rôles sur un même PC ou tests).
                    try { _loopTx.Send(msg, msg.Length, loopTarget); } catch { }

                    // Un socket lié à chaque carte IPv4 active : garantit que la balise sort réellement
                    // par la bonne carte Ethernet/Wi-Fi même en présence d'un VPN ou d'interfaces virtuelles.
                    foreach (var s in senders)
                    {
                        try { s.Client.Send(msg, msg.Length, new IPEndPoint(s.SubnetBroadcast, BeaconPort)); } catch { }
                        if (!s.SubnetBroadcast.Equals(IPAddress.Broadcast))
                        {
                            try { s.Client.Send(msg, msg.Length, limitedBroadcast); } catch { }
                        }
                    }

                    // Aussi en direct aux PC déjà connus : les diffusions passent mal en Wi-Fi.
                    foreach (var p in _peers.Values)
                    {
                        if (DateTime.UtcNow - p.LastSeenUtc > TimeSpan.FromSeconds(30) || IPAddress.IsLoopback(p.Address)) continue;
                        try { _loopTx.Send(msg, msg.Length, new IPEndPoint(p.Address, BeaconPort)); } catch { }
                    }
                }
                catch { /* ignoré */ }
                for (int i = 0; i < 10 && _running; i++) Thread.Sleep(100);
            }
        }
        finally
        {
            foreach (var s in senders) { try { s.Client.Dispose(); } catch { } }
            senders.Clear();
        }
    }

    private static void RebuildNicSenders(List<NicSender> current)
    {
        var active = ActiveIpv4Interfaces();
        var activeKeys = new HashSet<(IPAddress, IPAddress)>(active);

        // Supprime les cartes disparues.
        for (int i = current.Count - 1; i >= 0; i--)
        {
            if (!activeKeys.Contains((current[i].LocalIp, current[i].SubnetBroadcast)))
            {
                try { current[i].Client.Dispose(); } catch { }
                current.RemoveAt(i);
            }
        }

        // Ajoute les nouvelles cartes actives.
        foreach (var (localIp, bc) in active)
        {
            if (current.Any(s => s.LocalIp.Equals(localIp) && s.SubnetBroadcast.Equals(bc)))
                continue;
            try
            {
                var client = new UdpClient(new IPEndPoint(localIp, 0)) { EnableBroadcast = true };
                current.Add(new NicSender(localIp, bc, client));
            }
            catch
            {
                // Interface transitoire ou indisponible.
            }
        }

        // La meilleure carte s'annonce en premier : c'est son adresse que l'autre PC retient.
        current.Sort((a, b) => active.IndexOf((a.LocalIp, a.SubnetBroadcast)).CompareTo(active.IndexOf((b.LocalIp, b.SubnetBroadcast))));
    }

    private static List<(IPAddress LocalIp, IPAddress SubnetBroadcast)> ActiveIpv4Interfaces()
    {
        var list = new List<(IPAddress LocalIp, IPAddress Broadcast, int Score)>();
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up || nic.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                continue;
            IPInterfaceProperties props;
            try { props = nic.GetIPProperties(); }
            catch (NetworkInformationException) { continue; } // carte retirée à l'instant
            bool hasGateway = props.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.Any.Equals(g.Address));
            foreach (var ua in props.UnicastAddresses)
            {
                if (ua.Address.AddressFamily != AddressFamily.InterNetwork || ua.IPv4Mask == null) continue;
                var ip = ua.Address.GetAddressBytes();
                var mask = ua.IPv4Mask.GetAddressBytes();
                var bc = new byte[4];
                for (int i = 0; i < 4; i++) bc[i] = (byte)(ip[i] | ~mask[i]);
                list.Add((ua.Address, new IPAddress(bc), ScoreOf(nic, hasGateway)));
            }
        }
        return list.OrderByDescending(x => x.Score).Select(x => (x.LocalIp, x.Broadcast)).ToList();
    }

    public void Dispose()
    {
        _running = false;
        _rx.Close();
        _loopTx.Close();
    }
}
