# Composants tiers

OBS Clip Manager est un plugin tiers indépendant.

## OBS Studio

Le plugin utilise les interfaces de développement d’OBS Studio. OBS Studio est distribué sous GPL-2.0 ou ultérieure. Voir <https://github.com/obsproject/obs-studio>.

## .NET

Le moteur est construit avec .NET 8, distribué par Microsoft sous licence MIT. Voir <https://github.com/dotnet/runtime>.

## FFmpeg

Le paquet 1.0.0 inclut FFmpeg 9.1 Essentials Build de Gyan.dev. Cette compilation statique est sous GPLv3. Son archive originale porte le SHA-256 `b9bbbb3acece000cbeec994f856649354e52c773807841e78908374b24d658fd` et correspond au commit FFmpeg `74e4393595`.

- binaire : <https://www.gyan.dev/ffmpeg/builds/packages/ffmpeg-9.1-essentials_build.zip>
- source correspondante : <https://github.com/FFmpeg/FFmpeg/tree/74e4393595>
- renseignements juridiques : <https://ffmpeg.org/legal.html>

Avant toute publication, le mainteneur doit :

- identifier précisément la provenance et la version du binaire FFmpeg;
- vérifier sa sortie `ffmpeg -version` et sa configuration;
- inclure la licence correspondante;
- publier ou relier le code source exact correspondant au binaire sur le même service d’hébergement que la version distribuée.

Les fichiers `FFMPEG-BUILD.txt`, `FFMPEG-LICENSE.txt` et `FFMPEG-README.txt` sont inclus dans le paquet. Ce document n’est pas un avis juridique.
