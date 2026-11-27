# OBS Clip Manager

Plugin tiers pour OBS Studio qui surveille des dossiers vidéo, affiche les clips dans un dock compact, permet de définir des points IN/OUT et assemble une sélection avec des transitions.

> Ce projet est indépendant et n’est ni développé, ni approuvé, ni affilié à l’OBS Project.

## Fonctionnalités

- ajout automatique des nouveaux clips et génération de miniatures;
- sélection compacte directement dans le dock OBS;
- découpe non destructive avec points IN/OUT;
- numérotation persistante et indicateurs de clips coupés ou déjà exportés;
- export de plusieurs clips avec transitions et progression;
- remplacement atomique du fichier de sortie précédent;
- panneau **Outils → OBS Clip Manager…** pour démarrer/arrêter le moteur et consulter son utilisation CPU/mémoire.

## Compatibilité

- Windows 10 ou 11, x64;
- OBS Studio 31.1 ou version ultérieure compatible;
- module `obs-browser` activé (fourni avec l’installation standard d’OBS).

La version distribuée est autonome et inclut le moteur .NET ainsi que FFmpeg. L’utilisateur n’a pas à installer .NET ou FFmpeg séparément.

## Installation

1. Téléchargez `OBS-Clip-Manager-1.0.0-windows-x64.zip` depuis la page Releases.
2. Extrayez complètement l’archive.
3. Fermez OBS, y compris son icône dans la zone de notification.
4. Double-cliquez sur `Install.cmd` et acceptez la demande administrateur.
5. Redémarrez OBS, puis ouvrez **Docks → OBS Clip Manager**.

Les fichiers sont installés dans `C:\ProgramData\obs-studio\plugins\obs-clip-manager`, selon le nouveau format de plugins OBS. Les réglages et la bibliothèque sont conservés dans `%APPDATA%\obs-studio\plugin_config\obs-clip-manager`.

Pour une installation portable, lancez plutôt :

```powershell
powershell -ExecutionPolicy Bypass -File .\Install-OBS-Clip-Manager.ps1 -PortableObsPath "D:\OBS-Studio"
```

## Désinstallation

Fermez OBS, puis double-cliquez sur `Uninstall.cmd`. Les réglages utilisateur sont conservés par défaut. Pour les supprimer également :

```powershell
powershell -ExecutionPolicy Bypass -File .\Uninstall-OBS-Clip-Manager.ps1 -RemoveUserData
```

## Utilisation

- clic gauche sur un clip : ajouter ou retirer de l’exportation;
- clic droit : ouvrir l’éditeur de découpe;
- clic gauche sur la timeline : déplacer le point IN;
- clic droit sur la timeline : déplacer le point OUT;
- **Exporter** : produire le montage et vider la sélection après réussite.

Les dossiers surveillés, le fichier de sortie et la transition se règlent avec l’icône d’engrenage du dock.

## Compilation sous Windows

Prérequis : Visual Studio 2022 avec C++, CMake 3.30, SDK Windows, .NET SDK 8 et une copie redistribuable de `ffmpeg.exe`.

```powershell
dotnet publish .\engine\OBSClipManager.Engine.csproj -c Release -r win-x64 --self-contained true -o .\data\engine
cmake --preset windows-x64
cmake --build --preset windows-x64 --config Release
powershell -File .\scripts\Build-Release.ps1 -FfmpegPath C:\outils\ffmpeg.exe
```

## Confidentialité

Le plugin fonctionne localement. Son serveur écoute uniquement sur `127.0.0.1:17394`; aucun clip ni renseignement d’utilisation n’est envoyé à un service externe.

## Licence et composants tiers

Le plugin est publié sous GPL-2.0. Consultez [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md) avant de redistribuer le paquet, particulièrement les obligations liées au binaire FFmpeg choisi.

## Déclaration d’assistance IA

Des outils d’IA générative ont été utilisés de façon importante pour assister la conception, l’écriture du code, le débogage et la documentation. Le mainteneur doit relire, tester et assumer chaque version publiée. Cette déclaration doit être conservée lors de toute soumission aux ressources communautaires OBS.
