using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using Twinlane.Audio;
using Twinlane.Capture;
using Twinlane.Direct;
using Twinlane.Link;
using Twinlane.Util;

namespace Twinlane.Core;

/// <summary>
/// Tests réseau sans écran, carte graphique ni carte son : <c>Twinlane.exe --nettest dossier</c> (aussi lancés par la CI).
/// Tout passe par la boucle locale.
/// </summary>
internal static class NetTest
{
    private static readonly StringBuilder Report = new();
    private static int _failures;

    private static void Check(bool ok, string what)
    {
        Report.AppendLine((ok ? "OK    " : "ÉCHEC ") + what);
        if (!ok) _failures++;
    }

    public static int Run(string outDir)
    {
        Directory.CreateDirectory(outDir);
        foreach (var (name, test) in new (string, Action)[]
                 {
                     ("Débit adaptatif", TestBitrate),
                     ("Renvoi des paquets", TestResend),
                     ("Port occupé", TestPortInUse),
                     ("Pertes audio", TestAudioLoss),
                     ("Récepteurs qui vont et viennent", TestSubscriberChurn),
                     ("PC à plusieurs cartes réseau", TestAddress),
                     ("Réglages abîmés", TestSettings),
                     ("Écrans renumérotés", TestDisplays),
                     ("Veille et relance", TestPower),
                 })
        {
            Report.AppendLine("— " + name);
            try { test(); }
            catch (Exception ex) { Check(false, name + " : " + ex); }
        }
        Report.AppendLine(_failures == 0 ? "Tests réseau : OK" : $"{_failures} échec(s)");
        File.WriteAllText(Path.Combine(outDir, "nettest.txt"), Report.ToString(), Encoding.UTF8);
        return _failures == 0 ? 0 : 1;
    }

    private static void TestBitrate()
    {
        var c = new BitrateController(80);
        for (int i = 0; i < 60; i++) c.Update(7000, 0, 0);
        Check(c.CurrentMbps == 80, "reste au réglage sur un réseau propre");
        c.Settle();
        Check(c.Update(7000, 0, 6) == null, "ignore les images clés demandées à la connexion");
        for (int i = 0; i < 40; i++) c.Update(7000, 700, 0);
        Check(c.CurrentMbps == 20, $"descend jusqu'au plancher avec 10 % de pertes ({c.CurrentMbps})");
        int seconds = 0;
        while (c.CurrentMbps < 80 && seconds < 600) { c.Update(7000, 0, 0); seconds++; }
        Check(c.CurrentMbps == 80 && seconds is > 60 and < 200, $"remonte doucement jusqu'au réglage ({seconds} s)");
        var low = new BitrateController(10);
        for (int i = 0; i < 20; i++) low.Update(1000, 500, 5);
        Check(low.CurrentMbps == 10, "ne descend jamais sous 10 Mb/s");
    }

    private static int FreePort()
    {
        using var s = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        s.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        return ((IPEndPoint)s.LocalEndPoint!).Port;
    }

    private static byte[] Control(DirectPacketType type, uint frameId = 0, ushort[]? entries = null)
    {
        var p = new byte[DirectProtocol.HeaderSize + (entries?.Length ?? 0) * 2];
        DirectProtocol.WriteHeader(p, type, 0, DirectVideoCodec.H264, frameId, (ushort)(entries?.Length ?? 0), 0, 0);
        for (int i = 0; i < (entries?.Length ?? 0); i++)
            BinaryPrimitives.WriteUInt16LittleEndian(p.AsSpan(DirectProtocol.HeaderSize + i * 2), entries![i]);
        return p;
    }

    private static Dictionary<int, byte[]> ReceiveChunks(Socket rx, uint frame, out byte session, int quietMs = 150)
    {
        var got = new Dictionary<int, byte[]>();
        var buf = new byte[2048];
        session = 0;
        rx.ReceiveTimeout = quietMs;
        while (true)
        {
            int n;
            try { n = rx.Receive(buf); } catch (SocketException) { return got; }
            if (!DirectProtocol.TryReadHeader(buf.AsSpan(0, n), out var type, out _, out _, out var id, out var idx, out _, out _)) continue;
            if (type != DirectPacketType.VideoChunk || id != frame) continue;
            session = buf[7];
            got[idx] = buf.AsSpan(DirectProtocol.HeaderSize, n - DirectProtocol.HeaderSize).ToArray();
        }
    }

    private static void TestResend()
    {
        int port = FreePort();
        using var sender = new DirectVideoSender(port, IPAddress.Loopback);
        using var rx = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp) { ReceiveBufferSize = 4 << 20 };
        rx.Connect(new IPEndPoint(IPAddress.Loopback, port));

        // Sans abonnement, aucune demande de renvoi n'est honorée.
        rx.Send(Control(DirectPacketType.Nack, 1));
        rx.Send(Control(DirectPacketType.Subscribe));
        for (int i = 0; i < 100 && !sender.HasSubscribers; i++) Thread.Sleep(10);
        Check(sender.HasSubscribers, "abonnement");
        Check(sender.ConsumeIdrRequest(), "image clé demandée pour le nouveau récepteur");

        var image = new byte[200_000];
        new Random(5).NextBytes(image);
        sender.SendEncodedFrame(image, true, true, DirectVideoCodec.H264, 123);
        var chunks = ReceiveChunks(rx, 1, out byte session);
        int total = (image.Length + DirectProtocol.MaxChunkPayload - 1) / DirectProtocol.MaxChunkPayload;
        Check(chunks.Count == total, $"image complète ({chunks.Count}/{total})");
        Check(session != 0, "numéro de session présent");

        ushort[] lost = { 0, 7, 77, (ushort)(total - 1) };
        rx.Send(Control(DirectPacketType.Nack, 1, lost));
        var again = ReceiveChunks(rx, 1, out byte session2);
        Check(again.Keys.OrderBy(k => k).SequenceEqual(lost.Select(l => (int)l)), "seuls les paquets demandés sont renvoyés");
        Check(again.All(kv => kv.Value.AsSpan().SequenceEqual(chunks[kv.Key])), "contenu identique");
        Check(session2 == session, "même session");

        rx.Send(Control(DirectPacketType.Nack, 1));
        var whole = ReceiveChunks(rx, 1, out _);
        Check(whole.OrderBy(k => k.Key).SelectMany(k => k.Value).SequenceEqual(image), "image entière renvoyée à l'identique");

        // Demandes absurdes : ignorées, le serveur continue.
        rx.Send(Control(DirectPacketType.Nack, 1, new ushort[] { 60000 }));
        rx.Send(Control(DirectPacketType.Nack, 999));
        var liar = Control(DirectPacketType.Nack, 1);
        BinaryPrimitives.WriteUInt16LittleEndian(liar.AsSpan(12), 5000);
        rx.Send(liar);
        rx.Send(new byte[3]);
        Check(ReceiveChunks(rx, 1, out _).Count == 0, "demandes invalides ignorées");

        for (int i = 0; i < 40; i++) sender.SendEncodedFrame(image.AsSpan(0, 2000), false, false, DirectVideoCodec.H264, i);
        ReceiveChunks(rx, 41, out _);
        rx.Send(Control(DirectPacketType.Nack, 1));
        Check(ReceiveChunks(rx, 1, out _).Count == 0, "image trop ancienne non renvoyée");

        // Plafond : un récepteur en détresse ne peut pas noyer le réseau.
        long before = sender.ChunksResent;
        sender.SendEncodedFrame(image, false, false, DirectVideoCodec.H264, 1);
        for (int i = 0; i < 200; i++) rx.Send(Control(DirectPacketType.Nack, 42));
        Thread.Sleep(60);
        long burst = sender.ChunksResent - before;
        Check(burst is > 0 and <= 3000, $"renvois plafonnés ({burst} paquets pour {200 * total} demandés)");
    }

    private static void TestPortInUse()
    {
        int port = FreePort();
        using var a = new DirectVideoSender(port, IPAddress.Loopback);
        bool refused = false;
        try { using var b = new DirectVideoSender(port, IPAddress.Loopback); }
        catch (InvalidOperationException ex) { refused = ex.Message.Contains(port.ToString()); }
        Check(refused, "second serveur sur le même port refusé avec un message clair");
        a.Dispose();
        using var c = new DirectVideoSender(port, IPAddress.Loopback);
        Check(true, "port réutilisable aussitôt après l'arrêt");
    }

    /// <summary>Des récepteurs expirent pendant que d'autres s'abonnent : chaque nouveau doit recevoir la vidéo.</summary>
    private static void TestSubscriberChurn()
    {
        int port = FreePort();
        using var sender = new DirectVideoSender(port, IPAddress.Loopback);
        var server = new IPEndPoint(IPAddress.Loopback, port);
        var subscribe = Control(DirectPacketType.Subscribe);
        Socket Join()
        {
            var s = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            s.Connect(server);
            s.Send(subscribe);
            return s;
        }

        var old = Enumerable.Range(0, 20).Select(_ => { Thread.Sleep(50); return Join(); }).ToList();
        bool stop = false;
        var readers = Enumerable.Range(0, 3).Select(_ => new Thread(() => { while (!Volatile.Read(ref stop)) _ = sender.SubscriberCount; }) { IsBackground = true }).ToList();
        readers.ForEach(t => t.Start());
        Thread.Sleep(3400);
        var fresh = Enumerable.Range(0, 60).Select(_ => { Thread.Sleep(40); return Join(); }).ToList(); // pendant toute l'expiration des anciens
        Thread.Sleep(300);
        Volatile.Write(ref stop, true);

        int count = sender.SubscriberCount;
        sender.SendEncodedFrame(new byte[500], true, true, DirectVideoCodec.H264, 1);
        int served = fresh.Count(s => ReceiveChunks(s, 1, out _, 50).Count == 1);
        Check(served == fresh.Count, $"tous les nouveaux récepteurs ont la vidéo ({served}/{fresh.Count}, {count} abonnés)");
        foreach (var s in old.Concat(fresh)) s.Dispose();
    }

    private static void TestAddress()
    {
        var t = DateTime.UtcNow;
        LinkPeer From(string ip, DateTime at) => new("id", "PC", PcRole.Game, false, false, IPAddress.Parse(ip), at);
        LinkPeer? known = null;
        int changes = 0;
        for (int i = 0; i < 60; i++, t = t.AddSeconds(1))
            foreach (var ip in new[] { "192.168.1.10", "192.168.1.77" })
            {
                var next = LinkDiscovery.KeepAddress(known, From(ip, t));
                if (known != null && !next.Address.Equals(known.Address)) changes++;
                known = next;
            }
        Check(changes == 0 && known!.Address.ToString() == "192.168.1.10", $"adresse stable ({changes} changement(s))");
        Check(known!.LastSeenUtc == t.AddSeconds(-1), "le PC reste vu à chaque annonce");
        for (int i = 0; i < 6; i++, t = t.AddSeconds(1)) known = LinkDiscovery.KeepAddress(known, From("192.168.1.77", t));
        Check(known!.Address.ToString() == "192.168.1.77", "câble débranché : passe sur l'autre carte");
    }

    private static void TestSettings()
    {
        var dir = Path.Combine(Path.GetTempPath(), "twinlane-nettest-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string path = Path.Combine(dir, "settings.json");
            Check(AppSettings.LoadFrom(path).Fps == 60, "premier lancement : valeurs par défaut");
            new AppSettings { Fps = 120, Role = PcRole.Stream, SystemVolume = 0.5 }.SaveTo(path);
            var s = AppSettings.LoadFrom(path);
            Check(s.Fps == 120 && s.Role == PcRole.Stream && s.SystemVolume == 0.5, "enregistrement puis lecture");
            foreach (var broken in new[] { "", "{ \"Fps\": 1", new string('\0', 800), "null" })
            {
                File.WriteAllText(path, broken);
                Check(AppSettings.LoadFrom(path).Fps == 120, $"fichier abîmé ({broken.Length} octets) : dernière copie reprise");
            }
            File.WriteAllText(path, "{\"Fps\":100000,\"Role\":42,\"DirectCodec\":99,\"SystemVolume\":1e300,\"SourceName\":null,\"CapturedApps\":null,\"DirectPort\":-5,\"TargetHeight\":-1}");
            s = AppSettings.LoadFrom(path);
            Check(s.Fps == 240 && s.Role == PcRole.Game && s.DirectCodec == DirectVideoCodec.H264 && s.SystemVolume == 2 &&
                  s.SourceName == "Twinlane" && s.CapturedApps == "" && s.DirectPort == DirectProtocol.DefaultPort && s.TargetHeight == 1080,
                "valeurs impossibles corrigées");
        }
        finally { Directory.Delete(dir, true); }
    }

    private static void TestDisplays()
    {
        static DisplayInfo D(string dev, string name) => new(dev, name, "GPU", 1, 0, 0, 1920, 1080, false);
        var two = new[] { D("D1", "DELL"), D("D2", "LG") };
        Check(DisplayEnumerator.Match(two, "D2", "LG")?.DeviceName == "D2", "écran inchangé");
        Check(DisplayEnumerator.Match(two, "D1", "LG")?.DeviceName == "D2", "écrans renumérotés : suit le moniteur");
        Check(DisplayEnumerator.Match(two, "D1", "")?.DeviceName == "D1", "anciens réglages sans nom de moniteur");
        Check(DisplayEnumerator.Match(two, "D1", "ACER")?.DeviceName == "D1", "moniteur remplacé");
        Check(DisplayEnumerator.Match(two, "D3", "ACER") == null, "écran absent : aucun autre choisi à sa place");
        Check(DisplayEnumerator.Match(new[] { D("D1", "LG"), D("D2", "LG") }, "D3", "LG") == null, "deux moniteurs identiques : pas de pari");
    }

    private static void TestPower()
    {
        using (var awake = new KeepAwake("test"))
        {
            awake.Set(true);
            Check(awake.Active, "veille bloquée pendant un direct regardé");
            awake.Set(false);
            Check(!awake.Active, "veille rendue ensuite");
        }
        var hour = TimeSpan.FromHours(1);
        Check(CrashGuard.IsCrash(0xC0000005, hour) && CrashGuard.IsCrash(0xE0434352, hour), "plantage reconnu");
        Check(!CrashGuard.IsCrash(0, hour) && !CrashGuard.IsCrash(1, hour), "fermeture normale ou forcée : pas de relance");
        Check(!CrashGuard.IsCrash(0xC0000005, TimeSpan.FromSeconds(5)), "plantage au démarrage : pas de boucle");
    }

    /// <summary>Envoie une sinusoïde avec des pertes et vérifie la continuité du son rendu.</summary>
    private static void TestAudioLoss()
    {
        int port = FreePort();
        using var rx = new AudioLinkReceiver(port, null, "test audio");
        using var tx = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        var to = new IPEndPoint(IPAddress.Loopback, port);
        var packet = new byte[AudioPacket.Size];
        var output = new List<float>();
        var buf = new byte[AudioPacket.Frames * 8];
        const int Total = 400;

        void Send(int seq)
        {
            AudioPacket.WriteHeader(packet, (uint)seq, AudioPacket.Frames);
            for (int i = 0; i < AudioPacket.Frames; i++)
            {
                float v = 0.5f * MathF.Sin((seq * AudioPacket.Frames + i) * 2 * MathF.PI * 440 / 48000);
                AudioPacket.WriteFrame(packet, i, v, v);
            }
            tx.SendTo(packet, to);
        }

        long sent = 0;
        for (int i = 0; i < Total; i++)
        {
            bool lost = i > 50 && (i % 40 == 0 || i % 100 == 61 || i % 100 == 62);
            if (!lost)
            {
                Send(i);
                sent++;
                if (i % 33 == 0) Send(i); // doublon
            }
            var wait = Stopwatch.StartNew();
            while (rx.PacketsReceived < sent && wait.ElapsedMilliseconds < 200) Thread.Yield();
            rx.Read(buf, 0, buf.Length);
            for (int f = 0; f < AudioPacket.Frames; f++) output.Add(BitConverter.ToSingle(buf, f * 8));
        }

        int expectedLost = Enumerable.Range(0, Total).Count(i => i > 50 && (i % 40 == 0 || i % 100 == 61 || i % 100 == 62));
        // Les pertes de fin de série ne sont comblées qu'au paquet suivant.
        Check(rx.Concealed >= expectedLost - 1, $"{rx.Concealed}/{expectedLost} paquets perdus masqués");
        Check(rx.Underruns == 0, $"aucune coupure ({rx.Underruns})");

        // Un clic = un saut bien plus grand que la pente maximale de la sinusoïde (0,029 par échantillon).
        float worst = 0;
        int start = output.FindIndex(v => v != 0) + 100;
        for (int i = start + 1; i < output.Count; i++) worst = Math.Max(worst, Math.Abs(output[i] - output[i - 1]));
        Check(worst < 0.08f, $"pas de clic (plus grand saut {worst:0.000})");
    }

    /// <summary>
    /// Vrai direct sur la boucle locale pour les essais de bout en bout :
    /// <c>Twinlane.exe --directserve port secondes dossier [H264|Hevc|Av1] [hauteur]</c>. L'écran n'est ni enregistré ni envoyé hors du PC.
    /// </summary>
    public static int RunServe(int port, int seconds, string outDir, DirectVideoCodec codec = DirectVideoCodec.H264, int height = 1080)
    {
        Directory.CreateDirectory(outDir);
        var log = new StringBuilder();
        using var engine = new StreamEngine { BindAddress = IPAddress.Loopback };
        engine.StateChanged += (st, msg) => { lock (log) log.AppendLine($"état {st} {msg}"); };
        try
        {
            var s = new AppSettings { TargetHeight = height, DirectCodec = codec, Fps = 60, DirectPort = port, DirectBitrateMbps = 80, SystemAudio = false, Microphone = false, GamePriority = false };
            engine.Start(s, DisplayEnumerator.Enumerate().First(d => d.IsPrimary));
            for (int i = 0; i < seconds; i++)
            {
                Thread.Sleep(1000);
                lock (log) log.AppendLine($"{i + 1,3} s : {engine.State}, {engine.FramesSent} images, {engine.CurrentBitrateMbps} Mb/s, {engine.Connections} récepteur(s), {engine.ChunksResent} renvois, {engine.EncoderName}");
            }
        }
        catch (Exception ex) { log.AppendLine("ÉCHEC " + ex); return 1; }
        finally { File.WriteAllText(Path.Combine(outDir, "directserve.txt"), log.ToString(), Encoding.UTF8); }
        return 0;
    }
}
