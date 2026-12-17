# Journal des modifications

## 0.1.0-preview.1

Première preview publique de **Twinlane**.

- **Pipeline vidéo Direct GPU (~3 ms, sans carte d’acquisition)** :
  - Capture DXGI Desktop Duplication → conversion NV12 en VRAM (`ID3D11VideoProcessor`) → encodeur matériel GPU (**NVENC Direct** `nvEncodeAPI64.dll` 1 passe + **Intra-Refresh** en H.264 / HEVC / AV1, ou AMF / QSV via Media Foundation).
  - Adaptation transparente aux changements de résolution en jeu (ex. 4:3 étiré / Alt-Tab) et veille complète **0 % GPU / 0 % CPU** tant qu’aucun récepteur n’est abonné.
- **Plugin OBS natif C++20 (`twinlane-obs.dll`)** :
  - Installation en un clic depuis Twinlane, décodage matériel **D3D11VA zéro copie** (`gs_texture_open_shared`), reconnexion instantanée au redémarrage du direct et écran *« Twinlane — Flux coupé »* configurable.
- **Caméra virtuelle DirectShow (`Twinlane Camera`) & son du jeu pour Discord sans OBS** :
  - Module natif `twinlane-cam.dll` installable en un clic (détecté directement dans Discord, navigateurs, Zoom, Teams et OBS ; décodage matériel D3D11VA).
  - Routage du son pur du jeu (48 kHz stéréo, sans le micro) vers un câble virtuel (**VB-Audio Hi-Fi Cable** installable en un clic avec sélection automatique).
- **Audio bidirectionnel basse latence** :
  - Partage du son du PC de stream vers le casque du joueur (avec exclusion automatique d’OBS) et envoi du micro du joueur vers **VB-CABLE** sur le PC de stream.
  - Filtrage audio par application (WASAPI process-tree loopback), reprise automatique toutes les 2 s en cas de débranchement, lecture WASAPI à la fréquence native (`44,1 / 48 / 96 kHz`) avec compensation douce d’horloge (ASRC) et fondus anti-clic.
- **Interface Windows 11 & outils** :
  - Interface WPF-UI en **Mica** suivant automatiquement le thème clair/sombre de Windows, bilingue français/anglais, raccourcis clavier (`Ctrl+L`, `Ctrl+,`, `Échap`), commandes CLI (`--start`, `--stop`, `--toggle`, `--show`, `--exit`) pour Stream Deck.
  - Découverte LAN multi-interface, configuration du pare-feu Windows en un clic (`UDP 47810–47813, 47816`), option *Masquer de la capture*, journal détaillé toutes les 5 s et mises à jour vérifiées par SHA-256.
