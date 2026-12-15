# Pocket Planet

Simulation de planète en mode « dieu » : géologie, tectonique des plaques, érosion, climat, océans, végétation, faune et cataclysmes, sur une planète entière générée à partir d'une graine.

## Prérequis

- Unity **6000.6.8f1** (Universal Render Pipeline 17, Input System).
- Ouvrir le dossier du dépôt comme projet Unity, puis lancer la scène `Assets/Scenes/SampleScene.unity`. Le jeu crée lui-même son objet `PlanetWorld` au démarrage.

## Organisation du code

Tout le code de jeu est dans `Assets/Scripts/Planet/`, espace de noms `LivingPlanet`.

| Partie | Fichiers |
| --- | --- |
| Grille cube-sphère | `PlanetGrid.cs` |
| Simulation (`PlanetSim`, classe partielle) | `PlanetSim.cs`, `Tectonics.cs`, `Terrain.cs`, `Volcanism.cs`, `Weather.cs`, `Currents.cs`, `Groundwater.cs`, `IceSystem.cs`, `Gas.cs`, `Fire.cs`, `Clouds.cs`, `Hazards.cs`, `Asteroids.cs`, `Tools.cs` |
| Vivant | `Ecosystem.cs`, `Fauna.cs`, `EcoFields.cs` |
| Rendu (`PlanetView`, classe partielle) | `PlanetView*.cs`, shaders dans `Assets/Resources/LivingPlanet/` |
| Boucle de jeu, caméra, interface (`PlanetWorld`, classe partielle) | `PlanetWorld.cs`, `PlanetHud.cs`, `PlanetTools.cs` |
| Sauvegarde | `PlanetSave.cs`, `PlanetWorldSave.cs` |
| Bruit, parallélisme, aléatoire | `Noise.cs` |

## Contrôles

| Action | Touches |
| --- | --- |
| Déplacer la caméra sur la planète | Clic gauche glissé |
| Regarder autour | Clic droit glissé |
| Zoom | Molette |
| Voler | ZQSD / WASD, Espace ou E pour monter, Ctrl ou Q pour descendre, Maj pour aller 4 fois plus vite |
| Vitesse du temps | `[` et `]`, ou `-` et `+` |
| Pause | P |
| Menu | Échap |
| Nouvelle planète aléatoire | R |
| Vues (normal, température, humidité, altitude, plaques, magma, matériaux, gaz, nappes, pression) | F1 à F9, F11 |
| Mode humain | C (Alt libère la souris, Espace pour sauter) |
| Voir à travers les nuages | X |
| Afficher les plantes | V |
| Volcan, incendie, déluge | B, F, G |

Les volcans commencent par plusieurs poussées de magma (2 à 6) : chacune gonfle le sol en dôme puis retombe en laissant de la roche solidifiée (prélevée dans le manteau), ce qui construit montagnes ou îles ; la dernière poussée reste gonflée jusqu'à l'explosion, qui laisse un cratère, puis une caldeira s'effondre en fin d'éruption. La durée de montée (≈ 40 pas à 24 000 pas, soit de quelques semaines à ~160 ans) et celle de l'éruption (0,3× à 15×) varient d'un volcan à l'autre, sans changer la matière émise. Validation : `TectonicValidation.RunVolcanoRegressions`.

Pendant la montée, le volcan fume en continu et lance des jets de gaz et de cendres de plus en plus fréquents. À l'explosion, un flanc entier peut s'effondrer avant le cratère (chance de 8 % à ~68 % selon la puissance et l'explosivité, comme le Mont Saint Helens) : avalanche de débris et coulées pyroclastiques vers ce côté. Les volcans explosifs envoient aussi une part de leurs retombées en coulées pyroclastiques (qui brûlent la vie et comblent les creux), et les volcans effusifs émettent surtout des coulées de lave, parfois depuis un évent de flanc. Toute la matière est conservée.
| Séisme, tsunami, éboulement | K, T, L |
| Astéroïde (impact, explosion, météore) | M, N, J |
| Aide, infos, diagnostic de cellule | H, I, ù |
| Réglages de débogage de la simulation | F12 |
| Masquer l'interface | F10 |

Les outils du bas de l'écran (matières, gaz, catastrophes, vivant, souffle, lieux) s'appliquent d'un clic sur la planète. Échap désarme l'outil en cours.

En haut à gauche, « Événements récents » ouvre l'historique daté des 100 derniers événements de la session ; un clic sur un événement centre la caméra sur son emplacement. Les alertes temporaires, masquées lorsque l'historique est ouvert, signalent les séismes de magnitude 6,5 ou plus, les tsunamis, les grosses éruptions et les gros astéroïdes, ainsi que les erreurs de déclenchement. L'historique est effacé au chargement d'une planète.

La vue « Nappes » représente le remplissage de l'aquifère : brun à sec, turquoise intermédiaire et bleu lorsqu'il est saturé. Le diagnostic indique son niveau estimé et la perméabilité. L'eau douce s'infiltre, s'écoule selon la différence de charge hydraulique et ressort en source à saturation ; l'intrusion d'eau salée n'est pas simulée.

F12 ouvre les réglages de débogage, appliqués à la planète active et enregistrés avec elle. Les curseurs couvrent
le relief, l'eau, le climat, le vivant et les catastrophes ; les valeurs suivies de « × » multiplient le réglage
normal. Le bouton de réinitialisation remet ces multiplicateurs à 1, sans modifier les valeurs absolues. L'amplitude
des tsunamis sismiques ne modifie pas les ondes d'impact, dont la force dépend de la taille de l'astéroïde.
Les tsunamis retrouvent leur mouvement antérieur ; un impact océanique utilise le cratère comme source de l'onde,
sans ajouter une deuxième impulsion d'eau. En vitesse rapide, un tick de simulation est découpé en 28 phases réparties sur
plusieurs images (budget de 12 ms par image) et le tsunami dispose de son propre budget de 6 ms par image, pour éviter les
saccades d'un tick entier. À la fin d'un tsunami, l'onde s'apaise jusqu'à ce que l'eau déposée sur les terres
soit retombée (au plus 40 s après la fin normale), puis son rendu s'éteint en 4 s ; seules les faces touchées par l'onde sont
rafraîchies. Un impact oblique creuse un cratère ouvert côté arrivée, avec un bourrelet plus haut côté opposé et un sillon
sur le relief d'arrivée.

## Sauvegardes

Les planètes sont enregistrées dans le dossier `Planets` de `Application.persistentDataPath`, avec une sauvegarde automatique toutes les 5 minutes et à la fermeture.

Depuis le format 24, la sauvegarde automatique et celle de fin de partie conservent la prochaine phase à exécuter
et le temps déjà accumulé. La reprise conserve la pause (P) et la vitesse choisie, dans la limite des vitesses autorisées.
Une nouvelle planète repart toujours au début d'un pas. Les fichiers antérieurs restent lisibles. Comme ils ne contiennent
aucune information sur l'avancement du pas, leur première reprise démarre à la phase zéro, sans temps accumulé.

Le format est versionné (`PlanetSave.Version`) et repose sur le nom des champs de `PlanetSim`, `Ecosystem` et `Fauna`. Ajouter un champ sauvegardé demande donc d'incrémenter la version et de le déclarer dans la liste des champs manquants de `PlanetWorldSave.LoadPlanet` ; renommer ou supprimer un champ rend les anciennes sauvegardes illisibles.

L'ordre des phases de `PlanetWorld.StepPhase` fait partie du format depuis la version 24.
En cas de changement, prévoir la conversion des anciens numéros de phase dans `ReadTickProgress`.

## Validations

Les scripts de `Assets/Editor/` vérifient la conservation de la masse, les tsunamis, la tectonique et l'aller-retour des sauvegardes. Ils lèvent une exception au premier contrôle en échec. Lancement en ligne de commande, Unity fermé :

```bash
Unity -batchmode -quit -projectPath . -executeMethod FlowValidation.Run -logFile -
```

```bash
Unity -batchmode -quit -projectPath . -executeMethod TectonicValidation.Run -logFile -
```

```bash
Unity -batchmode -quit -projectPath . -executeMethod MapValidation.Run -logFile -
```

`MapValidation.Run` compare une partie continue et une reprise après dix pas. Les captures couvrent l'intervalle
entre deux pas, la fin de la géologie et la dernière phase avant la mise à jour de la végétation, dont une écriture
en arrière-plan. La validation contrôle aussi les données d'horloge invalides et la lecture des anciens formats.

`FlowValidation.RunTsunami` lance seulement les contrôles du tsunami, notamment sa propagation en pleine mer,
son apaisement, son impact sur les côtes et la reprise après sauvegarde.
`FlowValidation.RunEvents` vérifie le filtrage des alertes, l'historique et la compatibilité des sauvegardes.
