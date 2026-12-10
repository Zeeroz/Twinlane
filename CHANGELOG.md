# Journal des modifications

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
