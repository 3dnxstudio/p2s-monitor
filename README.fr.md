# P2S Monitor

[English](README.md)

Application Windows pour surveiller une Bambu Lab P2S sur le réseau local. Elle affiche l’état de l’impression, la progression, les couches, le temps restant, l’heure de fin estimée, les températures, le filament actif et les données AMS disponibles. La caméra s’ouvre à la demande.

![Fenêtre de P2S Monitor en mode démo avec les couleurs des bobines et l’humidité de l’AMS](docs/demo.fr.png)

[Aperçu de la vue Xeneon en 2 560 × 720](docs/xeneon.png)

## Utilisation

Extraire le ZIP Windows x64 et lancer `P2SMonitor.exe`. Après une compilation locale, lancer `dist\win-x64\P2SMonitor.exe`. [Versions sur GitHub](https://github.com/3dnxstudio/p2s-monitor/releases)

Sélectionner **Connecter la P2S** et renseigner l’adresse IP locale de l’imprimante. L’application peut préremplir le numéro de série de la P2S sélectionnée dans Bambu Studio et y lire le code associé. Il est également possible de saisir les deux valeurs manuellement.

L’adresse IP et le numéro de série de la dernière connexion confirmée sont mémorisés dans le profil Windows local. L’option **Mémoriser le code pour ce compte Windows** permet de reprendre cette connexion au lancement. Windows chiffre le code pour le compte courant. L’import facultatif depuis Bambu Studio lit son fichier de configuration local, même si Studio est fermé.

- Le bouton de langue permet de passer à **Français** ou **English**. L’anglais est la langue initiale et le choix est mémorisé par compte Windows.
- **F11** bascule le plein écran.
- **Vue Xeneon** envoie le tableau de bord sur l’écran secondaire de 2 560 × 720 détecté. Le cadre de la caméra épouse le format 16:9 du direct et l’AMS tient dans un bandeau sous l’impression.
- **Échap** revient en mode fenêtré.
- `--demo` démarre hors ligne avec une impression simulée à vitesse ×30. `--xeneon` sélectionne la vue dédiée.

Le moniteur s’abonne aux rapports MQTT sur le réseau local. La date de dernière lecture est visible sous la caméra. Le bloc d’impression affiche la phase en cours, les températures cibles et les alertes disponibles. Le bloc AMS montre la couleur, le filament estimé restant pour chaque bobine et l’humidité relative lorsque ces valeurs sont publiées par la P2S. Un contour vert menthe repère la bobine active. Un tiret indique une valeur indisponible.

**Événements** affiche les dernières transitions observées par l’application. Les événements réels sont enregistrés pour ce compte Windows. Cette fenêtre permet aussi d’activer les notifications Windows de fin d’impression et d’intervention pour la session.

## Commandes locales

Les commandes locales sont activées par défaut, y compris à la connexion automatique. La fenêtre de connexion permet de les désactiver pour la session. Les modes **LAN uniquement** et **Développeur** sur la P2S permettent le pilotage par une application tierce. La pause, la reprise, l’annulation de l’impression et l’éclairage demandent chacun une confirmation. Les commandes d’impression indiquent le nom de la pièce lorsqu’il est disponible. L’éclairage est disponible si la P2S en remonte l’état. Le résultat d’une commande est confirmé par le prochain état pertinent. Tu peux essayer les commandes hors ligne avec `--demo`. [Manuel P2S](https://csm.bblcdn.com/hub/9425242c00344b0e801b6179f9a243aa.pdf#page=69)

## Caméra locale

L’option **LAN Only Liveview** de la P2S doit être activée pour que l’imprimante expose le flux. Dans l’application, **Ouvrir le flux** lance une seule session RTSPS et **Fermer le flux** la termine. La vidéo suit la cadence du flux jusqu’à 30 i/s. La caméra et la télémétrie ont des connexions indépendantes.

Le décodage H.264 ou H.265 utilise un `ffmpeg.exe` à côté de P2S Monitor ou dans le PATH. La variable `P2S_MONITOR_FFMPEG` permet de désigner un exécutable précis. Si aucune de ces options n’est renseignée, l’application peut réutiliser le décodeur installé dans le dossier `cameratools` de Bambu Studio. Le décodeur reçoit uniquement des données vidéo via un tube local. [Téléchargements FFmpeg pour Windows](https://ffmpeg.org/download.html#build-windows)

## Compilation

Avec le SDK .NET 10 sur Windows, depuis ce dossier.

```powershell
dotnet publish -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:DebugType=none -o dist/win-x64
```

Le résultat est un exécutable autonome Windows x64 pour la démo et la télémétrie. La lecture vidéo utilise le décodeur installé sur le PC.

Un tag Git correspondant à la version de `P2SMonitor.csproj` lance les tests, puis publie le ZIP Windows et son empreinte SHA-256. Le ZIP contient les notices de licence de l’application et du runtime .NET. Pour fabriquer le même paquet en local, lancer `./scripts/New-Release.ps1 -Tag v0.3.1` avec la version courante du projet.

Le lancement manuel de **Windows checks** permet de choisir un autre exécuteur Windows. **Windows release** peut aussi être relancé avec un tag existant. Pour une version publique, l’option **Verify the assets of a published release** vérifie l’empreinte du ZIP sur un exécuteur Ubuntu.

## Structure et vérifications

- `Connection/` regroupe le profil local, la vérification TLS et l’abonnement MQTT.
- `Telemetry/` transforme les rapports partiels et fournit les données de démo.
- `Camera/` relie le client RTSPS au décodeur vidéo.
- `Views/` contient les écrans WPF et le rendu des relevés.
- `Tests/` vérifie les mises à jour partielles, l’heure de fin, les capteurs, l’AMS et, en option, le décodage vidéo.
- [ThirdParty](ThirdParty/README.md) décrit les sources et licences des composants réutilisés.
- [Vérifications Windows](.github/workflows/checks.yml) compile, teste avec des données fictives et vérifie que l’exécutable portable se construit.

```powershell
dotnet run --project Tests/P2SMonitor.Checks.csproj
dotnet run --project Tests/P2SMonitor.Checks.csproj -- --decoder "$env:APPDATA\BambuStudio\cameratools\ffmpeg.exe"
```

## Licence

Le code de P2S Monitor est sous [licence MIT](LICENSE). Les composants tiers conservent leurs [licences respectives](ThirdParty/README.md).

## Images de la démo

Les deux images fictives ont été créées avec l’outil ImageGen intégré, puis incorporées à l’application.

- [camera-right.png](Assets/camera-right.png)
  > Use case: photorealistic-natural. Create one landscape still frame for a fictional 3D-printer chamber camera in a Windows demo. Landscape around 2:1, compose for a 2.45:1 center crop. Fixed internal wide-angle camera, looking slightly down from the front-left into a modern dark enclosed FDM printer. A partially printed vivid vermilion-orange ribbed electronics enclosure, about 80 mm wide, sits around the middle of the black removable build plate, with a square black-and-silver print head and metal nozzle directly above its upper edge. Keep nozzle, print head and orange piece all within the central half of the vertical canvas, and readable at small scale. Horizontal brushed metal gantry behind the head. Black and graphite machine, textured build surface, soft cool-white practical light from inside printer, subtle optical softness and realistic fine layer lines. The camera view fills the entire image. No exterior view, people, branding, labels, timestamp, text, interface overlay, border, or watermark.
- [camera-left.png](Assets/camera-left.png)
  > Use case: precise-object-edit. Make the next still of the exact same fixed 3D-printer chamber camera, for a simulated time-lapse. Edit only the print head with its nozzle and attached black cable: move it left along the horizontal metal rail, just over the left side of the same orange enclosure. Keep its scale, orientation, materials and lighting identical. Keep the 2:1 crop, camera position, framing, orange enclosure, plate, machine walls, lighting and rail exactly fixed. Reveal matching rail where head was. The orange enclosure is stationary and must not move or change. No text, interface, added elements or changes in perspective.
