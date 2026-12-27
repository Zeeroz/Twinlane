// Tests du réassemblage des images reçues en UDP (plugin OBS et caméra virtuelle).
// Lancés par build.ps1 et par la CI ; aucun réseau, GPU ni OBS nécessaire.
#include "../../src/Twinlane.ObsPlugin/frame_assembler.hpp"

#include <algorithm>
#include <cstdio>
#include <deque>
#include <memory>
#include <random>

using namespace twinlane;

static int g_failures = 0;
static const char *g_test = "";
#define CHECK(cond)                                                                  \
    do {                                                                             \
        if (!(cond)) {                                                               \
            std::printf("ECHEC %s (ligne %d) : %s\n", g_test, __LINE__, #cond);      \
            ++g_failures;                                                            \
        }                                                                            \
    } while (0)

struct Packet {
    FlPacketHeader hdr{};
    std::vector<uint8_t> body;
};

static uint8_t pattern(uint32_t id, size_t pos) { return static_cast<uint8_t>(id * 31u + pos * 7u + (pos >> 8)); }

static std::vector<Packet> makeFrame(uint32_t id, uint16_t chunks, bool key, uint8_t session = 7, size_t lastLen = 100) {
    std::vector<Packet> out;
    for (uint16_t i = 0; i < chunks; ++i) {
        Packet p;
        p.hdr.magic = kFlMagic;
        p.hdr.flags = key ? kFlFlagKeyFrame : 0;
        p.hdr.codec = 1;
        p.hdr.reserved = session;
        p.hdr.frameId = id;
        p.hdr.chunkIdx = i;
        p.hdr.chunkCount = chunks;
        p.body.resize(i + 1 < chunks ? kFlMaxChunkPayload : lastLen);
        for (size_t b = 0; b < p.body.size(); ++b) p.body[b] = pattern(id, static_cast<size_t>(i) * kFlMaxChunkPayload + b);
        out.push_back(std::move(p));
    }
    return out;
}

static bool push(FrameAssembler &a, const Packet &p, int64_t t) { return a.push(p.hdr, p.body.data(), p.body.size(), t); }

static bool intact(const FrameAssembler::Frame &f, uint16_t chunks, size_t lastLen = 100) {
    if (f.size != static_cast<size_t>(chunks - 1) * kFlMaxChunkPayload + lastLen) return false;
    for (size_t b = 0; b < f.size; ++b)
        if (f.data[b] != pattern(f.id, b)) return false;
    return true;
}

static void testInOrder() {
    g_test = "ordre normal";
    auto a = std::make_unique<FrameAssembler>();
    FrameAssembler::Frame f;
    CHECK(a->needKeyFrame());
    for (uint32_t id = 1; id <= 100; ++id) {
        for (auto &p : makeFrame(id, 5, id == 1)) push(*a, p, id * 16000);
        CHECK(a->pop(f, id * 16000));
        CHECK(f.id == id && intact(f, 5));
        CHECK(!a->pop(f, id * 16000));
    }
    CHECK(a->framesLost() == 0);
    CHECK(!a->hasPending());
}

static void testReorderAndDuplicates() {
    g_test = "desordre et doublons";
    auto a = std::make_unique<FrameAssembler>();
    FrameAssembler::Frame f;
    std::mt19937 rng(1);
    for (auto &p : makeFrame(1, 3, true)) push(*a, p, 0);
    CHECK(a->pop(f, 0));
    std::vector<Packet> all;
    for (uint32_t id = 2; id <= 6; ++id)
        for (auto &p : makeFrame(id, 9, false)) { all.push_back(p); all.push_back(p); }
    std::shuffle(all.begin(), all.end(), rng);
    uint32_t expect = 2;
    for (auto &p : all) {
        push(*a, p, 100);
        while (a->pop(f, 100)) { CHECK(f.id == expect && intact(f, 9)); ++expect; }
    }
    CHECK(expect == 7);
    CHECK(a->framesLost() == 0);
}

static void testNackRecovers() {
    g_test = "renvoi des paquets perdus";
    auto a = std::make_unique<FrameAssembler>();
    FrameAssembler::Frame f;
    for (auto &p : makeFrame(1, 3, true)) push(*a, p, 0);
    CHECK(a->pop(f, 0));
    auto two = makeFrame(2, 10, false);
    for (auto &p : two) if (p.hdr.chunkIdx != 4 && p.hdr.chunkIdx != 9) push(*a, p, 1000);
    // L'image 3 est entièrement perdue, l'image 4 arrive.
    for (auto &p : makeFrame(4, 2, false)) push(*a, p, 1000);
    std::vector<FrameAssembler::Nack> n;
    a->collectNacks(1500, n);
    CHECK(n.empty()); // trop tôt : simple désordre possible
    a->collectNacks(4000, n);
    CHECK(n.size() == 2);
    if (n.size() == 2) {
        CHECK(n[0].frameId == 2 && n[0].chunks == (std::vector<uint16_t>{4, 9}));
        CHECK(n[1].frameId == 3 && n[1].chunks.empty());
    }
    n.clear();
    a->collectNacks(5000, n);
    CHECK(n.empty()); // pas de rafale de demandes
    push(*a, two[4], 6000);
    push(*a, two[9], 6000);
    CHECK(a->pop(f, 6000) && f.id == 2 && intact(f, 10));
    for (auto &p : makeFrame(3, 4, false)) push(*a, p, 6500);
    CHECK(a->pop(f, 6500) && f.id == 3 && intact(f, 4));
    CHECK(a->pop(f, 6500) && f.id == 4);
    CHECK(a->framesLost() == 0 && !a->needKeyFrame());
}

static void testNackSplit() {
    g_test = "demandes de renvoi bornees";
    auto a = std::make_unique<FrameAssembler>();
    auto big = makeFrame(1, 500, true);
    push(*a, big[0], 0);
    std::vector<FrameAssembler::Nack> n;
    a->collectNacks(5000, n);
    size_t total = 0;
    for (auto &x : n) { CHECK(!x.chunks.empty() && x.chunks.size() <= FrameAssembler::kMaxNackEntries); total += x.chunks.size(); }
    CHECK(total == 499);
}

static void testGiveUp() {
    g_test = "abandon puis image cle";
    auto a = std::make_unique<FrameAssembler>();
    FrameAssembler::Frame f;
    for (auto &p : makeFrame(1, 2, true)) push(*a, p, 0);
    CHECK(a->pop(f, 0));
    push(*a, makeFrame(2, 4, false)[0], 1000);
    for (auto &p : makeFrame(3, 2, false)) push(*a, p, 2000);
    CHECK(!a->pop(f, 50000) && !a->needKeyFrame());
    CHECK(!a->pop(f, 70000));
    CHECK(a->needKeyFrame() && a->framesLost() == 1);
    CHECK(!push(*a, makeFrame(4, 1, false)[0], 71000)); // rien d'affichable avant une image clé
    for (auto &p : makeFrame(5, 3, true)) push(*a, p, 72000);
    CHECK(a->pop(f, 72000) && f.id == 5 && !a->needKeyFrame());

    // Une image clé déjà reçue derrière la perte est utilisée tout de suite.
    push(*a, makeFrame(6, 4, false)[0], 80000);
    for (auto &p : makeFrame(7, 3, true)) push(*a, p, 81000);
    CHECK(a->pop(f, 150000) && f.id == 7);
}

static void testLegacySender() {
    g_test = "ancien PC de jeu";
    auto a = std::make_unique<FrameAssembler>();
    FrameAssembler::Frame f;
    for (uint32_t id = 1; id <= 40; ++id) {
        for (auto &p : makeFrame(id, 2, id == 1, 0)) push(*a, p, id * 1000);
        CHECK(a->pop(f, id * 1000));
    }
    push(*a, makeFrame(41, 3, false, 0)[0], 50000);
    std::vector<FrameAssembler::Nack> n;
    a->collectNacks(55000, n);
    CHECK(n.empty()); // il ne saurait pas répondre
    CHECK(!a->pop(f, 70000) && a->needKeyFrame());
    for (auto &p : makeFrame(42, 2, true, 0)) push(*a, p, 71000);
    CHECK(a->pop(f, 71000) && f.id == 42);
    // Redémarrage : le compteur repart à 1.
    for (auto &p : makeFrame(1, 2, true, 0)) push(*a, p, 72000);
    CHECK(a->consumeSessionChange());
    CHECK(a->pop(f, 72000) && f.id == 1);
}

static void testSessionChange() {
    g_test = "redemarrage du direct";
    auto a = std::make_unique<FrameAssembler>();
    FrameAssembler::Frame f;
    for (auto &p : makeFrame(1, 4, true, 7)) push(*a, p, 0);
    CHECK(!a->consumeSessionChange());
    // Même numéro d'image, taille différente, nouvelle session.
    for (auto &p : makeFrame(1, 9, true, 8)) push(*a, p, 100);
    CHECK(a->consumeSessionChange());
    CHECK(a->pop(f, 100) && intact(f, 9));
    a->reset();
    for (auto &p : makeFrame(1, 2, true, 9)) push(*a, p, 200);
    CHECK(!a->consumeSessionChange()); // après reset(), la première session n'est pas un changement
    CHECK(a->pop(f, 200));
}

static void testWrapAround() {
    g_test = "compteur 32 bits";
    auto a = std::make_unique<FrameAssembler>();
    FrameAssembler::Frame f;
    uint32_t id = 0xFFFFFFF0u;
    for (int i = 0; i < 40; ++i, ++id) {
        for (auto &p : makeFrame(id, 3, i == 0)) push(*a, p, i * 1000);
        CHECK(a->pop(f, i * 1000) && f.id == id);
    }
    CHECK(a->framesLost() == 0);
}

static void testHostilePackets() {
    g_test = "paquets invalides";
    {
        // Les deux cas qui faisaient planter les versions précédentes.
        auto a = std::make_unique<FrameAssembler>();
        FrameAssembler::Frame f;
        push(*a, makeFrame(0, 2, false)[0], 0);
        for (auto &p : makeFrame(0, 2, true)) push(*a, p, 0);
        CHECK(a->pop(f, 0) && f.id == 0);
        push(*a, makeFrame(1, 2, false)[0], 0);
        Packet evil = makeFrame(1, 2, false)[0];
        evil.hdr.chunkCount = 65535;
        evil.hdr.chunkIdx = 60000;
        CHECK(!push(*a, evil, 0));
        evil.hdr.chunkCount = 3;
        evil.hdr.chunkIdx = 2;
        CHECK(!push(*a, evil, 0)); // nombre de paquets contradictoire
        CHECK(!a->push(evil.hdr, nullptr, 0, 0));
    }
    auto a = std::make_unique<FrameAssembler>();
    FrameAssembler::Frame f;
    std::vector<FrameAssembler::Nack> n;
    std::mt19937 rng(42);
    std::vector<uint8_t> body(2048, 0xAB);
    for (int i = 0; i < 2000000; ++i) {
        FlPacketHeader h{};
        h.magic = kFlMagic;
        h.flags = static_cast<uint8_t>(rng() & 3);
        h.codec = static_cast<uint8_t>(rng());
        h.reserved = static_cast<uint8_t>((rng() % 50) == 0 ? rng() : 5);
        h.frameId = (rng() % 20) == 0 ? rng() : rng() % 64;
        h.chunkCount = static_cast<uint16_t>((rng() % 10) == 0 ? rng() : rng() % 6);
        h.chunkIdx = static_cast<uint16_t>((rng() % 10) == 0 ? rng() : rng() % 6);
        size_t len = (rng() % 3) == 0 ? rng() % body.size() : static_cast<size_t>(kFlMaxChunkPayload);
        a->push(h, body.data(), len, i * 50);
        while (a->pop(f, i * 50)) CHECK(f.size <= f.data.size() && f.size > 0);
        if (i % 7 == 0) { n.clear(); a->collectNacks(i * 50, n); }
    }
}

struct SimResult { int shown = 0, lost = 0, idr = 0; int64_t worstFreezeUs = 0; bool corrupt = false; };

/// Réseau simulé : pertes aléatoires dans les deux sens, 0,3 à 1,2 ms de trajet, renvois côté PC de jeu.
static SimResult simulate(double loss, bool canResend, int frames) {
    SimResult r;
    std::mt19937 rng(1234);
    std::uniform_real_distribution<double> u(0, 1);
    struct InFlight { int64_t at; Packet p; };
    std::vector<InFlight> net;
    struct Req { int64_t at; bool idr; FrameAssembler::Nack n; };
    std::vector<Req> back;
    std::deque<std::vector<Packet>> history;
    auto a = std::make_unique<FrameAssembler>();
    FrameAssembler::Frame f;
    std::vector<FrameAssembler::Nack> nacks;
    bool wantIdr = true;
    int64_t lastIdr = -1000000, lastShown = 0, now = 0;
    uint32_t nextId = 1, lastId = 0;
    const uint16_t kChunks = 123; // 80 Mb/s à 60 i/s
    auto send = [&](const Packet &p) { if (u(rng) >= loss) net.push_back({now + 300 + static_cast<int64_t>(u(rng) * 900), p}); };

    for (now = 0; now < static_cast<int64_t>(frames) * 16667; now += 250) {
        if (now >= static_cast<int64_t>(nextId - 1) * 16667) {
            auto fr = makeFrame(nextId, kChunks, wantIdr, canResend ? 7 : 0);
            wantIdr = false;
            for (auto &p : fr) send(p);
            history.push_back(std::move(fr));
            if (history.size() > 16) history.pop_front();
            ++nextId;
        }
        for (size_t i = 0; i < back.size();) {
            if (back[i].at > now) { ++i; continue; }
            if (back[i].idr) wantIdr = true;
            else for (auto &h : history) {
                if (h[0].hdr.frameId != back[i].n.frameId) continue;
                if (back[i].n.chunks.empty()) for (auto &p : h) send(p);
                else for (auto c : back[i].n.chunks) send(h[c]);
            }
            back.erase(back.begin() + static_cast<long>(i));
        }
        for (size_t i = 0; i < net.size();) {
            if (net[i].at > now) { ++i; continue; }
            push(*a, net[i].p, now);
            net[i] = std::move(net.back());
            net.pop_back();
        }
        while (a->pop(f, now)) {
            r.shown++;
            if (!intact(f, kChunks) || (!f.isKey() && f.id != lastId + 1)) r.corrupt = true;
            lastId = f.id;
            r.worstFreezeUs = std::max(r.worstFreezeUs, now - lastShown);
            lastShown = now;
        }
        nacks.clear();
        a->collectNacks(now, nacks);
        for (auto &n : nacks) if (u(rng) >= loss) back.push_back({now + 500, false, n});
        if (a->needKeyFrame() && now - lastIdr > 150000) {
            lastIdr = now;
            r.idr++;
            if (u(rng) >= loss) back.push_back({now + 500, true, {}});
        }
    }
    r.lost = static_cast<int>(nextId - 1) - r.shown;
    return r;
}

static void testLossyNetwork() {
    g_test = "reseau avec pertes";
    for (double loss : {0.0, 0.001, 0.01, 0.05}) {
        auto oldWay = simulate(loss, false, 1800);
        auto now = simulate(loss, true, 1800);
        std::printf("  perte %4.1f %% : sans renvoi %4d/1800 images perdues, blocage max %4lld ms | avec renvoi %4d, max %3lld ms\n",
                    loss * 100, oldWay.lost, static_cast<long long>(oldWay.worstFreezeUs / 1000), now.lost,
                    static_cast<long long>(now.worstFreezeUs / 1000));
        CHECK(!oldWay.corrupt && !now.corrupt);
        CHECK(now.lost <= 3);
        CHECK(now.worstFreezeUs < 70000);
    }
}

int main() {
    testInOrder();
    testReorderAndDuplicates();
    testNackRecovers();
    testNackSplit();
    testGiveUp();
    testLegacySender();
    testSessionChange();
    testWrapAround();
    testHostilePackets();
    testLossyNetwork();
    std::printf(g_failures ? "%d echec(s)\n" : "Tests du reassemblage : OK\n", g_failures);
    return g_failures ? 1 : 0;
}
