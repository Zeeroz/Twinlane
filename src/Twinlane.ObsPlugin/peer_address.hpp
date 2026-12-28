#pragma once
#include <chrono>
#include <string>

namespace twinlane {

/// Adresse d'un PC qui s'annonce depuis plusieurs cartes réseau (Ethernet + Wi-Fi, VPN).
/// On garde la première tant qu'elle s'annonce encore : sinon la cible changerait à chaque annonce et couperait la vidéo.
struct StickyAddress {
    using Clock = std::chrono::steady_clock;
    static constexpr std::chrono::milliseconds kHold{3500};

    std::string ip;
    Clock::time_point seen{};

    /// Enregistre une annonce. Retourne vrai si l'adresse retenue a changé.
    bool update(const std::string &from, Clock::time_point now) {
        if (ip == from) {
            seen = now;
            return false;
        }
        if (!ip.empty() && now - seen < kHold) return false;
        ip = from;
        seen = now;
        return true;
    }
};

} // namespace twinlane
