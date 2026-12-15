using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using DeskSphere.Core;
using Microsoft.Win32;

namespace DeskSphere.Windows;

/// <summary>Un épinglage lu dans le blob registre Taskband (Favorites).</summary>
public sealed class TaskbandPinnedEntry
{
    /// <summary>Chemin fichier résolu depuis le PIDL, ou null pour les épinglages AUMID purs (apps UWP/Store).</summary>
    public string? Path { get; set; }
    /// <summary>AppID (bloc BEEF001D du dernier SHITEMID), "" si absent.</summary>
    public string AppId { get; set; } = "";
    /// <summary>Vrai si l'entrée est « retired » (bloc BEEF002C : raccourci tombstoné, icône masquée par Windows).</summary>
    public bool Retired { get; set; }
    internal int Csidl { get; set; }
    internal byte[] Pidl { get; set; } = Array.Empty<byte>();
}

/// <summary>
/// Lit les épinglages RÉELS de la barre des tâches dans HKCU\…\Explorer\Taskband (valeur Favorites).
///
/// Pourquoi : la liste de l'onglet était construite uniquement depuis les .lnk de
/// User Pinned\TaskBar. Or les applications UWP/Store épinglées (Netflix, Microsoft Store,
/// ChatGPT…) n'ont AUCUN .lnk : leur épinglage est une entrée du blob avec un AppID
/// (BEEF001D). Résultat : des icônes visibles dans la barre des tâches mais absentes de la
/// liste, et jamais retirées lors d'un switch de profil. Ces entrées sont restituées ici
/// sous la forme « shell:AppsFolder\&lt;AUMID&gt; », format que Pin-Taskbar épingle/désépingle.
/// </summary>
public static class TaskbandPinnedReader
{
    private const string TaskbandSubKey = @"Software\Microsoft\Windows\CurrentVersion\Explorer\Taskband";

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHGetSpecialFolderLocation(IntPtr hwnd, int csidl, out IntPtr ppidl);
    [DllImport("shell32.dll")]
    private static extern IntPtr ILCombine(IntPtr pidl1, IntPtr pidl2);
    [DllImport("shell32.dll")]
    private static extern void ILFree(IntPtr pidl);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool SHGetPathFromIDListW(IntPtr pidl, StringBuilder pszPath);

    /// <summary>Entrées épinglées de l'utilisateur courant, chemins résolus quand ils existent.</summary>
    public static List<TaskbandPinnedEntry> ReadCurrentUserEntries()
    {
        byte[]? blob;
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(TaskbandSubKey, writable: false);
            blob = key?.GetValue("Favorites") as byte[];
        }
        catch (Exception ex)
        {
            FileLog.Write("taskbarpins", $"Lecture du blob Taskband échouée : {ex.Message}");
            return new List<TaskbandPinnedEntry>();
        }
        if (blob is null || blob.Length == 0) return new List<TaskbandPinnedEntry>();

        var entries = ParseFavoritesBlob(blob);
        foreach (var entry in entries)
        {
            try { entry.Path = ResolveEntryPath(entry.Csidl, entry.Pidl); }
            catch (Exception ex)
            {
                FileLog.Write("taskbarpins", $"Résolution PIDL Taskband échouée : {ex.Message}");
                entry.Path = null;
            }
            if (string.IsNullOrWhiteSpace(entry.Path)) entry.Path = null;
        }
        return entries;
    }

    /// <summary>
    /// Parse le blob Favorites : entrées [CSIDL 1][uint32 taille PIDL][PIDL]… terminées par 0xFF.
    /// Tolérant aux entrées malformées (arrêt propre, jamais d'exception) — c'est un lecteur d'UI.
    /// </summary>
    internal static List<TaskbandPinnedEntry> ParseFavoritesBlob(byte[] favorites)
    {
        var entries = new List<TaskbandPinnedEntry>();
        int pos = 0;
        while (pos < favorites.Length)
        {
            if (favorites[pos] == 0xFF && pos == favorites.Length - 1) break; // terminateur final
            if (pos + 5 > favorites.Length) break;
            int csidl = favorites[pos];
            int pidlSize = (int)BitConverter.ToUInt32(favorites, pos + 1);
            if (pidlSize < 2 || pidlSize > favorites.Length - pos - 5) break;
            var pidl = new byte[pidlSize];
            Array.Copy(favorites, pos + 5, pidl, 0, pidlSize);

            var entry = new TaskbandPinnedEntry { Csidl = csidl, Pidl = pidl };
            byte[]? last = LastItem(pidl);
            if (last is not null)
            {
                entry.AppId = ItemAppId(last);
                entry.Retired = FindBlock(last, 0xBEEF002C) >= 0;
            }
            entries.Add(entry);
            pos += 5 + pidlSize;
        }
        return entries;
    }

    private static byte[]? LastItem(byte[] pidl)
    {
        int pos = 0, last = -1;
        while (pos + 2 <= pidl.Length)
        {
            int size = BitConverter.ToUInt16(pidl, pos);
            if (size == 0) break;
            if (size < 2 || pos + size > pidl.Length) return null;
            last = pos;
            pos += size;
        }
        if (last < 0 || pos == last) return null;
        var item = new byte[pos - last];
        Array.Copy(pidl, last, item, 0, item.Length);
        return item;
    }

    private static int FindBlock(byte[] item, uint signature)
    {
        if (item.Length < 12) return -1;
        int first = BitConverter.ToUInt16(item, item.Length - 2);
        if (first < 4 || first >= item.Length) return -1;
        for (int pos = first; pos + 8 <= item.Length;)
        {
            int size = BitConverter.ToUInt16(item, pos);
            if (size < 8 || pos + size > item.Length) return -1;
            if (BitConverter.ToUInt32(item, pos + 4) == signature) return pos;
            pos += size;
        }
        return -1;
    }

    private static string ItemAppId(byte[] item)
    {
        int pos = FindBlock(item, 0xBEEF001D);
        if (pos < 0) return "";
        int end = pos + BitConverter.ToUInt16(item, pos);
        if (end < pos + 12) return "";
        int stop = pos + 10;
        while (stop + 1 < end && (item[stop] != 0 || item[stop + 1] != 0)) stop += 2;
        string appId = Encoding.Unicode.GetString(item, pos + 10, stop - pos - 10);
        // Le dernier WORD de l'item porte l'offset du premier bloc (écrasant le \0 final) :
        // ne garder que les caractères imprimables de l'AppID.
        int len = appId.Length;
        while (len > 0 && appId[len - 1] < ' ') len--;
        return appId[..len];
    }

    private static string? ResolveEntryPath(int csidl, byte[] pidl)
    {
        // PIDLcopié en mémoire + terminateur WORD supplémentaire, comme le fait l'outil Pin-Taskbar.
        IntPtr local = Marshal.AllocCoTaskMem(pidl.Length + 2);
        try
        {
            Marshal.Copy(pidl, 0, local, pidl.Length);
            Marshal.WriteInt16(local, pidl.Length, 0);

            IntPtr absolute;
            IntPtr root = IntPtr.Zero;
            if (csidl == 0)
            {
                absolute = local;
            }
            else
            {
                if (SHGetSpecialFolderLocation(IntPtr.Zero, csidl, out root) != 0) return null;
                absolute = ILCombine(root, local);
                if (absolute == IntPtr.Zero) return null;
            }
            try
            {
                var sb = new StringBuilder(1024);
                return SHGetPathFromIDListW(absolute, sb) && sb.Length > 0 ? sb.ToString() : null;
            }
            finally
            {
                if (absolute != local) ILFree(absolute);
                if (root != IntPtr.Zero) ILFree(root);
            }
        }
        finally { Marshal.FreeCoTaskMem(local); }
    }

    // ----- Noms d'affichage AppsFolder (AUMID -> nom), en cache pour la session -----

    private static Dictionary<string, string>? _appsFolderNames;
    private static readonly object _appsFolderLock = new();

    /// <summary>Dictionnaire AUMID → nom d'affichage via shell:AppsFolder (COM), mis en cache session.</summary>
    public static Dictionary<string, string> GetAppsFolderDisplayNames()
    {
        lock (_appsFolderLock)
        {
            if (_appsFolderNames is not null) return _appsFolderNames;
            var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                Type? shellType = Type.GetTypeFromProgID("Shell.Application");
                if (shellType is not null)
                {
                    dynamic shell = Activator.CreateInstance(shellType)!;
                    dynamic folder = shell.Namespace("shell:AppsFolder");
                    if (folder is not null)
                    {
                        dynamic items = folder.Items();
                        int count = (int)items.Count;
                        for (int i = 0; i < count; i++)
                        {
                            dynamic item = items.Item(i);
                            string? name = item?.Name as string;
                            string? path = item?.Path as string;
                            if (!string.IsNullOrWhiteSpace(name) && !string.IsNullOrWhiteSpace(path))
                                result[path!] = name!;
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                FileLog.Write("taskbarpins", $"Énumération shell:AppsFolder échouée : {ex.Message}");
            }
            _appsFolderNames = result;
            return _appsFolderNames;
        }
    }
}
