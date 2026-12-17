# Twinlane

Deux PC. Un seul lien.

[Télécharger Twinlane](https://github.com/Zeeroz/Twinlane/releases) · [Notes de version](CHANGELOG.md) · [English version](README.en.md)

Twinlane est une application Windows open source qui envoie l’écran et le son de votre PC de jeu vers OBS Studio sur votre PC de stream via le réseau local, avec **~3 ms de latence**, **< 0,2 % de CPU** et **sans carte d’acquisition**. Aucun compte, aucun runtime NDI, aucun DistroAV ni Sunshine n’est nécessaire.

![Interface Twinlane](docs/Twinlane-apercu.png)

## Installer

Téléchargez l’installeur **Twinlane-…-Setup-x64.exe** dans les [releases officielles](https://github.com/Zeeroz/Twinlane/releases) et lancez-le sur les deux PC. Il installe Twinlane pour votre compte dans `%LocalAppData%\Programs\Twinlane`, sans droits administrateur, avec des raccourcis Bureau et menu Démarrer. Windows 10 (version 2004 ou ultérieure) ou Windows 11 en x64 est requis ; le runtime .NET est inclus.

La première version publique est une **preview** (`0.1.0-preview.1`). Les exécutables ne sont pas encore signés Authenticode. L’empreinte SHA-256 est publiée avec chaque livraison (`Twinlane-…-Setup-x64.exe.sha256`). Les réglages et journaux sont conservés dans `%AppData%\Twinlane`.

## Premier direct

1. **Sur le PC de stream** : ouvrez Twinlane, sélectionnez **PC de stream** dans la barre de titre, puis cliquez sur **Installer** face à **Plugin OBS Twinlane Direct** (installe `twinlane-obs.dll` dans OBS Studio en un clic).
2. Redémarrez OBS Studio, ajoutez une source **Twinlane (Direct GPU)** (`Sources → + → Twinlane (Direct GPU)`) et laissez le champ sur **Automatique**.
3. **Sur le PC de jeu** : ouvrez Twinlane (**PC de jeu**), choisissez l’écran, la résolution de sortie et les images par seconde.
4. Cliquez sur **Passer en direct** (`Ctrl+L`). Autorisez Twinlane dans le pare-feu Windows (réseaux privés) si la demande apparaît.

Les deux PC doivent être sur le même réseau local (Ethernet gigabit recommandé ; ports UDP `47810–47813` et `47816`). Tant qu’OBS et `Twinlane Camera` sont fermés, le PC de jeu reste en veille complète à **0 % GPU / 0 % CPU**.

## Audio bidirectionnel

- **Son du PC de stream dans le casque du joueur** : laissez **Partager le son** actif sur le PC de stream et **Retour du PC de stream** activé sur le PC de jeu. Le processus OBS est exclu automatiquement de la capture afin d’éviter tout écho du jeu.
- **Micro du joueur dans Discord (PC de stream)** : cliquez sur **Installer** face à **VB-CABLE** dans la carte **Composants** (PC de stream), puis sélectionnez **CABLE Output** comme microphone dans Discord.
- **Caméra virtuelle et son du jeu pour Discord sans OBS** : installez **Twinlane Camera (Discord)** et **VB-Audio Hi-Fi Cable** en un clic dans **Composants** (ou **Réglages → Périphériques audio**). Twinlane sélectionne automatiquement `Hi-Fi Cable Input` pour le son du jeu pur (sans micro, sans écho) ; dans Discord, choisissez **Twinlane Camera** en vidéo et **Hi-Fi Cable Output** en audio.
- **Filtrage audio par application (PC de jeu)** : dans **Réglages → Périphériques audio → Applications audio**, indiquez une ou plusieurs applications (ex. `cs2.exe, spotify.exe`) pour ne capturer que leur son (reconnexion automatique si le jeu redémarre). Si un micro est débranché ou bloqué, le direct continue en silence et se reconnecte automatiquement toutes les 2 secondes.
- **Pare-feu et diagnostic** : dans **Réglages → Dépannage**, le bouton **Pare-feu** autorise en un clic les ports UDP `47810–47813` et `47816` (réseaux privés et publics), et **Journal détaillé** enregistre toutes les 5 s les métriques CPU, GPU, latence, réseau et audio.

## Contrôle en ligne de commande (Stream Deck / raccourcis)

```powershell
Twinlane.exe --start    # Passer en direct (ou reprendre le partage audio)
Twinlane.exe --stop     # Couper le direct (ou mettre en pause)
Twinlane.exe --toggle   # Basculer direct / hors ligne
Twinlane.exe --show     # Afficher la fenêtre au premier plan
Twinlane.exe --exit     # Fermer proprement Twinlane
```

## Mises à jour

Dans **Réglages (`Ctrl+,`) → À propos**, cliquez sur **Rechercher une mise à jour** (Twinlane vérifie également au lancement puis toutes les 6 heures sans rien installer automatiquement). Avant toute installation, l’empreinte SHA-256 de `Twinlane-Setup.exe` est contrôlée à partir du fichier `.sha256` publié sur GitHub, puis l’installeur silencieux remplace l’application et la relance. Une mise à jour n’est jamais lancée pendant un direct actif.

## Fonctionnement et latence

```text
PC de jeu  : Capture DXGI → NV12 en VRAM (ID3D11VideoProcessor)
               → Encodeur matériel GPU (NVENC Direct 1 passe + Intra-Refresh, ou AMF / QSV)
               → Paquets UDP LAN (vidéo Annex-B + audio PCM 48 kHz par blocs de 5 ms)
PC de stream : Plugin OBS natif C++20 (twinlane-obs.dll)
               → Décodeur matériel D3D11VA zéro copie (gs_texture_open_shared) → OBS Studio
```

Sur NVIDIA, Twinlane pilote directement `nvEncodeAPI64.dll` en mode ultra-basse latence avec **Intra-Refresh** (pas de pic réseau périodique sur les images clés, H.264 / HEVC / AV1 sur RTX 4000+). Sur AMD et Intel, l’encodage matériel passe automatiquement par Media Foundation GPU. L’interface WPF suit automatiquement le thème clair ou sombre de Windows avec le matériau **Mica** et expose toutes les commandes dans la zone de notification.

## Compiler et tester

Prérequis : Windows 10/11 x64, [SDK .NET 10](https://dotnet.microsoft.com/), [Zig 0.17+](https://ziglang.org/) (compile les bibliothèques natives C++20 `twinlane-obs.dll`, `twinlane-nvenc.dll` et `twinlane-cam.dll`), et [Inno Setup 6](https://jrsoftware.org/isinfo.php) pour générer l’installeur.

```powershell
git clone https://github.com/Zeeroz/Twinlane.git
cd Twinlane

# Compilation Release (.NET)
dotnet build src\Twinlane\Twinlane.csproj -c Release

# Exécutable autonome + DLL natives (sans installeur)
powershell -ExecutionPolicy Bypass -File build.ps1 -NoInstaller

# Build release complet (exe + plugin OBS + installeur + SHA-256)
powershell -ExecutionPolicy Bypass -File build.ps1 -Version 0.1.0-preview.1
```

Les livrables sont générés dans `dist/`. Le workflow GitHub Actions (`.github/workflows/release.yml`) compile les DLL C++, l’exécutable autonome et l’installeur dès qu’un tag `v*.*.*` est poussé.

Diagnostics intégrés :

```powershell
dist\Twinlane.exe --directtest C:\temp\tl-direct   # Banc de test encodeur GPU (ms et % CPU)
dist\Twinlane.exe --linktest   C:\temp\tl-link     # Test du lien audio bidirectionnel et exclusion OBS
```

## Organisation

| Dossier | Contenu |
| --- | --- |
| `src/Twinlane` | Application Windows WPF (.NET 10), capture DXGI, audio WASAPI, moteur Direct UDP et mise à jour |
| `src/Twinlane.ObsPlugin` | Plugin OBS Studio natif en C++20 (`twinlane-obs.dll`, décodeur D3D11VA zéro copie, sans dépendance FFmpeg/SDK) |
| `src/Twinlane.Nvenc` | Wrapper C++20 direct sur `nvEncodeAPI64.dll` (`twinlane-nvenc.dll`, ultra-basse latence + Intra-Refresh) |
| `src/Twinlane.VirtualCam` | Caméra virtuelle DirectShow C++20 (`twinlane-cam.dll`, décodage matériel D3D11VA pour Discord sans OBS) |
| `installer/` | Script Inno Setup 6 (`Twinlane.iss`) et visuels clair/sombre |
| `tools/` | Générateur d’icônes multi-résolutions (`make-icon.ps1`) |
| `docs/` | Visuels de présentation |
| `.github/workflows/` | Publication automatisée des releases Windows |

## Contribuer et licences

Le code de Twinlane est distribué sous [licence MIT](LICENSE).

Consultez [CONTRIBUTING.md](CONTRIBUTING.md) avant d’ouvrir une pull request et [SECURITY.md](SECURITY.md) pour signaler un problème de sécurité. N’ajoutez jamais de journaux bruts ou d’informations réseau privées dans une issue publique.
