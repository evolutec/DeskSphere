using DeskSphere.Automation;
using Microsoft.Data.Sqlite;
using System.Text.Json;

namespace DeskSphere.Core;

/// <summary>
/// Persistance SQLite (plan §4) : WAL, clés étrangères, migrations par user_version,
/// soft-delete des profils, backup par VACUUM INTO (jamais de copie de .db ouvert).
/// Un seul écrivain attendu : l'agent de session.
/// </summary>
public sealed class DeskStore : IDisposable
{
    private readonly SqliteConnection _db;
    private bool _disposed;

    public DeskStore(string? path = null)
    {
        var dbPath = string.IsNullOrWhiteSpace(path) ? DeskPaths.ConfigDb : path;
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(dbPath))!);
        _db = new SqliteConnection($"Data Source={dbPath};Mode=ReadWriteCreate;Cache=Shared");
        _db.Open();
        using var pragma = _db.CreateCommand();
        pragma.CommandText =
            """
            PRAGMA journal_mode=WAL;
            PRAGMA foreign_keys=ON;
            PRAGMA synchronous=NORMAL;
            """;
        pragma.ExecuteNonQuery();
        Migrate();
    }

    private void Migrate()
    {
        int version;
        using (var c = _db.CreateCommand()) { c.CommandText = "PRAGMA user_version"; version = Convert.ToInt32(c.ExecuteScalar()); }
        if (version >= 3) return;
        if (version == 2)
        {
            // v3 : épinglages de la barre des tâches par profil.
            using var tx3 = _db.BeginTransaction();
            using var cmd3 = _db.CreateCommand();
            cmd3.Transaction = tx3;
            cmd3.CommandText = "ALTER TABLE DESKTOPS ADD COLUMN TaskbarPins TEXT NOT NULL DEFAULT '[]'";
            cmd3.ExecuteNonQuery();
            using var v3 = _db.CreateCommand();
            v3.Transaction = tx3;
            v3.CommandText = "PRAGMA user_version=3";
            v3.ExecuteNonQuery();
            tx3.Commit();
            return;
        }
        if (version == 1)
        {
            // v2 : catalogue d'icônes du bureau + visibilité par profil.
            using var tx2 = _db.BeginTransaction();
            using var cmd2 = _db.CreateCommand();
            cmd2.Transaction = tx2;
            cmd2.CommandText =
                """
                CREATE TABLE IF NOT EXISTS DESKTOP_ITEMS(
                  ItemKey TEXT PRIMARY KEY,
                  FileName TEXT NOT NULL,
                  Kind TEXT NOT NULL);

                CREATE TABLE IF NOT EXISTS PROFILE_ICON_VISIBILITY(
                  DesktopId TEXT NOT NULL REFERENCES DESKTOPS(Id) ON DELETE CASCADE,
                  ItemKey TEXT NOT NULL,
                  Visible INTEGER NOT NULL,
                  PRIMARY KEY(DesktopId, ItemKey));
                """;
            cmd2.ExecuteNonQuery();
            using var v2 = _db.CreateCommand();
            v2.Transaction = tx2;
            v2.CommandText = "PRAGMA user_version=2";
            v2.ExecuteNonQuery();
            tx2.Commit();
            return;
        }

        using var tx = _db.BeginTransaction();
        using var cmd = _db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText =
            """
            CREATE TABLE IF NOT EXISTS DESKTOPS(
              Id TEXT PRIMARY KEY,
              Slug TEXT NOT NULL UNIQUE,
              Name TEXT NOT NULL,
              WallpaperPath TEXT,
              DesktopFolderPath TEXT,
              VirtualDesktopGuid TEXT,
              SettingsJson TEXT NOT NULL DEFAULT '{}',
              SortOrder INTEGER NOT NULL DEFAULT 0,
              CreatedAt TEXT NOT NULL,
              UpdatedAt TEXT NOT NULL,
              DeletedAt TEXT NULL,
              TaskbarPins TEXT NOT NULL DEFAULT '[]');

            CREATE TABLE IF NOT EXISTS ICON_LAYOUTS(
              DesktopId TEXT NOT NULL REFERENCES DESKTOPS(Id) ON DELETE CASCADE,
              ItemName TEXT NOT NULL,
              MonitorId TEXT NOT NULL,
              Dpi INTEGER NOT NULL,
              PosX INTEGER NOT NULL,
              PosY INTEGER NOT NULL,
              PRIMARY KEY(DesktopId, MonitorId, ItemName));

            CREATE TABLE IF NOT EXISTS AUTOMATIONS(
              Id INTEGER PRIMARY KEY AUTOINCREMENT,
              DesktopId TEXT REFERENCES DESKTOPS(Id) ON DELETE SET NULL,
              TriggerType TEXT NOT NULL,
              ActionType TEXT NOT NULL,
              ParamsJson TEXT NOT NULL DEFAULT '{}',
              Enabled INTEGER NOT NULL DEFAULT 1,
              TimeoutSeconds INTEGER NOT NULL DEFAULT 30);

            CREATE TABLE IF NOT EXISTS SCHEDULES(
              Id INTEGER PRIMARY KEY AUTOINCREMENT,
              DesktopId TEXT REFERENCES DESKTOPS(Id) ON DELETE SET NULL,
              TimeOfDay TEXT NOT NULL,
              RunOnMissedTrigger INTEGER NOT NULL DEFAULT 0,
              LastFiredAt TEXT NULL);

            CREATE TABLE IF NOT EXISTS AUDIT_LOG(
              Id INTEGER PRIMARY KEY AUTOINCREMENT,
              At TEXT NOT NULL,
              Kind TEXT NOT NULL,
              DetailJson TEXT NOT NULL DEFAULT '{}');

            CREATE TABLE IF NOT EXISTS META(
              Key TEXT PRIMARY KEY,
              Value TEXT NOT NULL);

            CREATE TABLE IF NOT EXISTS DESKTOP_ITEMS(
              ItemKey TEXT PRIMARY KEY,
              FileName TEXT NOT NULL,
              Kind TEXT NOT NULL);

            CREATE TABLE IF NOT EXISTS PROFILE_ICON_VISIBILITY(
              DesktopId TEXT NOT NULL REFERENCES DESKTOPS(Id) ON DELETE CASCADE,
              ItemKey TEXT NOT NULL,
              Visible INTEGER NOT NULL,
              PRIMARY KEY(DesktopId, ItemKey));
            """;
        cmd.ExecuteNonQuery();
        using var v = _db.CreateCommand();
        v.Transaction = tx;
        v.CommandText = "PRAGMA user_version=2"; // v1+v2 créés ensemble sur base neuve
        v.ExecuteNonQuery();
        tx.Commit();
    }

    // ----- Profils -----

    public void UpsertProfile(DesktopProfile p)
    {
        p.UpdatedAt = DateTimeOffset.UtcNow;
        using var cmd = _db.CreateCommand();
        cmd.CommandText =
            """
            INSERT INTO DESKTOPS(Id,Slug,Name,WallpaperPath,DesktopFolderPath,VirtualDesktopGuid,SettingsJson,SortOrder,CreatedAt,UpdatedAt,DeletedAt,TaskbarPins)
            VALUES($id,$slug,$name,$wp,$folder,$vdg,$settings,$sort,$created,$updated,NULL,$pins)
            ON CONFLICT(Id) DO UPDATE SET Slug=excluded.Slug, Name=excluded.Name,
              WallpaperPath=excluded.WallpaperPath, DesktopFolderPath=excluded.DesktopFolderPath,
              VirtualDesktopGuid=excluded.VirtualDesktopGuid, SettingsJson=excluded.SettingsJson,
              SortOrder=excluded.SortOrder, UpdatedAt=excluded.UpdatedAt, DeletedAt=NULL, TaskbarPins=excluded.TaskbarPins;
            """;
        Add(cmd, "$id", p.Id);
        Add(cmd, "$slug", p.Slug);
        Add(cmd, "$name", p.Name);
        Add(cmd, "$wp", p.WallpaperPath);
        Add(cmd, "$folder", p.DesktopFolderPath);
        Add(cmd, "$vdg", p.VirtualDesktopGuid?.ToString());
        Add(cmd, "$settings", p.SettingsJson);
        Add(cmd, "$sort", p.SortOrder);
        Add(cmd, "$created", p.CreatedAt.ToString("O"));
        Add(cmd, "$updated", p.UpdatedAt.ToString("O"));
        Add(cmd, "$pins", JsonSerializer.Serialize(p.PinnedTaskbarItems));
        cmd.ExecuteNonQuery();
    }

    public IReadOnlyList<DesktopProfile> ListProfiles(bool includeDeleted = false)
    {
        var result = new List<DesktopProfile>();
        using var cmd = _db.CreateCommand();
        cmd.CommandText = includeDeleted
            ? "SELECT * FROM DESKTOPS ORDER BY SortOrder, Name"
            : "SELECT * FROM DESKTOPS WHERE DeletedAt IS NULL ORDER BY SortOrder, Name";
        using var r = cmd.ExecuteReader();
        while (r.Read()) result.Add(ReadProfile(r));
        return result;
    }

    public DesktopProfile? GetProfile(string idOrSlug)
    {
        using var cmd = _db.CreateCommand();
        cmd.CommandText = "SELECT * FROM DESKTOPS WHERE (Id=$k OR Slug=$k) AND DeletedAt IS NULL";
        Add(cmd, "$k", idOrSlug);
        using var r = cmd.ExecuteReader();
        return r.Read() ? ReadProfile(r) : null;
    }

    /// <summary>Soft-delete : le profil et ses données restent récupérables (jamais de perte sèche).</summary>
    public void SoftDeleteProfile(string id)
    {
        using var cmd = _db.CreateCommand();
        cmd.CommandText = "UPDATE DESKTOPS SET DeletedAt=$now, UpdatedAt=$now WHERE Id=$id";
        Add(cmd, "$now", DateTimeOffset.UtcNow.ToString("O"));
        Add(cmd, "$id", id);
        cmd.ExecuteNonQuery();
    }

    /// <summary>Suppression définitive : libère le slug et efface l'enregistrement du profil (et ses layouts d'icônes).</summary>
    public void DeleteProfilePermanently(string id)
    {
        using var tx = _db.BeginTransaction();
        try
        {
            using (var delIcons = _db.CreateCommand())
            {
                delIcons.Transaction = tx;
                delIcons.CommandText = "DELETE FROM ICON_LAYOUTS WHERE DesktopId=$id";
                Add(delIcons, "$id", id);
                delIcons.ExecuteNonQuery();
            }
            using (var del = _db.CreateCommand())
            {
                del.Transaction = tx;
                del.CommandText = "DELETE FROM DESKTOPS WHERE Id=$id";
                Add(del, "$id", id);
                del.ExecuteNonQuery();
            }
            tx.Commit();
            FileLog.Write("profile", $"Profil {id} supprimé définitivement (slug libéré).");
        }
        catch
        {
            tx.Rollback();
            throw;
        }
    }

    /// <summary>Nettoie la base : supprime définitivement tous les profils marqués comme supprimés (résidus). Libère leurs slugs.</summary>
    public int PurgeDeletedProfiles()
    {
        using var tx = _db.BeginTransaction();
        try
        {
            using (var delIcons = _db.CreateCommand())
            {
                delIcons.Transaction = tx;
                delIcons.CommandText = "DELETE FROM ICON_LAYOUTS WHERE DesktopId IN (SELECT Id FROM DESKTOPS WHERE DeletedAt IS NOT NULL)";
                delIcons.ExecuteNonQuery();
            }
            using (var del = _db.CreateCommand())
            {
                del.Transaction = tx;
                del.CommandText = "DELETE FROM DESKTOPS WHERE DeletedAt IS NOT NULL";
                del.ExecuteNonQuery();
            }
            tx.Commit();
            return 0; // nombre non critique, journalisé ci-dessous
        }
        catch
        {
            tx.Rollback();
            throw;
        }
    }

    // ----- Icônes -----

    public void SaveIconLayout(string desktopId, IEnumerable<IconLayoutItem> items)
    {
        using var tx = _db.BeginTransaction();
        // Étape 1 : Supprimer les anciennes positions de ce profil uniquement
        using (var del = _db.CreateCommand())
        {
            del.Transaction = tx;
            del.CommandText = "DELETE FROM ICON_LAYOUTS WHERE DesktopId=$id";
            Add(del, "$id", desktopId);
            int deleted = del.ExecuteNonQuery();
            // Journaliser si suppression inattendue (peut indiquer problème d'ID de profil)
            if (deleted < 0) deleted = 0;
            FileLog.Write("icons", $"SaveIconLayout: supprimé {deleted} anciennes lignes pour le profil {desktopId}");
        }

        // Étape 2 : Insérer les nouvelles positions pour ce profil uniquement
        foreach (var it in items)
        {
            using var cmd = _db.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText =
                "INSERT INTO ICON_LAYOUTS(DesktopId,ItemName,MonitorId,Dpi,PosX,PosY) VALUES($id,$name,$mon,$dpi,$x,$y)";
            Add(cmd, "$id", desktopId); Add(cmd, "$name", it.ItemName); Add(cmd, "$mon", it.MonitorId);
            Add(cmd, "$dpi", it.Dpi); Add(cmd, "$x", it.PosX); Add(cmd, "$y", it.PosY);
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
        FileLog.Write("icons", $"SaveIconLayout: positions sauvegardées pour le profil {desktopId} ({items.Count()} icônes)");
    }

    /// <summary>Upsert de la position d'UN SEUL icône (gestion individuelle) : les autres lignes du layout sont intactes.</summary>
    public void SaveIconLayoutItem(string desktopId, IconLayoutItem item)
    {
        using var tx = _db.BeginTransaction();
        using (var del = _db.CreateCommand())
        {
            del.Transaction = tx;
            del.CommandText = "DELETE FROM ICON_LAYOUTS WHERE DesktopId=$id AND ItemName=$name COLLATE NOCASE";
            Add(del, "$id", desktopId); Add(del, "$name", item.ItemName);
            del.ExecuteNonQuery();
        }
        using var cmd = _db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText =
            "INSERT OR REPLACE INTO ICON_LAYOUTS(DesktopId,ItemName,MonitorId,Dpi,PosX,PosY) VALUES($id,$name,$mon,$dpi,$x,$y)";
        Add(cmd, "$id", desktopId); Add(cmd, "$name", item.ItemName); Add(cmd, "$mon", item.MonitorId);
        Add(cmd, "$dpi", item.Dpi); Add(cmd, "$x", item.PosX); Add(cmd, "$y", item.PosY);
        cmd.ExecuteNonQuery();
        tx.Commit();
    }

    public IReadOnlyList<IconLayoutItem> LoadIconLayout(string desktopId)
    {
        var result = new List<IconLayoutItem>();
        using var cmd = _db.CreateCommand();
        cmd.CommandText = "SELECT ItemName,MonitorId,Dpi,PosX,PosY FROM ICON_LAYOUTS WHERE DesktopId=$id";
        Add(cmd, "$id", desktopId);
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            result.Add(new IconLayoutItem(r.GetString(0), r.GetString(1), r.GetInt32(2), r.GetInt32(3), r.GetInt32(4)));
        }
        return result;
    }

    private IReadOnlySet<string> HiddenSnapshotNames(string desktopId)
    {
        var visibility = GetIconVisibilityMap(desktopId);
        var hidden = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var visible = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in ListCatalogItems())
        {
            bool isHidden = item.Kind != DesktopItemKind.Public &&
                visibility.TryGetValue(item.ItemKey, out bool shown) && !shown;
            var names = isHidden ? hidden : visible;
            names.Add(item.FileName);
            names.Add(Path.GetFileNameWithoutExtension(item.FileName));
        }
        hidden.ExceptWith(visible);
        return hidden;
    }

    public IReadOnlyList<IconLayoutItem> LoadVisibleIconLayout(string desktopId)
    {
        var hidden = HiddenSnapshotNames(desktopId);
        return LoadIconLayout(desktopId).Where(i => !hidden.Contains(i.ItemName)).ToList();
    }

    public void SaveVisibleIconLayout(string desktopId, IEnumerable<IconLayoutItem> items)
    {
        var visible = items.ToList();
        var names = visible.Select(i => i.ItemName).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var hidden = HiddenSnapshotNames(desktopId);
        visible.AddRange(LoadIconLayout(desktopId).Where(i => hidden.Contains(i.ItemName) && !names.Contains(i.ItemName)));
        SaveIconLayout(desktopId, visible);
    }

    // Helper to count rows for a given DesktopId (for logging purposes)
    private int CountIconLayoutRows(string desktopId)
    {
        try
        {
            using var cmd = _db.CreateCommand();
            cmd.CommandText = "SELECT COUNT(*) FROM ICON_LAYOUTS WHERE DesktopId=$id";
            Add(cmd, "$id", desktopId);
            return Convert.ToInt32(cmd.ExecuteScalar());
        }
        catch { return 0; }
    }

    /// <summary>
    /// Noms attendus sur l'écran du bureau pour un profil (noms snapshot Explorer :
    /// fichier sans .lnk ; publics toujours présents, User selon visibilité du profil).
    /// Sert de garde-fou aux captures de positions : un snapshot contenant un nom
    /// étranger à cet ensemble montre un AUTRE profil/VD — ne jamais l'enregistrer.
    /// </summary>
    public IReadOnlySet<string> ExpectedSnapshotNames(string desktopId)
    {
        var visibility = GetIconVisibilityMap(desktopId);
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in ListCatalogItems())
        {
            bool visible = item.Kind == DesktopItemKind.Public
                || !visibility.TryGetValue(item.ItemKey, out bool v) || v;
            if (!visible) continue;
            // Explorer affiche les noms SANS extension connue (.lnk, .txt… masqués) :
            // on ajoute la forme complète ET la forme sans extension pour matcher le snapshot.
            set.Add(item.FileName);
            set.Add(Path.GetFileNameWithoutExtension(item.FileName));
        }
        return set;
    }

    // ----- Automatisations / planifications -----

    public int AddAutomation(AutomationRule rule)
    {
        using var cmd = _db.CreateCommand();
        cmd.CommandText =
            "INSERT INTO AUTOMATIONS(DesktopId,TriggerType,ActionType,ParamsJson,Enabled,TimeoutSeconds) VALUES($d,$t,$a,$p,$e,$to); SELECT last_insert_rowid()";
        Add(cmd, "$d", rule.DesktopId); Add(cmd, "$t", rule.TriggerType.ToString());
        Add(cmd, "$a", rule.ActionType.ToString()); Add(cmd, "$p", rule.ParamsJson);
        Add(cmd, "$e", rule.Enabled ? 1 : 0); Add(cmd, "$to", rule.TimeoutSeconds);
        return Convert.ToInt32(cmd.ExecuteScalar());
    }

    public IReadOnlyList<AutomationRule> ListAutomations(string? desktopId = null)
    {
        var result = new List<AutomationRule>();
        using var cmd = _db.CreateCommand();
        cmd.CommandText = desktopId is null
            ? "SELECT * FROM AUTOMATIONS ORDER BY Id"
            : "SELECT * FROM AUTOMATIONS WHERE DesktopId=$d ORDER BY Id";
        if (desktopId is not null) Add(cmd, "$d", desktopId);
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            result.Add(new AutomationRule
            {
                Id = r.GetInt32(0),
                DesktopId = r.IsDBNull(1) ? null : r.GetString(1),
                TriggerType = Enum.Parse<TriggerType>(r.GetString(2)),
                ActionType = Enum.Parse<ActionType>(r.GetString(3)),
                ParamsJson = r.GetString(4),
                Enabled = r.GetInt32(5) != 0,
                TimeoutSeconds = r.GetInt32(6),
            });
        }
        return result;
    }

    public void DeleteAutomation(int id)
    {
        using var cmd = _db.CreateCommand();
        cmd.CommandText = "DELETE FROM AUTOMATIONS WHERE Id=$id";
        Add(cmd, "$id", id);
        cmd.ExecuteNonQuery();
    }

    public int AddSchedule(ScheduleEntry s)
    {
        using var cmd = _db.CreateCommand();
        cmd.CommandText =
            "INSERT INTO SCHEDULES(DesktopId,TimeOfDay,RunOnMissedTrigger,LastFiredAt) VALUES($d,$t,$m,$last); SELECT last_insert_rowid()";
        Add(cmd, "$d", s.DesktopId); Add(cmd, "$t", s.TimeOfDay);
        Add(cmd, "$m", s.RunOnMissedTrigger ? 1 : 0);
        Add(cmd, "$last", s.LastFiredAt?.ToString("O"));
        return Convert.ToInt32(cmd.ExecuteScalar());
    }

    public IReadOnlyList<ScheduleEntry> ListSchedules()
    {
        var result = new List<ScheduleEntry>();
        using var cmd = _db.CreateCommand();
        cmd.CommandText = "SELECT * FROM SCHEDULES ORDER BY Id";
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            result.Add(new ScheduleEntry
            {
                Id = r.GetInt32(0),
                DesktopId = r.IsDBNull(1) ? null : r.GetString(1),
                TimeOfDay = r.GetString(2),
                RunOnMissedTrigger = r.GetInt32(3) != 0,
                LastFiredAt = r.IsDBNull(4) ? null : DateTimeOffset.Parse(r.GetString(4)),
            });
        }
        return result;
    }

    public void MarkScheduleFired(int id, DateTimeOffset at)
    {
        using var cmd = _db.CreateCommand();
        cmd.CommandText = "UPDATE SCHEDULES SET LastFiredAt=$at WHERE Id=$id";
        Add(cmd, "$at", at.ToString("O")); Add(cmd, "$id", id);
        cmd.ExecuteNonQuery();
    }

    // ----- META / audit / backup -----

    public string? GetMeta(string key)
    {
        using var cmd = _db.CreateCommand();
        cmd.CommandText = "SELECT Value FROM META WHERE Key=$k";
        Add(cmd, "$k", key);
        return cmd.ExecuteScalar() as string;
    }

    public void SetMeta(string key, string value)
    {
        using var cmd = _db.CreateCommand();
        cmd.CommandText =
            "INSERT INTO META(Key,Value) VALUES($k,$v) ON CONFLICT(Key) DO UPDATE SET Value=excluded.Value";
        Add(cmd, "$k", key); Add(cmd, "$v", value);
        cmd.ExecuteNonQuery();
    }

    /// <summary>Dict des META dont la clé commence par prefix (ex. scripts PowerShell approuvés par hash).</summary>
    public IReadOnlyDictionary<string, string> ListMetaByPrefix(string prefix)
    {
        var result = new Dictionary<string, string>();
        using var cmd = _db.CreateCommand();
        cmd.CommandText = "SELECT Key,Value FROM META WHERE Key LIKE $p";
        Add(cmd, "$p", prefix + "%");
        using var r = cmd.ExecuteReader();
        while (r.Read()) result[r.GetString(0)] = r.GetString(1);
        return result;
    }

    public void Audit(string kind, string detailJson = "{}")
    {
        using var cmd = _db.CreateCommand();
        cmd.CommandText = "INSERT INTO AUDIT_LOG(At,Kind,DetailJson) VALUES($at,$k,$d)";
        Add(cmd, "$at", DateTimeOffset.UtcNow.ToString("O"));
        Add(cmd, "$k", kind); Add(cmd, "$d", detailJson);
        cmd.ExecuteNonQuery();
    }

    /// <summary>Backup cohérent via VACUUM INTO (l'API SQLite garantit un fichier fermé et complet).</summary>
    public void BackupTo(string destinationPath)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(destinationPath))!);
        if (File.Exists(destinationPath)) File.Delete(destinationPath);
        using var cmd = _db.CreateCommand();
        cmd.CommandText = $"VACUUM INTO '{destinationPath.Replace("'", "''")}'";
        cmd.ExecuteNonQuery();
    }

    // ----- Catalogue d'icônes / visibilité par profil -----

    public void UpsertCatalogItems(IEnumerable<DesktopCatalogItem> items)
    {
        using var cmd = _db.CreateCommand();
        cmd.CommandText =
            """
            INSERT INTO DESKTOP_ITEMS(ItemKey,FileName,Kind) VALUES($k,$n,$kind)
            ON CONFLICT(ItemKey) DO UPDATE SET FileName=excluded.FileName, Kind=excluded.Kind;
            """;
        foreach (var item in items)
        {
            cmd.Parameters.Clear();
            Add(cmd, "$k", item.ItemKey);
            Add(cmd, "$n", item.FileName);
            Add(cmd, "$kind", item.Kind.ToString());
            cmd.ExecuteNonQuery();
        }
    }

    /// <summary>Supprime les entrées du catalogue absentes de l'ensemble fourni (fichier disparu de tous les dossiers).</summary>
    public int DeleteCatalogItemsNotIn(IReadOnlySet<string> keepKeys)
    {
        var stale = ListCatalogItems()
            .Where(i => !keepKeys.Contains(i.ItemKey))
            .Select(i => i.ItemKey).ToList();
        if (stale.Count == 0) return 0;
        using var cmd = _db.CreateCommand();
        cmd.CommandText = "DELETE FROM DESKTOP_ITEMS WHERE ItemKey=$k";
        foreach (string k in stale)
        {
            cmd.Parameters.Clear();
            Add(cmd, "$k", k);
            cmd.ExecuteNonQuery();
        }
        return stale.Count;
    }

    public IReadOnlyList<DesktopCatalogItem> ListCatalogItems()
    {
        var result = new List<DesktopCatalogItem>();
        using var cmd = _db.CreateCommand();
        cmd.CommandText = "SELECT ItemKey,FileName,Kind FROM DESKTOP_ITEMS ORDER BY Kind, FileName";
        using var r = cmd.ExecuteReader();
        while (r.Read())
            result.Add(new DesktopCatalogItem(r.GetString(0), r.GetString(1), Enum.Parse<DesktopItemKind>(r.GetString(2))));
        return result;
    }

    public void SetIconVisibility(string desktopId, string itemKey, bool visible)
    {
        using var cmd = _db.CreateCommand();
        cmd.CommandText =
            """
            INSERT INTO PROFILE_ICON_VISIBILITY(DesktopId,ItemKey,Visible) VALUES($d,$k,$v)
            ON CONFLICT(DesktopId,ItemKey) DO UPDATE SET Visible=excluded.Visible;
            """;
        Add(cmd, "$d", desktopId);
        Add(cmd, "$k", itemKey);
        Add(cmd, "$v", visible ? 1 : 0);
        cmd.ExecuteNonQuery();
    }

    /// <summary>Visibilité explicite du profil (les clés absentes signifient « visible » par défaut).</summary>
    public IReadOnlyDictionary<string, bool> GetIconVisibilityMap(string desktopId)
    {
        var result = new Dictionary<string, bool>();
        using var cmd = _db.CreateCommand();
        cmd.CommandText = "SELECT ItemKey,Visible FROM PROFILE_ICON_VISIBILITY WHERE DesktopId=$d";
        Add(cmd, "$d", desktopId);
        using var r = cmd.ExecuteReader();
        while (r.Read()) result[r.GetString(0)] = r.GetInt32(1) != 0;
        return result;
    }

    // ----- helpers -----

    private static DesktopProfile ReadProfile(SqliteDataReader r)
    {
        // Indices alignés sur le schéma : Id,Slug,Name,WallpaperPath,DesktopFolderPath,VirtualDesktopGuid,SettingsJson,SortOrder,CreatedAt,UpdatedAt,DeletedAt
        return new DesktopProfile
        {
            Id = r.GetString(0),
            Slug = r.GetString(1),
            Name = r.GetString(2),
            WallpaperPath = r.IsDBNull(3) ? null : r.GetString(3),
            DesktopFolderPath = r.IsDBNull(4) ? null : r.GetString(4),
            VirtualDesktopGuid = r.IsDBNull(5) ? null : Guid.Parse(r.GetString(5)),
            SettingsJson = r.GetString(6),
            SortOrder = r.GetInt32(7),
            CreatedAt = DateTimeOffset.Parse(r.GetString(8)),
            UpdatedAt = DateTimeOffset.Parse(r.GetString(9)),
            DeletedAt = r.IsDBNull(10) ? null : DateTimeOffset.Parse(r.GetString(10)),
            PinnedTaskbarItems = r.IsDBNull(11) ? new() : JsonSerializer.Deserialize<List<string>>(r.GetString(11)) ?? new(),
        };
    }

    private static void Add(SqliteCommand cmd, string name, object? value)
    {
        var p = cmd.CreateParameter();
        p.ParameterName = name;
        p.Value = value ?? DBNull.Value;
        cmd.Parameters.Add(p);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _db.Dispose();
    }
}
