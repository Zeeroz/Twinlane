using System;

namespace Twinlane.Direct;

/// <summary>
/// Ajuste le débit vidéo à ce que le réseau supporte vraiment : baisse vite quand des paquets se perdent,
/// remonte doucement jusqu'au réglage de l'utilisateur. Appelé une fois par seconde.
/// </summary>
internal sealed class BitrateController
{
    private const double LossHigh = 0.02;
    private const double LossLow = 0.005;
    private const int CleanSecondsBeforeRaise = 10;
    private const int HoldSecondsAfterDrop = 2;  // le temps que la baisse fasse effet
    private const int SettleSeconds = 3;         // la connexion d'un récepteur demande plusieurs images clés

    private readonly int _max, _min;
    private int _clean, _hold = SettleSeconds;

    public int CurrentMbps { get; private set; }
    public int MaxMbps => _max;

    public BitrateController(int maxMbps)
    {
        _max = CurrentMbps = maxMbps;
        // Plancher à 25 % du réglage : des pertes sans rapport avec le débit (Wi-Fi) ne doivent pas ruiner l'image.
        _min = Math.Min(maxMbps, Math.Max(10, maxMbps / 4));
    }

    /// <summary>À appeler quand un récepteur arrive ou part : les secondes qui suivent ne sont pas représentatives.</summary>
    public void Settle() { _hold = Math.Max(_hold, SettleSeconds); _clean = 0; }

    /// <returns>Le nouveau débit s'il change, sinon null.</returns>
    public int? Update(long packetsSent, long packetsResent, long keyFrameRequests)
    {
        if (_hold > 0) { _hold--; return null; }
        if (packetsSent <= 0) return null;

        double loss = packetsResent / (double)packetsSent;
        int next = CurrentMbps;
        if (loss > LossHigh || keyFrameRequests >= 3)
        {
            _clean = 0;
            next = Math.Max(_min, (int)(CurrentMbps * 0.7));
            if (next < CurrentMbps) _hold = HoldSecondsAfterDrop;
        }
        else if (loss < LossLow && keyFrameRequests == 0)
        {
            if (++_clean < CleanSecondsBeforeRaise) return null;
            _clean = 0;
            next = Math.Min(_max, (int)Math.Ceiling(CurrentMbps * 1.15));
        }
        else _clean = 0;

        if (next == CurrentMbps) return null;
        CurrentMbps = next;
        return next;
    }
}
