# DeskSphere

<img src="src/DeskSphere.App/Resources/logo%20192-192.png" width="96" height="96" alt="Logo DeskSphere" align="right" />

> Un bureau, une ambiance. DeskSphere mémorise et restaure vos icônes de bureau Windows par profil et par bureau virtuel.

<p align="center">
  <img src="installer/AppScreenshot.png" width="720" alt="Capture d'écran de DeskSphere" />
</p>

## Le problème

Windows ne gère pas nativement les icônes de bureau par profil ni par bureau virtuel.  
Quand vous passez de "Travail" à "Perso" (Ctrl+Win+Flèches), toutes vos icônes restent mélangées sur le même bureau.

## Ce que fait DeskSphere

- **Chaque bureau virtuel a ses propres icônes et son propre fond d'écran** — basculez d'un bureau à l'autre, votre bureau personnalisé  vous attend.
- **Profils indépendants** — créez des profils (Travail, Jeux, Admin…) avec chacun son fond d'écran, ses icônes visibles et ses positions mémorisées.
- **Barre des tâches par profil** — chaque profil a ses propres applications épinglées ; la bascule de profil applique aussi ses épinglages, sans redémarrer Explorer.
- **Sans redémarrage d'Explorer** — les icônes apparaissent et disparaissent à la volée, aucune relance de session requise.
- **L'application vous suit** — quand vous changez de bureau virtuel, la fenêtre de DeskSphere bascule avec vous.

## Comment ça marche

DeskSphere ne redirige pas le dossier Bureau (Windows ignore les changements de registre à chaud). À la place, il déplace les fichiers d'icônes entre le bureau affiché et un espace de stockage caché par profil. Explorer voit le changement en direct.

## Barre des tâches par profil

Windows ne propose aucune API pour filtrer les applications épinglées à la barre des tâches par profil. DeskSphere contourne cette limite : dans l'onglet **Barre des tâches**, cochez les applications du profil sélectionné, et chaque bascule de profil ré-applique ses épinglages (ajouts et retraits), sans redémarrer Explorer.

- **Candidats complets** : raccourcis épinglés sous Windows et applications UWP/Store sans raccourci `.lnk` (identifiées par leur AUMID, lues depuis le blob `Taskband` et résolues via `shell:AppsFolder`, icônes comprises).
- **Disponibles entre profils** : un épinglage défini dans un profil apparaît décoché dans les autres profils ; vous pouvez l'y ajouter, ou le retirer définitivement du profil courant avec « × ».
- **Aperçu instantané** : une barre des tâches simulée (icônes seules) au-dessus de la grille des applications montre le rendu du profil ; les cartes d'icônes restent lisibles en thème clair comme en thème sombre, y compris pour les logos monochromes.
- **Sources stables** : les raccourcis volatils de `User Pinned\TaskBar` ne sont jamais réutilisés tels quels (Windows les supprime au désépinglage). DeskSphere retient le raccourci du menu Démarrer correspondant, ou sa propre copie sous `%LOCALAPPDATA%\DeskSphere\TaskbarPins\`, et répare automatiquement les anciens épinglages devenus introuvables.

L'épinglage et le désépinglage reposent sur le script du projet [Freenitial/Pin-Taskbar](https://github.com/Freenitial/Pin-Taskbar), intégré au dépôt sous `src/DeskSphere.Windows/Tools/` : il met à jour le blob `Taskband` et notifie Explorer (`PostMessage` `0x446`) sans le redémarrer. Merci à son auteur pour ce travail.

## Démarrage rapide

1. Téléchargez la dernière version depuis les [Releases](../../releases).
2. Lancez DeskSphere, créez vos profils.
3. Liez chaque profil à un bureau virtuel Windows (ou laissez le lien automatique par position).
4. Organisez vos icônes une fois — DeskSphere s'en souvient.

## Installation

1. Téléchargez `DeskSphere-Setup-<version>.exe` depuis les [Releases](../../releases) et lancez-le.
2. Installation par utilisateur, sans droits administrateur (raccourcis au menu Démarrer, désinstalleur dans « Applications installées »). Le runtime .NET est inclus dans l'exe : rien à préparer, hormis Microsoft Edge WebView2 (déjà intégré à Windows 11), utilisé par les widgets.
3. Service Windows optionnel : son exécutable est installé dans le sous-dossier `service\`. Pour l'enregistrer (droits administrateur requis) :

   ```powershell
   sc.exe create DeskSphere.Service binPath= "<dossier d'installation>\service\DeskSphere.Service.exe" start= auto
   sc.exe start DeskSphere.Service
   ```

## Options de lancement

Lancement normal : DeskSphere démarre dans la zone de notification, restaure le dernier profil actif et se relance automatiquement à chaque ouverture de session (autorun utilisateur, sans droits administrateur). Une seule instance tourne par session.

## Prérequis

- **Windows 11** requis. Selon le build, certaines fonctions se dégradent proprement :
  - build 22621 et supérieur (incl. 24H2/25H2) : création, bascule et renommage automatiques des bureaux virtuels ;
  - build 22000 : énumération seule, bascule manuelle (Ctrl+Win+Flèches) avec synchronisation automatique du profil.

## Configuration

Deux niveaux, complémentaires :

### Réglages applicatifs — `appsettings.json`

Fichier optionnel livré à côté de l'exécutable (modifiable ; les valeurs absentes gardent leur défaut). Section `DeskSphere` :

| Réglage | Défaut | Effet |
|---|---|---|
| `Logging.RetentionDays` | `7` | Conservation des journaux locaux (jours) |
| `Ui.Theme` / `Ui.Accent` / `Ui.Bundle` | `Dark` / `#6366F1` / `Classique` | Apparence au premier lancement (voir META ci-dessous) |
| `Service.PipeName` | `DeskSphere.Service` | Nom du tube nommé du service Windows optionnel — identique côté agent et côté service |
| `Paths.DatabaseFile` | *(vide)* | Chemin explicite de la base SQLite ; vide = `%LOCALAPPDATA%\DeskSphere\Database\config.db` |

Des variables d'environnement préfixées `DESKSPHERE_` surchargent le fichier (ex. `DESKSPHERE_DESKSPHERE__LOGGING__RETENTIONDAYS=30`).

### Données de profil — base SQLite locale

Stockées sous `%LOCALAPPDATA%\DeskSphere\` (jamais dans un dossier synchronisé) :

- **Profils** : fond d'écran propre à chacun, dossier d'icônes dédié (`Desktops\<slug>`), liaison optionnelle à un bureau virtuel Windows (sinon lien par position) ;
- **Icônes** : visibilité par profil et positions mémorisées par écran et DPI ;
- **Préférences d'interface** (thème, accent…) : appliquées immédiatement et mémorisées en priorité sur les valeurs par défaut du fichier ci-dessus.

### Développement

Compilation et lancement via les tâches VS Code du dépôt (`build`, `run`) ; suite de tests : `dotnet test DeskSphere.sln`.

Créer une release (installeur `.exe` joint automatiquement) : pousser un tag de version sur GitHub — `git tag v1.2.0` puis `git push origin v1.2.0` — ou déclencher manuellement le workflow « Release » depuis l'onglet Actions. Un push ordinaire sur `main` lance seulement la CI (compilation + tests), sans créer de release.

## Stack

- **WPF** (.NET 8) pour l'interface
- **SQLite** pour la persistance des profils et des positions
- **COM Windows** (IVirtualDesktopManager) pour les bureaux virtuels

---

Fait avec ❤️ pour les utilisateurs de bureaux virtuels Windows 11.
