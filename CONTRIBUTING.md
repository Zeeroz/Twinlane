# Contribuer à Twinlane

Ouvrez une issue pour décrire un problème reproductible ou proposer une amélioration, puis soumettez une pull request ciblée. N’incluez pas d’informations réseau sensibles ni de journaux non relus dans une issue publique.

## Environnement

Utilisez Windows 10/11 x64 avec le SDK .NET 10 et Zig 0.17+ (pour les DLL natives C++20). Le guide complet de compilation est dans [README.md](README.md).

Avant d’ouvrir une pull request :

1. Vérifiez que `dotnet build src\Twinlane\Twinlane.csproj -c Release` compile sans nouveau warning.
2. Vérifiez la compilation complète des DLL natives et de l’exécutable avec `powershell -ExecutionPolicy Bypass -File build.ps1 -NoInstaller`.
3. Testez les deux rôles (**PC de jeu** et **PC de stream**), le thème clair et le thème sombre, ainsi que la navigation au clavier.

## Principes techniques

- Conservez la latence minimale du pipeline Direct GPU (zéro copie VRAM entre DXGI, NVENC/MFT et D3D11VA côté OBS) et la veille à 0 % GPU/CPU quand OBS est fermé.
- Préservez la compatibilité des scènes OBS existantes (identifiant de source) et des ports UDP / en-têtes réseau.
- Gardez chaque texte de l’interface bilingue français et anglais via `{l:Tr 'FR', 'EN'}` et `T(fr, en)`.
