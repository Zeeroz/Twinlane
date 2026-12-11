# Journal des modifications

## 0.1.0-preview.13

- **Correction des grésillements audio (Hi-Fi Cable, VB-CABLE et retour audio)** :
  - `AudioLinkReceiver` ouvre désormais la sortie WASAPI à sa **fréquence native** (`44,1 / 48 / 96 kHz`) au lieu de forcer `48 kHz` à travers le rééchantillonneur DMO Windows (qui provoquait des coupures en boucle dès que Hi-Fi Cable était à 44,1 ou 96 kHz).
  - Passe les câbles virtuels (`Hi-Fi Cable`, `VB-CABLE`, `VoiceMeeter`) en mode partagé piloté par horloge à **25 ms** (au lieu de `event-sync` à 10 ms) avec une marge tampon minimale garantissant qu’un appel WASAPI ne vide jamais le tampon à zéro.
  - Remplace les sauts brusques d’horloge (`DriftSkips`) par une **compensation douce ASRC (±0,15 %, inaudible)** + fondus de 32 échantillons en cas de micro-coupure réseau : zéro clic, zéro grésillement.
  - Journalise la fréquence native (`Hz`) et les statistiques complètes du flux `jeuRx` en télémétrie.

## 0.1.0-preview.12

- **Installation en 1 clic de VB-Audio Hi-Fi Cable (2e câble virtuel gratuit)** :
  - Nouveau bouton **Installer** pour **VB-Audio Hi-Fi Cable** dans **PC de stream → Composants** et directement dans **Réglages → Périphériques audio** (juste sous *Son du jeu vers Discord*).
  - Téléchargement depuis le CDN officiel HTTPS de VB-Audio, vérification de la signature Authenticode (`Vincent Burel`), installation automatique puis **sélection automatique** de `Hi-Fi Cable Input` pour le son du jeu vers Discord.
  - Empêche `FindVbCable()` de confondre `Hi-Fi Cable Input` avec `CABLE Input` afin de garder micro (`VB-CABLE`) et son du jeu (`Hi-Fi Cable`) parfaitement séparés.

## 0.1.0-preview.11

- **Corrections performances & fuite mémoire (PC de stream)** :
  - Suppression de l’énumération COM audio (`FindVbCable`) qui tournait deux fois par seconde dans la boucle UI et fuyait un objet `MMDevice` à chaque cycle (faisait monter la RAM à ~330 Mo et le CPU à ~3,5 % au repos).
  - Évite de recréer l’animation du lien et les styles WPF à chaque tick de 500 ms (CPU au repos < 0,3 %, RAM divisée par 3).
- **Correction UI (chevauchement sur PC de stream)** :
  - Remplacement de la bannière d’erreur `InfoBar` par un bandeau compact cohérent avec la bannière de mise à jour, effacé automatiquement au clic sur un bouton d’installation.
  - La carte **Composants** (Plugin OBS, Twinlane Camera, VB-CABLE) utilise désormais un conteneur défilant propre : aucun chevauchement même quand un bandeau d’erreur ou de mise à jour est affiché ou que la fenêtre est réduite.
- **Correction installation / mise à jour (`Twinlane Camera` & plugin OBS)** :
  - Vérifie désormais que la copie de `twinlane-cam.dll` (et `twinlane-obs.dll`) a réellement réussi (enchaînement `&&` + vérification SHA-256) au lieu d’afficher un faux succès quand Discord ou OBS verrouille la DLL. Affiche un message clair invitant à fermer Discord (y compris dans la barre des tâches) puis réessayer.
- **Journaux plus propres** :
  - Supprime la répétition toutes les 5 s du message *« Micro du joueur : VB-CABLE introuvable »* dans les logs (journalisé une seule fois par changement d’état).
  - Corrige le premier échantillon de télémétrie CPU sur PC de stream.

## 0.1.0-preview.10

- **Son du jeu vers un câble audio virtuel pour Discord (PC de stream)** :
  - Nouvelle option **Son du jeu vers Discord** dans **Réglages → Périphériques audio** (PC de stream) : permet de router le son pur du PC de jeu (48 kHz stéréo, blocs de 5 ms, **sans le micro** pour éviter tout écho) vers un câble virtuel (ex. **VB-Audio Hi-Fi Cable**, **VoiceMeeter** ou **VB-CABLE**) afin d’avoir image (`Twinlane Camera`) + son du jeu dans le partage d’écran Discord sans ouvrir OBS.
  - Détecte et prévient automatiquement si le même câble est sélectionné à la fois pour le micro du joueur et pour le son du jeu.
  - Port UDP dédié `47813` ajouté au bouton **Pare-feu** en 1 clic (`47810–47813` et `47816`).

## 0.1.0-preview.9

- **Correction (Twinlane Camera)** :
  - Ignore les décodeurs Media Foundation asynchrones (`MF_TRANSFORM_ASYNC`) qui empêchaient `twinlane-cam.dll` de décoder les images H.264/HEVC en mode synchrone, et gère correctement l’ouverture `IMFDXGIBuffer` + `MF_MT_MINIMUM_DISPLAY_APERTURE`.
  - Contourne le blocage du broadcast UDP `47810` dans `Discord.exe` grâce au relais local `game-peer.txt` écrit par Twinlane dès qu’un PC de jeu est vu sur le LAN (l’abonnement UDP sortant vers `:47816` traverse le pare-feu Windows automatiquement).
  - Ajoute un journal dédié `twinlane-cam.log` dans `%AppData%\Twinlane\logs\` pour diagnostiquer instantanément la connexion et le décodage côté caméra virtuelle.

## 0.1.0-preview.8

- **Correction visuelle (plugin OBS & caméra virtuelle)** : élargit la carte « Flux coupé » et raccourcit le sous-titre (*« En attente du PC de jeu · reprise automatique »*) pour qu’aucune lettre ne soit rognée sur les bords.

## 0.1.0-preview.7

- **Caméra virtuelle DirectShow (`Twinlane Camera`)** :
  - Nouveau module natif `twinlane-cam.dll` (COM DirectShow, aucun pilote kernel) installable en 1 clic dans **PC de stream → Composants**.
  - Détectée directement comme une caméra / carte d’acquisition dans **Discord, Chrome/Edge, Zoom, Teams et OBS** (formats NV12 / YUY2 / RGB32 jusqu’en 1080p60).
  - Découverte LAN automatique du PC de jeu, décodage matériel Media Foundation D3D11VA, écran *« En attente du PC de jeu… »* hors ligne, fonctionne en parallèle d’OBS ou même quand OBS est fermé (**0 % CPU/GPU** tant qu’aucune appli n’ouvre la caméra).

## 0.1.0-preview.6

- **Plugin OBS — reconnexion instantanée & écran « Flux coupé »** :
  - Correction du blocage d’image lorsqu’on coupe puis relance le direct sur le PC de jeu (notification `StreamStopped`, détection automatique du redémarrage de `frameId`, réinitialisation propre du décodeur D3D11VA et réabonnement rapide toutes les 500 ms).
  - Affichage d’un écran propre **« Twinlane — Flux coupé »** dans la source OBS quand le direct est arrêté (configurable dans les propriétés OBS : écran *Flux coupé*, *Noir / transparent* ou *Garder la dernière image*), en conservant la résolution de scène.
- **Télémétrie et journaux approfondis (Twinlane + OBS)** :
  - Option **Journal détaillé** dans **Réglages → Dépannage** : mesures toutes les 5 s (FPS réel/cible, capture DXGI moy/p95/max, encodage NVENC moy/p95/max, débit UDP, paquets vidéo/audio, taille max des trames, IDR, CPU %, RAM, threads, GC, latence/tampon/coupures/dérives audio).
  - Télémétrie périodique côté plugin OBS (FPS décodé, décodage D3D11VA moy/max, latence LAN, débit reçu, pertes, demandes IDR, recalages audio et reconnexions).

## 0.1.0-preview.5

- **Découverte réseau multi-interface** : chaque balise UDP `47810` est désormais émise depuis un socket lié à chaque carte réseau IPv4 active (broadcast de sous-réseau + `255.255.255.255`), ce qui fiabilise la détection avec un VPN, un câble Ethernet direct ou plusieurs cartes réseau. Option `SO_BROADCAST` ajoutée côté plugin OBS.
- **Affichage de l’IP locale** directement dans la carte Lien (PC de jeu et PC de stream) et dans la ligne de détails (`IP:47816`) pour faciliter la configuration manuelle si besoin.
- **Pare-feu Windows en 1 clic** : bouton **Pare-feu** dans **Réglages → Dépannage** ouvrant les ports UDP `47810–47812` et `47816` en entrée sur les réseaux privés et publics (couvre Twinlane et OBS en une seule règle).

## 0.1.0-preview.4

- **Correction (mises à jour dans l’app)** : le bandeau de mise à jour (`ui:InfoBar`) masquait les boutons d’action dans WPF-UI. Le bandeau affiche désormais clairement **Installer la mise à jour** et **Plus tard**, et dans **Réglages → À propos**, le bouton **Rechercher une mise à jour** se transforme directement en bouton **Installer la mise à jour** dès qu’une version plus récente est détectée.

## 0.1.0-preview.3

- **Correction (plugin OBS)** : corrige le crash d’OBS Studio (`0xc0000005` dans `WidgetInfo::ControlChanged`) lors du clic sur **Actualiser les PC / latence** dans les propriétés de la source `Twinlane (Direct GPU)`. Le bouton utilise maintenant `obs_properties_add_button2` avec mise à jour directe de la liste et du texte de statut via `obs_property_set_description`.

## 0.1.0-preview.2

- **Correction** : clic sur les boutons de la barre de titre (**PC de jeu**, **PC de stream** et **Réglages**) qui était intercepté par le glissement de la fenêtre (`WM_NCHITTEST`).
- **Commandes CLI** vers l’instance active (`--start`, `--stop`, `--toggle`, `--show`, `--exit`) pour Stream Deck, raccourcis et scripts.
- **Filtrage audio par application** (`PROCESS_LOOPBACK_MODE_INCLUDE_TARGET_PROCESS_TREE`) avec reconnexion automatique au redémarrage d’un jeu.
- **Reprise audio automatique** toutes les 2 s si un micro ou une sortie audio est débranché ou verrouillé (silence continu, aucune coupure vidéo).
- **Adaptation à la volée des changements de résolution en jeu** (ex. 4:3 étiré / Alt-Tab) sans recréer l’encodeur GPU ni redimensionner la source OBS.
- **Confidentialité** : option **Masquer de la capture** (`WDA_EXCLUDEFROMCAPTURE`) dans les réglages et anonymisation automatique de `%USERPROFILE%` dans les journaux.

## 0.1.0-preview.1

- **Première preview publique sous le nom Twinlane** (avec migration automatique des réglages `%AppData%\FenixLink`, de la clé de démarrage Windows, des raccourcis et du plugin OBS `fenixlink-obs.dll` → `twinlane-obs.dll`). L’identifiant interne de source OBS et le protocole réseau restent compatibles avec les scènes et installations existantes.
- **Refonte complète de l’interface** :
  - Suivi automatique du thème clair / sombre de Windows et matériau **Mica**.
  - Fenêtre redimensionnable (880 × 580 par défaut, 720 × 520 minimum) avec barre de titre unifiée et sélecteur segmenté **PC de jeu / PC de stream**.
  - Nouvelle carte **Lien** affichant l’état, le bouton principal (`Ctrl+L`), les deux PC, la latence d’encodage et les métriques en chiffres tabulaires.
  - Sélecteur d’écrans sous forme de tuiles radio, sélecteur d’images par seconde segmenté et mixeur audio repensé.
  - Page **Réglages** (`Ctrl+,`, retour `Échap`) organisée en groupes façon Paramètres Windows, avec recherche manuelle de mise à jour.
  - Toutes les actions accessibles depuis le menu de la zone de notification et au clavier.

## 2.0.1

- Amélioration du cadencement d’images (`PrecisionTimer`), stabilité des timestamps audio côté OBS et correction de l’icône de notification Windows.
- Ajout de l’encodeur **NVENC Direct** (`nvEncodeAPI64.dll` 1 passe ultra-basse latence avec Intra-Refresh, H.264 / HEVC / AV1).

## 2.0.0

- Pipeline **Direct GPU** (~3 ms) : capture DXGI → NV12 VRAM → encodage matériel GPU → UDP LAN → plugin OBS C++20 **D3D11VA Zero-Copy** (`gs_texture_open_shared`).
- Audio bidirectionnel sur le réseau local avec exclusion automatique d’OBS et installation VB-CABLE en un clic.
