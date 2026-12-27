#pragma once
#include "fl_protocol.hpp"

#include <array>
#include <cstddef>
#include <cstdint>
#include <cstring>
#include <vector>

namespace twinlane {

/// Réassemble les images vidéo reçues en UDP et les livre dans l'ordre.
/// Partagé par le plugin OBS et la caméra virtuelle ; aucune dépendance Windows (testé seul dans tests/native).
///
/// - Accepte les paquets en désordre, en double, et plusieurs images en cours à la fois.
/// - Signale les paquets manquants (collectNacks) pour que le PC de jeu les renvoie.
/// - Abandonne une image après un court délai et attend alors une image clé (needKeyFrame).
/// - Rejette tout paquet incohérent : rien de ce qui vient du réseau n'indexe la mémoire sans contrôle.
///
/// Les temps sont en microsecondes sur une horloge monotone fournie par l'appelant.
class FrameAssembler {
public:
    static constexpr uint32_t kWindow = 32;          // images suivies en même temps
    static constexpr uint32_t kMaxChunks = 8192;     // ~11 Mo par image, bien au-delà d'une image clé 4K
    static constexpr int64_t kQuietUs = 2000;        // silence avant de considérer un paquet perdu
    static constexpr int64_t kNackRetryUs = 8000;    // délai entre deux demandes pour la même image
    static constexpr int64_t kGiveUpUs = 60000;      // attente d'une image incomplète dont plus rien n'arrive
    static constexpr int64_t kGiveUpMaxUs = 150000;  // attente maximale, même si des paquets arrivent encore
    static constexpr int64_t kGiveUpLegacyUs = 6000; // ancien PC de jeu, incapable de renvoyer un paquet
    static constexpr size_t kMaxNackEntries = 100;   // 24 + 200 octets : tient dans le tampon des anciennes versions

    struct Frame {
        uint32_t id = 0;
        uint8_t flags = 0;
        FlVideoCodec codec = FlVideoCodec::H264;
        int64_t timestampUs = 0;
        std::vector<uint8_t> data;
        size_t size = 0;
        bool isKey() const { return (flags & kFlFlagKeyFrame) != 0; }
    };

    /// Demande de renvoi. Liste vide = image entière.
    struct Nack {
        uint32_t frameId = 0;
        std::vector<uint16_t> chunks;
    };

    /// Oublie tout et attend une image clé.
    void reset() {
        clearSlots();
        started_ = false;
        session_ = 0;
        hasSession_ = false;
        waitKey_ = true;
        sessionChanged_ = false;
    }

    /// Le décodeur a échoué : rien n'est affichable avant la prochaine image clé.
    void requireKeyFrame() {
        clearSlots();
        started_ = false;
        waitKey_ = true;
    }

    bool needKeyFrame() const { return waitKey_; }
    bool hasPending() const { return started_ && maxId_ + 1u != nextId_; }
    uint64_t framesLost() const { return framesLost_; }
    uint64_t chunksRecovered() const { return chunksRecovered_; }

    /// Vrai une seule fois après un redémarrage du direct côté PC de jeu.
    bool consumeSessionChange() {
        bool c = sessionChanged_;
        sessionChanged_ = false;
        return c;
    }

    /// Range un paquet VideoChunk. Retourne false s'il est invalide, en double ou inutile.
    bool push(const FlPacketHeader &hdr, const uint8_t *payload, size_t len, int64_t nowUs) {
        const uint32_t count = hdr.chunkCount;
        const uint32_t idx = hdr.chunkIdx;
        if (!payload || count == 0 || count > kMaxChunks || idx >= count) return false;
        const size_t full = static_cast<size_t>(kFlMaxChunkPayload);
        if (len == 0 || len > full || (idx + 1 < count && len != full)) return false;
        const bool key = (hdr.flags & kFlFlagKeyFrame) != 0;

        if (hasSession_ && hdr.reserved != session_) startNewSession();
        session_ = hdr.reserved;
        hasSession_ = true;

        if (started_) {
            const int32_t delta = static_cast<int32_t>(hdr.frameId - nextId_);
            if (delta < 0) {
                // Ancien PC de jeu sans numéro de session : une image clé très en arrière signale un redémarrage.
                const bool restarted = session_ == 0 && key && (hdr.frameId <= 16 || delta < -30);
                if (!restarted) return false;
                startNewSession();
                hasSession_ = true;
            } else if (delta >= static_cast<int32_t>(kWindow)) {
                // Trop de retard pour rattraper : on repart sur une image clé.
                framesLost_++;
                requireKeyFrame();
            }
        }

        if (!started_) {
            if (!key) return false;
            started_ = true;
            waitKey_ = false;
            nextId_ = hdr.frameId;
            maxId_ = hdr.frameId - 1u;
        }

        // Déclare toutes les images annoncées jusqu'à celle-ci, y compris celles dont rien n'est encore arrivé.
        while (static_cast<int32_t>(hdr.frameId - maxId_) > 0) {
            ++maxId_;
            Slot &fresh = slot(maxId_);
            fresh.clear();
            fresh.used = true;
            fresh.firstUs = fresh.lastRxUs = nowUs;
        }

        Slot &s = slot(hdr.frameId);
        if (s.count == 0) {
            s.count = count;
            s.frame.id = hdr.frameId;
            s.frame.flags = hdr.flags;
            s.frame.codec = static_cast<FlVideoCodec>(hdr.codec);
            s.frame.timestampUs = hdr.timestampUs;
            s.frame.size = 0;
            if (s.frame.data.size() < count * full) s.frame.data.resize(count * full);
            s.map.assign(count, 0);
        } else if (s.count != count) {
            return false;
        }
        if (s.map[idx]) return false;

        s.map[idx] = 1;
        s.received++;
        s.lastRxUs = nowUs;
        if (s.nacks > 0) chunksRecovered_++;
        const size_t off = idx * full;
        std::memcpy(s.frame.data.data() + off, payload, len);
        if (off + len > s.frame.size) s.frame.size = off + len;
        return true;
    }

    /// Livre la prochaine image complète, dans l'ordre. À appeler en boucle après chaque réception.
    /// Le contenu de out est échangé avec le tampon interne : aucune copie.
    bool pop(Frame &out, int64_t nowUs) {
        if (!hasPending()) return false;
        Slot *s = &slot(nextId_);
        if (!s->complete()) {
            const int64_t limit = session_ != 0 ? kGiveUpUs : kGiveUpLegacyUs;
            const int64_t age = nowUs - s->firstUs;
            const bool stillArriving = nowUs - s->lastRxUs < kNackRetryUs + kQuietUs;
            if (age < limit || (stillArriving && age < kGiveUpMaxUs)) return false;
            framesLost_++;
            if (!skipToKeyFrame()) {
                requireKeyFrame();
                return false;
            }
            s = &slot(nextId_);
            if (!s->complete()) return false;
        }
        std::swap(out, s->frame);
        s->clear();
        ++nextId_;
        return true;
    }

    /// Ajoute à out les paquets à redemander maintenant.
    void collectNacks(int64_t nowUs, std::vector<Nack> &out) {
        if (!hasPending() || session_ == 0) return;
        for (uint32_t id = nextId_; id != maxId_ + 1u; ++id) {
            Slot &s = slot(id);
            if (s.complete() || nowUs - s.lastRxUs < kQuietUs) continue;
            if (s.nacks > 0 && nowUs - s.lastNackUs < kNackRetryUs) continue;
            s.nacks++;
            s.lastNackUs = nowUs;

            Nack n;
            n.frameId = id;
            for (uint32_t i = 0; i < s.count; ++i) {
                if (s.map[i]) continue;
                n.chunks.push_back(static_cast<uint16_t>(i));
                if (n.chunks.size() == kMaxNackEntries) {
                    out.push_back(n);
                    n.chunks.clear();
                }
            }
            if (s.count == 0 || !n.chunks.empty()) out.push_back(std::move(n));
        }
    }

private:
    struct Slot {
        Frame frame;
        std::vector<uint8_t> map;
        uint32_t count = 0; // 0 = image annoncée mais dont aucun paquet n'est arrivé
        uint32_t received = 0;
        uint32_t nacks = 0;
        int64_t firstUs = 0;
        int64_t lastRxUs = 0;
        int64_t lastNackUs = 0;
        bool used = false;

        bool complete() const { return used && count != 0 && received == count; }
        void clear() {
            count = received = nacks = 0;
            firstUs = lastRxUs = lastNackUs = 0;
            used = false;
        }
    };

    Slot &slot(uint32_t id) { return slots_[id % kWindow]; }

    void clearSlots() {
        for (auto &s : slots_) s.clear();
    }

    void startNewSession() {
        clearSlots();
        started_ = false;
        waitKey_ = true;
        sessionChanged_ = true;
    }

    bool skipToKeyFrame() {
        for (uint32_t id = nextId_ + 1u; id != maxId_ + 1u; ++id) {
            Slot &s = slot(id);
            if (s.count == 0 || !s.frame.isKey()) continue;
            for (uint32_t old = nextId_; old != id; ++old) slot(old).clear();
            nextId_ = id;
            return true;
        }
        return false;
    }

    std::array<Slot, kWindow> slots_{};
    uint32_t nextId_ = 0; // prochaine image à livrer
    uint32_t maxId_ = 0;  // dernière image annoncée
    uint8_t session_ = 0; // octet « reserved » de l'en-tête ; 0 = version sans renvoi de paquets
    bool hasSession_ = false;
    bool started_ = false;
    bool waitKey_ = true;
    bool sessionChanged_ = false;
    uint64_t framesLost_ = 0;
    uint64_t chunksRecovered_ = 0;
};

} // namespace twinlane
