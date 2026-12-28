// Tests du lissage audio et du choix d'adresse du plugin OBS (aucune dépendance Windows).
#include "../../src/Twinlane.ObsPlugin/audio_smoother.hpp"
#include "../../src/Twinlane.ObsPlugin/peer_address.hpp"

#include <cmath>
#include <cstdio>
#include <cstdlib>
#include <random>
#include <vector>

using twinlane::AudioSmoother;
using twinlane::StickyAddress;

static int g_failures = 0;
static void check(bool ok, const char *what) {
    std::printf("%s %s\n", ok ? "OK   " : "ECHEC", what);
    if (!ok) g_failures++;
}

struct Result {
    uint64_t resyncs = 0, concealed = 0, holes = 0;
    int worstJump = 0;
    double worstLagMs = 0;
};

// Joue une sinusoïde de 440 Hz pendant `seconds` ; ppm = dérive de l'horloge de l'émetteur.
static Result run(double seconds, double ppm, double jitterMs, double loss, unsigned seed) {
    constexpr uint32_t N = 240;
    std::mt19937 rng(seed);
    std::uniform_real_distribution<double> uni(0, 1);
    AudioSmoother sm;
    Result r;
    std::vector<int16_t> pcm(N * 2);
    uint64_t expectedTs = 0;
    int prev = 0;
    bool started = false;
    const auto blocks = static_cast<uint32_t>(seconds * 200);
    double lastArrival = 0;
    for (uint32_t b = 0; b < blocks; ++b) {
        for (uint32_t i = 0; i < N; ++i) {
            const double t = (static_cast<double>(b) * N + i) / 48000.0;
            pcm[i * 2] = pcm[i * 2 + 1] = static_cast<int16_t>(16000 * std::sin(t * 2 * 3.14159265358979 * 440));
        }
        double arrival = 1e9 + b * 5e6 * (1 + ppm * 1e-6) + uni(rng) * jitterMs * 1e6;
        if (arrival < lastArrival) arrival = lastArrival; // l'ordre est conservé
        lastArrival = arrival;
        if (b > 10 && uni(rng) < loss) continue;
        sm.push(b, reinterpret_cast<const uint8_t *>(pcm.data()), N, static_cast<uint64_t>(arrival),
                [&](const int16_t *p, uint32_t frames, uint64_t ts) {
                    if (started && ts != expectedTs) r.holes++;
                    for (uint32_t i = 0; i < frames; ++i) {
                        if (started) r.worstJump = std::max(r.worstJump, std::abs(p[i * 2] - prev));
                        prev = p[i * 2];
                        started = true;
                    }
                    expectedTs = ts + static_cast<uint64_t>(frames) * 1000000000ULL / 48000;
                });
        if (b > 2000) r.worstLagMs = std::max(r.worstLagMs, std::abs(arrival - static_cast<double>(expectedTs)) / 1e6);
    }
    r.resyncs = sm.resyncs();
    r.concealed = sm.concealed();
    return r;
}

int main() {
    // Pente maximale de la sinusoïde : 16000 * 2π * 440 / 48000 = 922 par trame.
    Result clean = run(60, 0, 1, 0, 1);
    check(clean.resyncs == 0 && clean.holes == 0 && clean.worstJump < 1000, "reseau propre : flux continu");

    for (double ppm : {100.0, -100.0, 200.0, -200.0}) {
        Result d = run(3 * 3600, ppm, 3, 0, 2);
        std::printf("      derive %.0f ppm sur 3 h : %llu recalage(s), %llu trou(s), ecart max %.1f ms, saut max %d\n", ppm,
                    (unsigned long long)d.resyncs, (unsigned long long)d.holes, d.worstLagMs, d.worstJump);
        check(d.resyncs == 0 && d.holes == 0 && d.worstLagMs < 20 && d.worstJump < 1000, "derive d'horloge corrigee sans saut");
    }

    Result lossy = run(600, 50, 8, 0.02, 3);
    std::printf("      2 %% de pertes : %llu blocs combles, saut max %d\n", (unsigned long long)lossy.concealed, lossy.worstJump);
    check(lossy.resyncs == 0 && lossy.holes == 0 && lossy.concealed > 1500, "pertes : aucun trou dans l'horodatage");
    check(lossy.worstJump < 3000, "pertes : pas de clic");

    // Redémarrage du direct, doublons et valeurs absurdes.
    {
        AudioSmoother sm;
        std::vector<uint8_t> pcm(AudioSmoother::kMaxFrames * 4 + 64, 1);
        int n = 0;
        auto count = [&](const int16_t *, uint32_t, uint64_t) { n++; };
        for (uint32_t i = 100000; i < 100010; ++i) sm.push(i, pcm.data(), 240, 1000000000ULL + (i - 100000) * 5000000ULL, count);
        sm.push(100009, pcm.data(), 240, 1050000000ULL, count);
        check(n == 10, "doublon ignore");
        sm.push(1, pcm.data(), 240, 1055000000ULL, count);
        check(n == 11, "nouvelle numerotation acceptee");
        sm.push(2, pcm.data(), 0, 1060000000ULL, count);
        sm.push(3, pcm.data(), 60000, 1060000000ULL, count);
        sm.push(4, nullptr, 240, 1060000000ULL, count);
        check(n == 11, "blocs invalides ignores");
        sm.push(5, pcm.data(), 240, 9000000000ULL, count);
        check(sm.resyncs() == 1, "longue coupure : un seul recalage");
        std::mt19937 rng(7);
        for (int i = 0; i < 300000; ++i) sm.push(rng(), pcm.data(), rng() % 1100, (static_cast<uint64_t>(rng()) << 8) | 1, count);
        check(true, "300 000 blocs aleatoires sans erreur");
    }

    // Un PC annoncé par deux cartes réseau garde son adresse, et en change si la première se tait.
    {
        StickyAddress a;
        auto t = StickyAddress::Clock::now();
        int changes = 0;
        for (int i = 0; i < 60; ++i) {
            changes += a.update("192.168.1.10", t);
            changes += a.update("192.168.1.77", t);
            t += std::chrono::seconds(1);
        }
        check(changes == 1 && a.ip == "192.168.1.10", "deux cartes reseau : adresse stable");
        for (int i = 0; i < 6; ++i) {
            changes += a.update("192.168.1.77", t);
            t += std::chrono::seconds(1);
        }
        check(changes == 2 && a.ip == "192.168.1.77", "carte debranchee : bascule sur l'autre");
    }

    std::printf(g_failures ? "%d echec(s)\n" : "Lissage audio : OK\n", g_failures);
    return g_failures ? 1 : 0;
}
