#pragma once
#include <algorithm>
#include <array>
#include <cstddef>
#include <cstdint>
#include <cstring>

namespace twinlane {

/// Transforme les blocs audio reçus en UDP (48 kHz stéréo 16 bits) en un flux continu pour OBS.
/// Aucune dépendance Windows ni OBS (testé seul dans tests/native).
///
/// - Horodatage continu : la gigue du réseau n'apparaît jamais dans les temps donnés à OBS.
/// - Paquets perdus : comblés par une répétition atténuée puis du silence, sans décaler la suite.
/// - Dérive d'horloge entre les deux PC : corrigée une trame à la fois (inaudible), au lieu d'un saut toutes les quelques minutes.
class AudioSmoother {
public:
    static constexpr uint32_t kRate = 48000;
    static constexpr uint32_t kMaxFrames = 1024;
    static constexpr int32_t kMaxFillBlocks = 14;             // 70 ms de trou au plus
    static constexpr int32_t kRepeatBlocks = 4;               // au-delà de 20 ms, le silence s'entend moins qu'une répétition
    static constexpr int64_t kResyncNs = 80'000'000;          // au-dessus du seuil de lissage interne d'OBS (70 ms)
    static constexpr double kCorrectAboveNs = 6'000'000;
    static constexpr double kCorrectUntilNs = 1'000'000;

    void reset() {
        nextTsNs_ = 0;
        hasSeq_ = false;
        lastFrames_ = 0;
        avgErrNs_ = 0;
        correcting_ = false;
    }

    uint64_t resyncs() const { return resyncs_; }
    uint64_t concealed() const { return concealed_; }

    /// Appelle emit(const int16_t *pcm, uint32_t frames, uint64_t timestampNs) pour chaque bloc à jouer.
    template <typename Emit>
    void push(uint32_t seq, const uint8_t *payload, uint32_t frames, uint64_t nowNs, Emit &&emit) {
        if (!payload || frames < 2 || frames > kMaxFrames) return;

        int32_t gap = 1;
        if (hasSeq_) {
            gap = static_cast<int32_t>(seq - lastSeq_);
            if (gap <= 0 && gap > -50) return; // doublon ou retardataire déjà remplacé
        }
        lastSeq_ = seq;
        hasSeq_ = true;

        std::memcpy(in_.data(), payload, static_cast<size_t>(frames) * 4);

        if (nextTsNs_ != 0 && gap > 1 && gap - 1 <= kMaxFillBlocks && lastFrames_ == frames) {
            fillGap(static_cast<uint32_t>(gap - 1), frames, emit);
        }

        const int64_t err = static_cast<int64_t>(nowNs - nextTsNs_);
        if (nextTsNs_ == 0) {
            nextTsNs_ = nowNs;
            avgErrNs_ = 0;
        } else if (err > kResyncNs || err < -kResyncNs) {
            nextTsNs_ = nowNs;
            avgErrNs_ = 0;
            correcting_ = false;
            resyncs_++;
        } else {
            avgErrNs_ += (static_cast<double>(err) - avgErrNs_) / 256.0;
        }

        const double mag = avgErrNs_ < 0 ? -avgErrNs_ : avgErrNs_;
        if (!correcting_ && mag > kCorrectAboveNs) correcting_ = true;
        else if (correcting_ && mag < kCorrectUntilNs) correcting_ = false;

        std::memcpy(last_.data(), in_.data(), static_cast<size_t>(frames) * 4);
        lastFrames_ = frames;

        if (correcting_ && ++tick_ % 4 == 0) {
            // Trop de temps écoulé pour le son reçu : on l'étire d'une trame ; sinon on le resserre.
            const uint32_t outFrames = avgErrNs_ > 0 ? frames + 1 : frames - 1;
            stretch(frames, outFrames);
            play(out_.data(), outFrames, emit);
        } else {
            play(in_.data(), frames, emit);
        }
    }

private:
    template <typename Emit>
    void play(const int16_t *pcm, uint32_t frames, Emit &&emit) {
        emit(pcm, frames, nextTsNs_);
        nextTsNs_ += static_cast<uint64_t>(frames) * 1'000'000'000ULL / kRate;
    }

    template <typename Emit>
    void fillGap(uint32_t blocks, uint32_t frames, Emit &&emit) {
        float gain = 1.0f;
        int16_t tailL = 0, tailR = 0;
        for (uint32_t b = 0; b < blocks; ++b) {
            const float to = b + 1 >= static_cast<uint32_t>(kRepeatBlocks) ? 0.0f : gain * 0.6f;
            for (uint32_t i = 0; i < frames; ++i) {
                // À l'envers puis à l'endroit : la forme d'onde reste continue.
                const uint32_t src = b % 2 == 0 ? frames - 1 - i : i;
                const float g = gain + (to - gain) * static_cast<float>(i) / static_cast<float>(frames);
                out_[i * 2] = tailL = static_cast<int16_t>(last_[src * 2] * g);
                out_[i * 2 + 1] = tailR = static_cast<int16_t>(last_[src * 2 + 1] * g);
            }
            gain = to;
            play(out_.data(), frames, emit);
        }
        concealed_ += blocks;

        const uint32_t fade = std::min<uint32_t>(32, frames);
        for (uint32_t i = 0; i < fade; ++i) {
            const float g = static_cast<float>(i + 1) / static_cast<float>(fade + 1);
            in_[i * 2] = static_cast<int16_t>(tailL * (1.0f - g) + in_[i * 2] * g);
            in_[i * 2 + 1] = static_cast<int16_t>(tailR * (1.0f - g) + in_[i * 2 + 1] * g);
        }
    }

    void stretch(uint32_t from, uint32_t to) {
        const double step = static_cast<double>(from - 1) / static_cast<double>(to - 1);
        for (uint32_t i = 0; i < to; ++i) {
            const double pos = i * step;
            const uint32_t a = std::min(static_cast<uint32_t>(pos), from - 1);
            const uint32_t b = std::min(a + 1, from - 1);
            const double t = pos - a;
            for (uint32_t c = 0; c < 2; ++c)
                out_[i * 2 + c] = static_cast<int16_t>(in_[a * 2 + c] + (in_[b * 2 + c] - in_[a * 2 + c]) * t);
        }
    }

    std::array<int16_t, (kMaxFrames + 1) * 2> in_{};
    std::array<int16_t, (kMaxFrames + 1) * 2> last_{};
    std::array<int16_t, (kMaxFrames + 1) * 2> out_{};
    uint64_t nextTsNs_ = 0;
    uint32_t lastSeq_ = 0;
    uint32_t lastFrames_ = 0;
    uint32_t tick_ = 0;
    double avgErrNs_ = 0;
    uint64_t resyncs_ = 0;
    uint64_t concealed_ = 0;
    bool hasSeq_ = false;
    bool correcting_ = false;
};

} // namespace twinlane
