# FenixLink

[English](README.md) · **Français**

FenixLink envoie l'écran et le son d'un PC de jeu vers un PC de stream, sur le réseau local, sous forme de source NDI. Le PC de stream récupère la source dans OBS et s'occupe de l'encodage et de la diffusion. Aucune carte d'acquisition n'est nécessaire.

Gratuit, sans compte. Interface en français et en anglais.

## Installation

Télécharger `FenixLink-Setup.exe` depuis la [dernière release](https://github.com/Zeeroz/FenixLink/releases/latest) et le lancer. L'installation se fait pour l'utilisateur courant, sans droits administrateur (`%LocalAppData%\Programs\FenixLink`), avec un raccourci dans le menu Démarrer. FenixLink se désinstalle depuis Paramètres > Applications ; les réglages restent dans `%AppData%\FenixLink`.

PC de jeu :

1. Installer le NDI 6 Runtime : https://ndi.video/tools/
2. Installer et lancer FenixLink, choisir l'écran, cliquer sur « Passer en direct ».
3. Autoriser FenixLink dans le pare-feu Windows (réseaux privés) si Windows le demande.

PC de stream :

1. Installer OBS, le NDI 6 Runtime et le plugin DistroAV : https://github.com/DistroAV/DistroAV/releases
2. Dans OBS, ajouter une source NDI et choisir `NOM-DU-PC (FenixLink)`.

Les deux PC doivent être sur le même réseau. Une connexion Ethernet gigabit est recommandée.

## Langue

FenixLink prend la langue choisie dans l'installateur, sinon celle de Windows (français si Windows est en français, anglais sinon). Pour la changer : « Plus de réglages » > « Langue ». FenixLink redémarre aussitôt (ou au prochain lancement s'il est en direct). Les journaux restent en français.

## Son du PC de stream dans le casque

Pour entendre Discord, Spotify, etc. lancés sur le PC de stream :

1. Installer aussi FenixLink sur le PC de stream, et dans « Plus de réglages », choisir « PC de stream ».
2. Sur le PC de jeu, laisser la ligne « PC de stream » activée.

Les deux PC se trouvent tout seuls sur le réseau (ports UDP 47810 à 47812, autoriser FenixLink dans le pare-feu sur les réseaux privés). Le son d'OBS est exclu côté PC de stream, et FenixLink n'est jamais recapturé côté PC de jeu : pas d'écho, et le son renvoyé ne repart pas dans le flux. Nécessite Windows 10 version 2004 ou plus récent.

Le micro part par défaut sur une source NDI séparée, `NOM-DU-PC (FenixLink Micro)`, pour pouvoir le régler à part dans OBS.

## Micro du PC de jeu dans Discord (PC de stream)

Le micro reste branché sur le PC de jeu et Discord tourne sur le PC de stream :

1. Sur le PC de stream, dans FenixLink (en « PC de stream »), cliquer sur « Installer VB-CABLE ». FenixLink télécharge le paquet officiel depuis vb-audio.com, vérifie qu'il est signé par VB-Audio, puis l'installe (Windows demande l'autorisation). Redémarrer si Discord ne voit pas le câble.
2. FenixLink joue alors le micro du joueur dans « CABLE Input ».
3. Dans Discord : Paramètres > Voix et vidéo > Périphérique d'entrée : « CABLE Output ».

VB-CABLE est un donationware de VB-Audio (www.vb-cable.com) : gratuit pour un usage personnel, licence à acheter pour un usage professionnel.

Le tampon de réception est adaptatif : il démarre à 10 ms, grandit de 5 ms à chaque coupure et redescend après 20 s sans coupure. Le retard ajouté par la réception est affiché dans FenixLink (20 ms sur un réseau filaire sans à-coups).

Autres options si l'on veut encore mieux :

- Une interface audio à deux ports USB (RØDECaster Pro II, RØDE Streamer X…) branche le micro aux deux PC sans aucun logiciel ni latence ajoutée.
- Lancer Discord sur le PC de jeu supprime toute latence de voix, au prix d'un peu de CPU et de GPU (désactiver l'overlay de Discord).

Le micro n'est ouvert sur le PC de jeu que lorsqu'un PC de stream le demande. FenixLink exclut sa propre lecture de la capture du PC de stream : le joueur ne s'entend pas parler dans son casque. Si OBS tourne aussi, FenixLink capture alors chaque application séparément (Discord, Spotify, navigateur…) en laissant OBS et lui-même de côté.

## Impact sur le PC de jeu

- Image : capture, réduction et conversion faites sur le GPU, environ 0,2 % de CPU. Quand l'écran ne change pas, la dernière image est renvoyée sans aucun travail GPU.
- L'encodage NDI (SpeedHQ, fait sur le CPU par le runtime NDI) reste la principale dépense : son coût suit le nombre de pixels par seconde, donc 1080p60 coûte environ deux fois moins que 1440p60. Quand l'écran est immobile, les images identiques ne sont plus réencodées (une toutes les 250 ms pour garder la source active).
- Mesuré avec NDI 6.4 et un récepteur connecté (processeur 16 threads, RTX 2070 SUPER, jeu lancé) : en 1080p60, FenixLink entier (capture, conversion, encodage NDI, audio) utilise 10 à 25 % d'un cœur, soit 1 à 1,5 % du processeur, et 2 % du GPU. Encoder sur le GPU (NVENC) ne ferait gagner qu'environ 1 % de CPU.
- « Priorité au jeu » (activé par défaut, dans « Plus de réglages ») : la capture passe à la priorité GPU la plus basse (-7) et tout FenixLink, encodage NDI compris, passe sous les programmes normaux. Si le PC sature, c'est l'image envoyée à OBS qui saccade, jamais le jeu. Le son garde son boost multimédia Windows pour ne pas craquer.
- Mesurer sur sa machine : `FenixLink.exe --ndiperf C:\dossier\de\sortie`
- FenixLink suit déjà les recommandations de NDI : conversion des couleurs sur le GPU, envoi en UYVY (format natif de NDI) et envoi asynchrone.
- Audio : un réveil toutes les 10 ms, sans modifier la résolution d'horloge de Windows. Le micro vers Discord part directement depuis la capture, sans thread supplémentaire.
- Réception du son du PC de stream sans allocation mémoire, tampon adaptatif à partir de 10 ms et sortie audio de 10 ms.
- L'interface ne se met plus à jour quand la fenêtre est réduite ou cachée dans la zone de notification.
- Le son du jeu n'est jamais retardé : FenixLink le capture sans s'intercaler entre le jeu et le casque.

Diagnostic du lien audio (joue un bip très faible) :

```powershell
FenixLink.exe --linktest C:\dossier\de\sortie
```

## Réglages

| Réglage | Valeurs |
|---|---|
| Résolution de sortie | Native, 2160p, 1440p, 1080p, 900p, 720p |
| Fréquence | 30, 50, 60, 120, 144 i/s |
| Audio | Son du PC et micro, volume séparé |
| Options | Lancement avec Windows, démarrage automatique, zone de notification, langue |

Les réglages sont enregistrés dans `%AppData%\FenixLink\settings.json`.

## Journaux

FenixLink écrit un journal dans `%AppData%\FenixLink\logs` (un fichier par jour, 7 jours gardés, 10 Mo maximum par jour) : démarrage, réglages, état du direct, bilan toutes les minutes (images, retards, récepteurs), découverte des PC, audio, erreurs. Bouton « Ouvrir les journaux » dans « Plus de réglages ». L'écriture se fait sur un thread à part en basse priorité, jamais depuis la capture ou l'audio.

## Mises à jour

FenixLink regarde la dernière release GitHub au lancement puis toutes les 6 heures (désactivable). Si une version plus récente existe, un bandeau propose de l'installer : rien ne se fait sans clic, ni pendant un direct. L'installateur téléchargé est vérifié avec son empreinte SHA-256, puis lancé en mode silencieux : il attend la fermeture de FenixLink, remplace l'exe et relance FenixLink.

Le dépôt se règle dans `src/FenixLink/Core/Updater.cs` (`DefaultRepository`).

Publier une version :

```powershell
git tag v1.2.0
git push origin v1.2.0
```

Le workflow `.github/workflows/release.yml` compile FenixLink et l'installateur, puis crée la release avec `FenixLink-Setup.exe` et `FenixLink-Setup.exe.sha256`. Sans GitHub Actions, `build.ps1 -Version 1.2.0` produit les deux fichiers à joindre à la release à la main.

## Compilation

Prérequis : Inno Setup 6 pour l'installateur (`winget install JRSoftware.InnoSetup`). Le script installe le SDK .NET 10 en local s'il est absent.

```powershell
powershell -ExecutionPolicy Bypass -File build.ps1
```

Produit `dist\FenixLink.exe` (autonome, .NET inclus), `dist\FenixLink-Setup.exe` et son empreinte. `-NoInstaller` ne produit que l'exe. Le script de l'installateur est `installer\FenixLink.iss`.

Diagnostic sans NDI (capture, conversion, audio) :

```powershell
dist\FenixLink.exe --selftest C:\dossier\de\sortie
```

## Fonctionnement

- Capture : DXGI Desktop Duplication.
- Un pixel shader réduit l'image, ajoute le curseur et la convertit en UYVY (BT.709), le format natif de NDI.
- Trois textures de lecture en anneau : le CPU lit l'image précédente pendant que le GPU prépare la suivante.
- Audio : WASAPI (sortie en boucle et micro), converti en stéréo 48 kHz et envoyé par blocs de 10 ms.
- Le runtime NDI est chargé dynamiquement. Aucune DLL NDI n'est redistribuée.
- Textes de l'interface : écrits par paires français/anglais là où ils servent (`T("…", "…")` dans le code, `{l:Tr '…', '…'}` dans le XAML, voir `Util/Loc.cs`).

| Dossier | Contenu |
|---|---|
| `Capture/` | Énumération des écrans, capture, shaders |
| `Audio/` | Capture WASAPI, rééchantillonnage, mixage, VB-CABLE |
| `Link/` | Découverte des PC, lien audio entre les deux PC |
| `Ndi/` | Chargement du runtime, émission |
| `Core/` | Moteur, réglages, mises à jour, diagnostic |
| `Util/` | Journaux, langue, minuteries |
| `installer/` | Script Inno Setup |

## Limites

- Les écrans en mode portrait ne sont pas redressés.
- Les écrans HDR sont envoyés en SDR.
- Sur le PC de stream, une application qui commence à jouer du son peut être prise avec une à deux secondes de retard quand OBS et le micro VB-CABLE sont actifs en même temps.
- L'installateur et l'exe ne sont pas signés : Windows SmartScreen peut afficher « Windows a protégé votre ordinateur » au premier lancement (« Informations complémentaires » > « Exécuter quand même »).

NDI® est une marque déposée de Vizrt NDI AB. FenixLink n'est pas affilié à Vizrt.
