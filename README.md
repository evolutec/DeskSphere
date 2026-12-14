# DeskSphere

<img src="src/DeskSphere.App/Resources/logo%20192-192.png" width="96" height="96" alt="Logo DeskSphere" align="right" />

> Un bureau, une ambiance. DeskSphere mémorise et restaure vos icônes de bureau Windows par profil et par bureau virtuel.

## Le problème

Windows ne gère pas nativement les icônes de bureau par profil ni par bureau virtuel.  
Quand vous passez de "Travail" à "Perso" (Ctrl+Win+Flèches), toutes vos icônes restent mélangées sur le même bureau.

## Ce que fait DeskSphere

- **Chaque bureau virtuel a ses propres icônes et son propre fond d'écran** — basculez d'un bureau à l'autre, votre bureau personnalisé  vous attend.
- **Profils indépendants** — créez des profils (Travail, Jeux, Admin…) avec chacun son fond d'écran, ses icônes visibles et ses positions mémorisées.
- **Sans redémarrage d'Explorer** — les icônes apparaissent et disparaissent à la volée, aucune relance de session requise.
- **L'application vous suit** — quand vous changez de bureau virtuel, la fenêtre de DeskSphere bascule avec vous.

## Comment ça marche

DeskSphere ne redirige pas le dossier Bureau (Windows ignore les changements de registre à chaud). À la place, il déplace les fichiers d'icônes entre le bureau affiché et un espace de stockage caché par profil. Explorer voit le changement en direct.

## Démarrage rapide

1. Téléchargez la dernière version depuis les [Releases](../../releases).
2. Lancez DeskSphere, créez vos profils.
3. Liez chaque profil à un bureau virtuel Windows (ou laissez le lien automatique par position).
4. Organisez vos icônes une fois — DeskSphere s'en souvient.

## Stack

- **WPF** (.NET 8) pour l'interface
- **SQLite** pour la persistance des profils et des positions
- **COM Windows** (IVirtualDesktopManager) pour les bureaux virtuels

---

Fait avec ❤️ pour les utilisateurs de bureaux virtuels Windows 11.
