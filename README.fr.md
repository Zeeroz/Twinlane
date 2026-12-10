# Twinlane

[English](README.md) · **Français**

Twinlane envoie l'écran et le son de ton PC de jeu vers OBS Studio sur ton PC de stream en réseau local, avec **~3 ms de latence**, **< 0,2 % de CPU** et **sans carte d'acquisition**.

Aucun compte, aucun runtime NDI, aucun DistroAV, aucun Sunshine — gratuit et open-source.

## Fonctionnement

- **PC de jeu (`Twinlane.exe`)** : capture DXGI → conversion NV12 en VRAM → encodage matériel direct (**NVENC Direct** sur NVIDIA en 1 passe ultra-basse latence + Intra-Refresh, ou Media Foundation matériel sur AMD/Intel) → flux UDP LAN (vidéo + audio PCM 5 ms). Se met en veille (0 % GPU / 0 % CPU) dès qu'OBS est fermé.
- **PC de stream (plugin OBS natif `twinlane-obs.dll`)** : découvre automatiquement le PC de jeu sur le réseau, décode en matériel **D3D11VA Zero-Copy** (`gs_texture_open_shared`) et affiche la vidéo + le son directement dans OBS Studio 30–33+.
- **Audio bidirectionnel** : entends Discord/Spotify du PC de stream dans ton casque de jeu (OBS exclu automatiquement, zéro écho) et envoie ton micro vers Discord en 1 clic via VB-CABLE.

## Installation

Télécharger `Twinlane-Setup.exe` depuis la [dernière release](https://github.com/Zeeroz/Twinlane/releases/latest) et l'installer sur les deux PC (`%LocalAppData%\Programs\Twinlane`, sans droits administrateur). Les réglages et scènes OBS existants sont migrés automatiquement.

**PC de stream :**
1. Ouvrir Twinlane et cliquer sur **PC de stream** en haut.
2. Cliquer sur **Installer** dans la carte **Composants** (installe `twinlane-obs.dll` dans OBS en 1 clic).
3. Redémarrer OBS Studio, ajouter une source **Twinlane (Direct GPU)** (`Sources → + → Twinlane (Direct GPU)`) et laisser sur **Automatique**.

**PC de jeu :**
1. Ouvrir Twinlane (**PC de jeu**), choisir l'écran, la résolution et les images/s.
2. Cliquer sur **Passer en direct** (`Ctrl+L`). Autoriser Twinlane dans le pare-feu Windows (réseaux privés) si demandé.

Les deux PC doivent être sur le même réseau local (Ethernet gigabit recommandé ; ports UDP `47810–47812` et `47816`).

## Routage audio (optionnel)

- **Son du PC de stream dans le casque de jeu** : laisser **Partager le son** actif côté PC de stream et **Retour du PC de stream** activé côté PC de jeu. Le son d'OBS est exclu automatiquement pour éviter tout écho.
- **Micro du joueur dans Discord (PC de stream)** : cliquer sur **Installer** face à **VB-CABLE** (côté PC de stream), puis choisir **CABLE Output** comme micro dans Discord.

## Compilation depuis les sources

Prérequis : [SDK .NET 10](https://dotnet.microsoft.com/), [Zig 0.17+](https://ziglang.org/) (compile `twinlane-obs.dll` et `twinlane-nvenc.dll`), et [Inno Setup 6](https://jrsoftware.org/isinfo.php) pour générer l'installateur.

```powershell
# Exécutable autonome + plugin OBS
powershell -ExecutionPolicy Bypass -File build.ps1 -NoInstaller

# Build release complet (exe + installateur + SHA-256)
powershell -ExecutionPolicy Bypass -File build.ps1 -Version 2.1.0
```

## Diagnostics

```powershell
Twinlane.exe --directtest C:\temp\tl-direct   # Banc de test encodeur GPU (ms & CPU %)
Twinlane.exe --linktest   C:\temp\tl-link     # Test du lien audio bidirectionnel
```
