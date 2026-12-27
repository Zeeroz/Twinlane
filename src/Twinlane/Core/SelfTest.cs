using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Twinlane.Audio;
using Twinlane.Capture;
using Twinlane.Util;

namespace Twinlane.Core;

/// <summary>
/// Diagnostic sans NDI : <c>Twinlane.exe --selftest dossier</c>.
/// Capture l'écran principal via la chaîne GPU complète, reconvertit l'UYVY en PNG,
/// mesure la cadence et le coût CPU, et vérifie la capture audio.
/// </summary>
internal static class SelfTest
{
    public static int Run(string outDir)
    {
        Directory.CreateDirectory(outDir);
        var log = new StringBuilder();
        void L(string s) { log.AppendLine(s); }
        int code = 0;

        try
        {
            var displays = DisplayEnumerator.Enumerate();
            foreach (var d in displays) L("Écran : " + d.Label + " [" + d.DeviceName + "]");
            var primary = displays.First(d => d.IsPrimary);

            foreach (var target in new[] { 0, 720 })
            {
                using var cap = new DisplayCapturer(primary, target, true);
                L($"Capture {cap.SourceWidth}x{cap.SourceHeight} -> {cap.OutputWidth}x{cap.OutputHeight} sur {cap.AdapterName}");

                using var timer = new PrecisionTimer();
                var sw = Stopwatch.StartNew();
                var cpu0 = Process.GetCurrentProcess().TotalProcessorTime;
                int frames = 0;
                IntPtr lastData = IntPtr.Zero; int lastStride = 0;
                byte[]? snapshot = null;
                double period = Stopwatch.Frequency / 60.0, next = sw.ElapsedTicks;
                while (sw.Elapsed.TotalSeconds < 3)
                {
                    long now = sw.ElapsedTicks;
                    if (next > now) timer.Wait((long)(next - now));
                    next += period;
                    if (cap.Capture(out var data, out var stride))
                    {
                        frames++;
                        lastData = data; lastStride = stride;
                        if (frames == 90)
                        {
                            snapshot = new byte[stride * cap.OutputHeight];
                            Marshal.Copy(data, snapshot, 0, snapshot.Length);
                        }
                        cap.ReleaseOldest();
                    }
                }
                var cpu = (Process.GetCurrentProcess().TotalProcessorTime - cpu0).TotalSeconds;
                L($"  {frames / sw.Elapsed.TotalSeconds:0.0} i/s, CPU {cpu / sw.Elapsed.TotalSeconds / Environment.ProcessorCount * 100:0.00} % (total machine)");

                if (snapshot != null)
                {
                    var file = Path.Combine(outDir, $"capture_{(target == 0 ? "native" : target + "p")}.png");
                    SavePng(snapshot, lastStride, cap.OutputWidth, cap.OutputHeight, file);
                    L("  Image : " + file);
                }
                else { L("  ÉCHEC : aucune image"); code = 2; }
            }
        }
        catch (Exception ex) { L("ÉCHEC vidéo : " + ex); code = 1; }

        try
        {
            var dev = AudioDevices.Resolve(null, capture: false);
            if (dev == null) L("Audio : aucune sortie");
            else
            {
                using var src = new AudioCaptureSource(dev, loopback: true);
                L("Audio boucle : " + src.DeviceName);
                Thread.Sleep(500);
                var l = new float[480]; var r = new float[480];
                float peak = 0;
                for (int i = 0; i < 20; i++) { src.MixInto(l, r, 480); peak = Math.Max(peak, src.Peak); Thread.Sleep(10); }
                L($"  OK, crête {peak:0.000}" + (src.Error != null ? " erreur " + src.Error : ""));
            }
        }
        catch (Exception ex) { L("ÉCHEC audio : " + ex.Message); code = code == 0 ? 3 : code; }

        File.WriteAllText(Path.Combine(outDir, "selftest.txt"), log.ToString(), Encoding.UTF8);
        return code;
    }

    /// <summary>
    /// Diagnostic du lien audio : <c>Twinlane.exe --linktest dossier</c>.
    /// Joue un bip très faible, vérifie que la capture par processus l'entend en mode « inclure »
    /// et ne l'entend pas en mode « exclure » (anti-écho), puis fait tourner un PC de jeu et
    /// un PC de stream dans le même processus pour vérifier découverte, envoi et réception.
    /// </summary>
    public static int RunLink(string outDir)
    {
        Directory.CreateDirectory(outDir);
        var log = new StringBuilder();
        void L(string s) { log.AppendLine(s); }
        int code = 0;

        NAudio.Wave.WasapiOut? tone = null, tone2 = null;
        try
        {
            var dev = AudioDevices.Resolve(null, capture: false);
            if (dev != null)
            {
                tone = new NAudio.Wave.WasapiOut(dev, NAudio.CoreAudioApi.AudioClientShareMode.Shared, true, 50);
                tone.Init(new NAudio.Wave.SampleProviders.SampleToWaveProvider(
                    new NAudio.Wave.SampleProviders.SignalGenerator(48000, 2) { Frequency = 440, Gain = 0.02 }));
                tone.Play();
                L("Bip 440 Hz joué sur la sortie par défaut : " + dev.FriendlyName);

                // Second bip sur une autre sortie (comme VB-CABLE) : la capture par processus l'entend-elle ?
                var other = AudioDevices.List(capture: false).Skip(1).FirstOrDefault(d => d.Id != dev.ID);
                var otherDev = other == null ? null : AudioDevices.Resolve(other.Id, capture: false);
                if (otherDev != null)
                {
                    tone2 = new NAudio.Wave.WasapiOut(otherDev, NAudio.CoreAudioApi.AudioClientShareMode.Shared, true, 50);
                    tone2.Init(new NAudio.Wave.SampleProviders.SampleToWaveProvider(
                        new NAudio.Wave.SampleProviders.SignalGenerator(48000, 2) { Frequency = 880, Gain = 0.02 }));
                    tone2.Play();
                    L("Bip 880 Hz joué sur une autre sortie : " + otherDev.FriendlyName);
                }
            }

            foreach (var exclude in new[] { false, true })
            {
                if (!ProcessLoopbackCapture.TryCreate(Environment.ProcessId, exclude, out var cap, out var err))
                {
                    L($"Capture par processus ({(exclude ? "exclure" : "inclure")}) : ÉCHEC {err}");
                    code = 4;
                    continue;
                }
                long bytes = 0;
                cap!.DataAvailable += (_, e) => Interlocked.Add(ref bytes, e.BytesRecorded);
                using var src = new AudioCaptureSource(cap, "test");
                var l = new float[480]; var r = new float[480];
                float peak = 0;
                var samples = new System.Collections.Generic.List<float>();
                var sw = Stopwatch.StartNew();
                while (sw.Elapsed.TotalSeconds < 1.5)
                {
                    Array.Clear(l); Array.Clear(r);
                    src.MixInto(l, r, 480);
                    peak = Math.Max(peak, src.Peak);
                    samples.AddRange(l);
                    Thread.Sleep(10);
                }
                double tone440 = Goertzel(samples, 440), tone880 = Goertzel(samples, 880);
                L($"Capture par processus ({(exclude ? "exclure Twinlane" : "inclure Twinlane")}) : {Interlocked.Read(ref bytes)} octets, crête {peak:0.0000}, bip 440 Hz {tone440:0.0000}, bip 880 Hz {tone880:0.0000}");
                if (!exclude && tone440 < 0.005) { L("  ÉCHEC : le bip de Twinlane n'est pas entendu"); code = 5; }
                if (exclude && tone440 > 0.005) { L("  ÉCHEC : le bip de Twinlane est recapturé (écho)"); code = 5; }
            }
        }
        catch (Exception ex) { L("ÉCHEC capture : " + ex); code = 6; }
        finally { tone?.Stop(); tone?.Dispose(); tone2?.Stop(); tone2?.Dispose(); }

        try
        {
            using var gameDisc = new Link.LinkDiscovery { Role = PcRole.Game, WantsReturn = true };
            using var streamDisc = new Link.LinkDiscovery { Role = PcRole.Stream, WantsMic = true };
            // Vraies sorties audio (volume 0) pour exercer le tampon adaptatif.
            using var receiver = new Link.AudioLinkReceiver(Link.LinkDiscovery.AudioPort, AudioDevices.Resolve(null, capture: false), "test retour") { Volume = 0 };
            using var micReceiver = new Link.AudioLinkReceiver(Link.LinkDiscovery.MicPort, AudioDevices.Resolve(null, capture: false), "test micro") { Volume = 0 };
            using var sender = new Link.AudioLinkSender(streamDisc) { ExcludeSelf = true };
            sender.Start();
            Link.MicLinkSender? mic = null;
            string? micErr = null;
            try { mic = new Link.MicLinkSender(gameDisc, ""); } catch (Exception ex) { micErr = ex.Message; }
            Thread.Sleep(12000);
            L($"Retour : retard de réception {receiver.LatencyMs:0} ms, {receiver.Underruns} coupure(s) en 12 s");
            L($"Micro : retard de réception {micReceiver.LatencyMs:0} ms, {micReceiver.Underruns} coupure(s) en 12 s");
            L($"PC de jeu voit {gameDisc.Peers(PcRole.Stream).Count} PC de stream ; PC de stream voit {streamDisc.Peers(PcRole.Game).Count} PC de jeu");
            L($"Envoi vers : {string.Join(", ", sender.Targets)} ; exclut OBS : {sender.ExcludesObs} ; applis : {string.Join(", ", sender.CapturedApps)} ; erreur : {sender.Error ?? "aucune"}");
            L($"Réception : {(receiver.Receiving ? "OK" : "RIEN")} depuis {receiver.Source} ; erreur : {receiver.Error ?? "aucune"}");
            if (!receiver.Receiving) code = code == 0 ? 7 : code;

            if (mic == null) L("Micro vers le PC de stream : pas de micro (" + micErr + ")");
            else
            {
                L($"Micro « {mic.DeviceName} » envoyé à : {string.Join(", ", mic.Targets)} ; erreur : {mic.Error ?? "aucune"}");
                L($"Micro reçu côté PC de stream : {(micReceiver.Receiving ? "OK" : "RIEN")} ; erreur : {micReceiver.Error ?? "aucune"}");
                if (!micReceiver.Receiving) code = code == 0 ? 9 : code;
                mic.Dispose();
            }

            var cable = AudioDevices.FindVbCable();
            L("VB-CABLE : " + (cable?.FriendlyName ?? "non installé"));
            cable?.Dispose();

            // Choix des applications quand OBS et Twinlane sont à exclure ensemble.
            var pids = Link.AudioLinkSender.AudioSessionPids();
            var tree = ProcessTree.Snapshot();
            var picked = Link.AudioLinkSender.PickApps(pids, tree, new System.Collections.Generic.List<int> { Environment.ProcessId });
            L($"Sessions audio : {pids.Count} processus ; retenus sans Twinlane : {string.Join(", ", picked.Select(NameOfPid))}");
            if (picked.Contains(Environment.ProcessId)) { L("  ÉCHEC : Twinlane est retenu"); code = 10; }
        }
        catch (Exception ex) { L("ÉCHEC lien : " + ex); code = 8; }

        try
        {
            // Le service complet, tel que l'application l'utilise : la surveillance ne doit rien rouvrir sans raison.
            foreach (var role in new[] { PcRole.Game, PcRole.Stream })
            {
                using var service = new LinkService();
                service.Apply(new AppSettings { Role = role, ReturnAudio = true, ReturnVolume = 0, ForwardMic = false, ShareAudio = true, ReceiveMic = true, MicLinkVolume = 0 });
                Thread.Sleep(8000);
                L($"Service {role} : retour {service.IsReturnOn}, partage {service.IsSharing}, {service.Reopened} réouverture(s), {service.ReturnStatus ?? service.ShareStatus}");
                if (service.Reopened != 0) { L("  ÉCHEC : sortie audio rouverte en boucle"); code = code == 0 ? 11 : code; }
                // Bascule rapide des réglages, comme un utilisateur qui clique partout.
                var sw = Stopwatch.StartNew();
                for (int i = 0; i < 6; i++)
                    service.Apply(new AppSettings { Role = i % 2 == 0 ? PcRole.Stream : PcRole.Game, ReturnAudio = true, ReturnVolume = 0, ForwardMic = false, ShareAudio = true });
                L($"  6 changements de rôle en {sw.ElapsedMilliseconds} ms");
            }
        }
        catch (Exception ex) { L("ÉCHEC service : " + ex); code = 12; }

        File.WriteAllText(Path.Combine(outDir, "linktest.txt"), log.ToString(), Encoding.UTF8);
        return code;
    }

    /// <summary>
    /// Coût réel de l'envoi NDI : <c>Twinlane.exe --ndiperf dossier</c>.
    /// Un récepteur NDI tourne dans un autre processus (NDI n'encode que s'il y a un récepteur),
    /// et on mesure le CPU de ce processus seul, réglage par réglage.
    /// </summary>
    public static int RunNdiPerf(string outDir)
    {
        Directory.CreateDirectory(outDir);
        var log = new StringBuilder();
        void L(string s) { log.AppendLine(s); File.WriteAllText(Path.Combine(outDir, "ndiperf.txt"), log.ToString(), Encoding.UTF8); }
        if (!Ndi.NdiLib.TryInitialize()) { L("ÉCHEC : runtime NDI introuvable"); return 1; }
        L($"NDI {Ndi.NdiLib.Version} ; {Environment.ProcessorCount} threads CPU ; PID {Environment.ProcessId}");

        var display = DisplayEnumerator.Enumerate().First(d => d.IsPrimary);
        const int warmup = 4, measure = 10;
        var configs = new (int h, int fps, bool recv, bool gp)[] { (1080, 60, false, true), (1080, 60, true, false), (1080, 60, true, true), (720, 60, true, true), (0, 120, true, true) };
        var self = Process.GetCurrentProcess();

        foreach (var (h, fps, recv, gp) in configs)
        {
            var s = new AppSettings
            {
                TargetHeight = h, Fps = fps, SourceName = "Twinlane Mesure",
                SystemAudio = true, Microphone = false, SeparateMicSource = false, ShowCursor = true, GamePriority = gp,
            };
            StreamEngine.ApplyProcessPriority(gp);
            var engine = new StreamEngine();
            Process? child = null;
            try
            {
                engine.Start(s, display);
                if (recv)
                {
                    child = Process.Start(new ProcessStartInfo(Environment.ProcessPath!,
                        $"--ndirecv \"{engine.SourceFullName}\" {warmup + measure + 2} \"{outDir}\"") { UseShellExecute = false });
                }
                Thread.Sleep(warmup * 1000);
                self.Refresh();
                var cpu0 = self.TotalProcessorTime;
                long f0 = engine.FramesSent, k0 = engine.FramesSkipped;
                var t0 = DateTime.Now;
                var sw = Stopwatch.StartNew();
                Thread.Sleep(measure * 1000);
                self.Refresh();
                double secs = sw.Elapsed.TotalSeconds;
                double cores = (self.TotalProcessorTime - cpu0).TotalSeconds / secs;
                long frames = engine.FramesSent - f0, skipped = engine.FramesSkipped - k0;
                L($"{(h == 0 ? "natif" : h + "p")}{fps} {(recv ? "avec récepteur" : "sans récepteur")} [{t0:HH:mm:ss}-{DateTime.Now:HH:mm:ss}] : " +
                  $"{engine.OutputWidth}x{engine.OutputHeight}, {frames / secs:0.0} i/s dont {skipped / secs:0.0} non réencodées, " +
                  $"{engine.Connections} récepteur(s), priorité au jeu {(gp ? $"oui (GPU {engine.GpuPriority}, processus {self.PriorityClass})" : "non")}, CPU {cores * 100:0} % d'un cœur = {cores / Environment.ProcessorCount * 100:0.0} % de la machine" +
                  (engine.State == EngineState.Live ? "" : " ; état " + engine.State + " " + engine.StatusMessage));
            }
            catch (Exception ex) { L("ÉCHEC " + h + "p" + fps + " : " + ex.Message); }
            finally
            {
                engine.Stop();
                if (child != null) { child.WaitForExit(5000); if (!child.HasExited) child.Kill(); child.Dispose(); }
            }
            Thread.Sleep(1000);
        }
        return 0;
    }

    /// <summary>Processus récepteur de <see cref="RunNdiPerf"/>.</summary>
    public static int RunNdiReceiver(string source, int seconds, string outDir)
    {
        if (!Ndi.NdiLib.TryInitialize()) return 1;
        var sw = Stopwatch.StartNew();
        long frames = Ndi.NdiLib.ReceiveFor(source, TimeSpan.FromSeconds(seconds));
        var me = Process.GetCurrentProcess();
        double cores = me.TotalProcessorTime.TotalSeconds / sw.Elapsed.TotalSeconds;
        File.AppendAllText(Path.Combine(outDir, "ndirecv.txt"),
            $"{DateTime.Now:HH:mm:ss} récepteur : {frames} images en {sw.Elapsed.TotalSeconds:0} s, CPU moyen {cores * 100:0} % d'un cœur{Environment.NewLine}", Encoding.UTF8);
        return 0;
    }

    /// <summary>
    /// Diagnostic du pipeline Direct GPU : <c>Twinlane.exe --directtest dossier</c>.
    /// Capture en VRAM NV12 (ou génère une texture VRAM NV12 animée si la session est verrouillée),
    /// encode via Media Foundation matériel (NVENC/AMF/QSV) et mesure latence + CPU.
    /// </summary>
    public static int RunDirectTest(string outDir)
    {
        return System.Threading.Tasks.Task.Run(() => RunDirectTestMta(outDir)).GetAwaiter().GetResult();
    }

    private static int RunDirectTestMta(string outDir)
    {
        Directory.CreateDirectory(outDir);
        var log = new StringBuilder();
        void L(string s) { log.AppendLine(s); File.WriteAllText(Path.Combine(outDir, "directtest.txt"), log.ToString(), Encoding.UTF8); }
        int code = 0;

        try
        {
            var primary = DisplayEnumerator.Enumerate().First(d => d.IsPrimary);
            L($"Écran principal : {primary.Label} [{primary.DeviceName}]");

            foreach (var codec in new[] { Direct.DirectVideoCodec.H264, Direct.DirectVideoCodec.Hevc })
            {
                GpuDisplayCapturer? cap = null;
                Vortice.Direct3D11.ID3D11Device? synthDev = null;
                Vortice.Direct3D11.ID3D11DeviceContext? synthCtx = null;
                Vortice.Direct3D11.ID3D11Texture2D? synthNv12 = null;
                try
                {
                    Vortice.Direct3D11.ID3D11Device dev;
                    string adapterName;
                    int outW, outH;
                    try
                    {
                        cap = new GpuDisplayCapturer(primary, 1080, true, lowGpuPriority: false);
                        dev = cap.Device;
                        adapterName = cap.AdapterName;
                        outW = cap.OutputWidth;
                        outH = cap.OutputHeight;
                    }
                    catch (CaptureLostException)
                    {
                        // Session non interactive / verrouillée : teste l'encodeur matériel GPU sur une vraie texture NV12 1080p en VRAM.
                        using var fac = Vortice.DXGI.DXGI.CreateDXGIFactory1<Vortice.DXGI.IDXGIFactory1>();
                        Vortice.DXGI.IDXGIAdapter1? best = null;
                        for (uint i = 0; fac.EnumAdapters1(i, out var ad).Success; i++)
                        {
                            if (ad!.Description1.Description.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase)) { best = ad; break; }
                            best ??= ad;
                            if (best != ad) ad.Dispose();
                        }
                        adapterName = best?.Description1.Description ?? "GPU";
                        Vortice.Direct3D11.D3D11.D3D11CreateDevice(best, Vortice.Direct3D.DriverType.Unknown,
                            Vortice.Direct3D11.DeviceCreationFlags.BgraSupport | Vortice.Direct3D11.DeviceCreationFlags.VideoSupport,
                            new[] { Vortice.Direct3D.FeatureLevel.Level_11_1, Vortice.Direct3D.FeatureLevel.Level_11_0 },
                            out synthDev, out synthCtx).CheckError();
                        best?.Dispose();
                        using (var mt = synthDev!.QueryInterface<Vortice.Direct3D11.ID3D11Multithread>())
                            mt.SetMultithreadProtected(true);
                        outW = 1920; outH = 1080;
                        var nv12Data = new byte[outW * outH * 3 / 2];
                        for (int y = 0; y < outH; y++)
                            for (int x = 0; x < outW; x++)
                                nv12Data[y * outW + x] = (byte)(16 + ((x + y) & 0x7F));
                        Array.Fill(nv12Data, (byte)128, outW * outH, outW * outH / 2);
                        unsafe
                        {
                            fixed (byte* p = nv12Data)
                            {
                                synthNv12 = synthDev.CreateTexture2D(new Vortice.Direct3D11.Texture2DDescription
                                {
                                    Width = (uint)outW,
                                    Height = (uint)outH,
                                    MipLevels = 1,
                                    ArraySize = 1,
                                    Format = Vortice.DXGI.Format.NV12,
                                    SampleDescription = new Vortice.DXGI.SampleDescription(1, 0),
                                    Usage = Vortice.Direct3D11.ResourceUsage.Default,
                                    BindFlags = Vortice.Direct3D11.BindFlags.RenderTarget | Vortice.Direct3D11.BindFlags.ShaderResource,
                                }, new Vortice.Direct3D11.SubresourceData((IntPtr)p, (uint)outW));
                            }
                        }
                        dev = synthDev;
                        L($"  (DXGI verrouillé dans cette session -> test GPU synthétique NV12 1080p sur {adapterName})");
                    }

                    long framesOut = 0, keyFrames = 0, totalBytes = 0, totalEncodeUs = 0;
                    int minUs = int.MaxValue, maxUs = 0;
                    using var sampleFile = File.Create(Path.Combine(outDir, $"sample.{(codec == Direct.DirectVideoCodec.Hevc ? "h265" : "h264")}"));
                    using var enc = Direct.GpuEncoderFactory.Create(
                        dev, adapterName, outW, outH, 60, 80, codec,
                        (data, isKey, hasCfg, tsUs, encUs) =>
                        {
                            Interlocked.Increment(ref framesOut);
                            if (isKey) Interlocked.Increment(ref keyFrames);
                            Interlocked.Add(ref totalBytes, data.Length);
                            Interlocked.Add(ref totalEncodeUs, encUs);
                            if (encUs > 0) { minUs = Math.Min(minUs, encUs); maxUs = Math.Max(maxUs, encUs); }
                            sampleFile.Write(data);
                        });

                    using var timer = new PrecisionTimer();
                    var self = Process.GetCurrentProcess();
                    self.Refresh();
                    var cpu0 = self.TotalProcessorTime;
                    var sw = Stopwatch.StartNew();
                    double period = Stopwatch.Frequency / 60.0;
                    double next = sw.ElapsedTicks;

                    while (sw.Elapsed.TotalSeconds < 2.5)
                    {
                        long now = sw.ElapsedTicks;
                        if (cap != null)
                        {
                            uint waitMs = next > now ? (uint)Math.Clamp((next - now) * 1000 / Stopwatch.Frequency, 1, 16) : 1;
                            if (cap.CaptureNv12(waitMs, forceProduce: true, out var nv12, out _))
                                enc.EncodeTexture(nv12, sw.ElapsedTicks * 1_000_000L / Stopwatch.Frequency, forceKeyFrame: framesOut == 0);
                        }
                        else
                        {
                            if (next > now) timer.Wait((long)(next - now));
                            enc.EncodeTexture(synthNv12!, sw.ElapsedTicks * 1_000_000L / Stopwatch.Frequency, forceKeyFrame: framesOut == 0);
                        }
                        next += period;
                    }
                    Thread.Sleep(50);
                    self.Refresh();
                    double secs = sw.Elapsed.TotalSeconds;
                    double cpuPct = (self.TotalProcessorTime - cpu0).TotalSeconds / secs / Environment.ProcessorCount * 100.0;
                    double avgMs = framesOut > 0 ? (totalEncodeUs / (double)framesOut) / 1000.0 : 0;
                    double mbps = totalBytes * 8.0 / secs / 1_000_000.0;
                    L($"Codec {codec} ({enc.EncoderName}) : {outW}x{outH}, {framesOut} images ({framesOut / secs:0.0} i/s), " +
                      $"{keyFrames} IDR, encodage moy {avgMs:0.00} ms (min {(minUs == int.MaxValue ? 0 : minUs / 1000.0):0.00} / max {maxUs / 1000.0:0.00} ms), " +
                      $"{mbps:0.0} Mbps, CPU {cpuPct:0.00} %");
                    if (framesOut < 30) { L("  ÉCHEC : trop peu d'images encodées"); code = 2; }
                }
                catch (Exception ex)
                {
                    L($"Codec {codec} : indisponible ({ex.Message})");
                    if (codec == Direct.DirectVideoCodec.H264) code = 1;
                }
                finally
                {
                    cap?.Dispose();
                    synthNv12?.Dispose();
                    synthCtx?.Dispose();
                    synthDev?.Dispose();
                }
            }
        }
        catch (Exception ex) { L("ÉCHEC Direct : " + ex); code = 1; }
        return code;
    }

    private static string NameOfPid(int pid)
    {
        try { using var p = Process.GetProcessById(pid); return p.ProcessName; }
        catch { return pid.ToString(); }
    }

    /// <summary>Amplitude d'une fréquence dans le signal (algorithme de Goertzel).</summary>
    private static double Goertzel(System.Collections.Generic.List<float> samples, double freq)
    {
        double w = 2 * Math.PI * freq / 48000, coeff = 2 * Math.Cos(w), s1 = 0, s2 = 0;
        foreach (var x in samples) { double s0 = x + coeff * s1 - s2; s2 = s1; s1 = s0; }
        return samples.Count == 0 ? 0 : 2 * Math.Sqrt(Math.Max(0, s1 * s1 + s2 * s2 - coeff * s1 * s2)) / samples.Count;
    }

    /// <summary>UYVY (BT.709, plage limitée) → BGRA → PNG.</summary>
    private static void SavePng(byte[] uyvy, int stride, int w, int h, string path)
    {
        var bgra = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x += 2)
            {
                int s = y * stride + x * 2;
                float u = uyvy[s] - 128f, y0 = uyvy[s + 1] - 16f, v = uyvy[s + 2] - 128f, y1 = uyvy[s + 3] - 16f;
                Put(bgra, (y * w + x) * 4, y0, u, v);
                Put(bgra, (y * w + x + 1) * 4, y1, u, v);
            }
        }
        var bmp = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgra32, null, bgra, w * 4);
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(bmp));
        using var fs = File.Create(path);
        enc.Save(fs);
    }

    private static void Put(byte[] dst, int o, float y, float u, float v)
    {
        float yy = 1.164384f * y;
        dst[o + 2] = Clamp(yy + 1.792741f * v);
        dst[o + 1] = Clamp(yy - 0.213249f * u - 0.532909f * v);
        dst[o] = Clamp(yy + 2.112402f * u);
        dst[o + 3] = 255;
    }

    private static byte Clamp(float f) => (byte)Math.Clamp((int)(f + 0.5f), 0, 255);
}
