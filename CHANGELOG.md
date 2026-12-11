# Journal des modifications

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
