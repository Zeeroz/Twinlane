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
