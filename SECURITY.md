# Signaler un problème de sécurité

Ne publiez aucun fichier de réglages, capture contenant des adresses publiques ou détail exploitable dans une issue publique. Pour signaler une vulnérabilité, utilisez **Security → Advisories → Report a vulnerability** sur GitHub si activé, ou ouvrez une issue demandant un canal privé sans détail technique.

## Périmètre réseau

Twinlane est conçu pour fonctionner sur un **réseau local privé** (ports UDP `47810–47812` et `47816`). Les flux vidéo et audio LAN ne sont pas chiffrés afin de maintenir une latence de ~3 ms et un coût CPU minimal ; n’exposez pas ces ports sur Internet et n’autorisez Twinlane que sur les réseaux privés dans le pare-feu Windows.

## Mises à jour

Les mises à jour sont téléchargées uniquement en HTTPS depuis les releases de `Zeeroz/Twinlane`. L’empreinte SHA-256 de `Twinlane-Setup.exe` est vérifiée avant tout lancement de l’installeur ; une release sans fichier `.sha256` ou dont l’empreinte diffère est refusée. Cette vérification dépend de l’intégrité du dépôt GitHub et ne remplace pas une signature Authenticode. Aucune mise à jour n’est installée sans clic de l’utilisateur ni pendant un direct actif.
