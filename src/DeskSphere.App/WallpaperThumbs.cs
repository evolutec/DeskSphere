using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Windows.Media.Imaging;
using DeskSphere.Core;

namespace DeskSphere.App;

/// <summary>
/// Cache de miniatures décodées à taille réduite pour l'onglet « Fonds d'écran ».
///
/// Sans cela, chaque vignette référence le JPEG plein format : WPF décode l'image
/// entière (1920 px+) sur le thread UI puis la réduit à 200×113 — très lent à
/// l'ouverture de l'onglet. Ici :
/// - le décodage se fait avec <c>DecodePixelWidth</c> : le codec réduit pendant le
///   décodage (beaucoup moins de pixels manipulés) ;
/// - la miniature est écrite en JPEG dans %LocalAppData%\DeskSphere\thumbs\,
///   indexée par chemin + taille + date de modification du fichier source :
///   les ouvertures suivantes chargent un petit fichier déjà réduit ;
/// - le bitmap retourné est <c>Freeze()</c> : utilisable depuis n'importe quel thread.
/// </summary>
public static class WallpaperThumbs
{
    private static string CacheDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "DeskSphere", "thumbs");

    /// <summary>
    /// Retourne la miniature de <paramref name="sourcePath"/> décodée à
    /// <paramref name="pixelWidth"/> px de large (gelée, thread-safe), ou null si le
    /// fichier est illisible. Peut être appelé depuis un thread d'arrière-plan.
    /// </summary>
    public static BitmapSource? GetOrCreate(string sourcePath, int pixelWidth = 400)
    {
        try
        {
            var fi = new FileInfo(sourcePath);
            if (!fi.Exists) return null;

            string cacheFile = Path.Combine(CacheDir, CacheFileName(sourcePath, pixelWidth, fi));
            if (File.Exists(cacheFile))
            {
                var cached = Decode(cacheFile, pixelWidth);
                if (cached != null) return cached;
            }

            var bmp = Decode(sourcePath, pixelWidth);
            if (bmp == null) return null;
            TryWriteCache(cacheFile, bmp);
            return bmp;
        }
        catch (Exception ex)
        {
            FileLog.Write("wallpapers", $"Miniature illisible ({sourcePath}) :{Environment.NewLine}{ex}");
            return null;
        }
    }

    /// <summary>Supprime toutes les miniatures en cache d'un fichier source (toutes largeurs).</summary>
    public static void Delete(string sourcePath)
    {
        try
        {
            using var sha = SHA256.Create();
            string hash = Convert.ToHexString(
                sha.ComputeHash(Encoding.UTF8.GetBytes(sourcePath)))[..16];
            foreach (var f in Directory.GetFiles(CacheDir, hash + "_*.jpg"))
            {
                try { File.Delete(f); } catch { /* déjà supprimé/verrouillé : sans gravité */ }
            }
        }
        catch
        {
            // Cache best-effort : un échec ici ne doit jamais bloquer la suppression du fond.
        }
    }

    private static string CacheFileName(string sourcePath, int pixelWidth, FileInfo fi)
    {
        using var sha = SHA256.Create();
        string hash = Convert.ToHexString(
            sha.ComputeHash(Encoding.UTF8.GetBytes(sourcePath)))[..16];
        return $"{hash}_{pixelWidth}_{fi.Length}_{fi.LastWriteTimeUtc.Ticks}.jpg";
    }

    private static BitmapSource? Decode(string path, int pixelWidth)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        var bmp = new BitmapImage();
        bmp.BeginInit();
        bmp.CacheOption = BitmapCacheOption.OnLoad;
        // NB : ne pas utiliser BitmapCreateOptions.IgnoreImageCache avec un
        // StreamSource : sans Uri, FinalizeCreation plante dans
        // ImagingCache.RemoveFromCache (clé null).
        bmp.StreamSource = fs;
        // Le codec JPEG/PNG réduit pendant le décodage : on ne manipule jamais
        // le bitmap pleine résolution.
        bmp.DecodePixelWidth = pixelWidth;
        bmp.EndInit();
        bmp.Freeze();
        return bmp;
    }

    private static void TryWriteCache(string cacheFile, BitmapSource bmp)
    {
        try
        {
            Directory.CreateDirectory(CacheDir);
            var encoder = new JpegBitmapEncoder { QualityLevel = 82 };
            encoder.Frames.Add(BitmapFrame.Create(bmp));
            // Écriture atomique via fichier temporaire : pas de fichier cache tronqué
            // si l'app se termine pendant l'encodage.
            string tmp = cacheFile + ".tmp";
            using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write))
                encoder.Save(fs);
            File.Move(tmp, cacheFile, overwrite: true);
        }
        catch
        {
            // Cache disque best-effort : le décodage direct reste fonctionnel.
        }
    }
}
