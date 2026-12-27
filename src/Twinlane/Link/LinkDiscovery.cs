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
public sealed record LinkPeer(string InstanceId, string Machine, PcRole Role, bool WantsReturn, bool WantsMic, IPAddress Address, DateTime LastSeenUtc, bool StreamActive = false, bool WantsGameAudio = false);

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
    private static readonly TimeSpan Expiry = TimeSpan.FromSeconds(4);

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
                bool looksVirtual = IsVirtualAdapter(nic);

                foreach (var ua in props.UnicastAddresses)
                {
                    if (ua.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                    var bytes = ua.Address.GetAddressBytes();
                    bool isApipa = bytes[0] == 169 && bytes[1] == 254;
                    string ip = ua.Address.ToString();

                    int score = 0;
                    if (hasGateway) score += 100;
                    if (!looksVirtual) score += 50;
                    if (nic.NetworkInterfaceType == NetworkInterfaceType.Ethernet) score += 20;
                    else if (nic.NetworkInterfaceType == NetworkInterfaceType.Wireless80211) score += 10;
                    if (isApipa) score -= 40;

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

    private void WriteGamePeerHint(string ip, int port)
    {
        string content = $"{ip}:{port}";
        if (string.Equals(content, _lastWrittenPeerHint, StringComparison.Ordinal)) return;
        _lastWrittenPeerHint = content;
        try
        {
            System.IO.Directory.CreateDirectory(AppSettings.Folder);
            System.IO.File.WriteAllText(System.IO.Path.Combine(AppSettings.Folder, "game-peer.txt"), content);
        }
        catch { /* ignoré */ }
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
                if (!_peers.ContainsKey(peer.InstanceId))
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
                    WriteGamePeerHint(from.Address.ToString(), port);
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
    }

    private static List<(IPAddress LocalIp, IPAddress SubnetBroadcast)> ActiveIpv4Interfaces()
    {
        var list = new List<(IPAddress, IPAddress)>();
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up || nic.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                continue;
            foreach (var ua in nic.GetIPProperties().UnicastAddresses)
            {
                if (ua.Address.AddressFamily != AddressFamily.InterNetwork || ua.IPv4Mask == null) continue;
                var ip = ua.Address.GetAddressBytes();
                var mask = ua.IPv4Mask.GetAddressBytes();
                var bc = new byte[4];
                for (int i = 0; i < 4; i++) bc[i] = (byte)(ip[i] | ~mask[i]);
                list.Add((ua.Address, new IPAddress(bc)));
            }
        }
        return list;
    }

    public void Dispose()
    {
        _running = false;
        _rx.Close();
        _loopTx.Close();
    }
}
