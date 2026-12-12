using System.Runtime.InteropServices;

namespace DeskSphere.Windows;

/// <summary>
/// Wallpaper par écran via IDesktopWallpaper (API publique, Win8+).
/// GUID vérifiés : CLSID {C2CF3110-460E-4fc1-B9D0-8A1C0C9CC4BD},
/// IID {B92B56A9-8B55-4E14-9A89-0199BBB6F93B}. Ordre des méthodes = ordre vtable.
/// Aucune notion de bureau virtuel ici : ré-application au switch (plan §2.1).
/// </summary>
public static class WallpaperService
{
    [StructLayout(LayoutKind.Sequential)]
    private struct Rect { public int Left, Top, Right, Bottom; }

    [ComImport]
    [Guid("C2CF3110-460E-4FC1-B9D0-8A1C0C9CC4BD")]
    private class DesktopWallpaperClass { }

    [ComImport]
    [Guid("B92B56A9-8B55-4E14-9A89-0199BBB6F93B")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    [CoClass(typeof(DesktopWallpaperClass))]
    private interface IDesktopWallpaper
    {
        void SetWallpaper([MarshalAs(UnmanagedType.LPWStr)] string monitorID, [MarshalAs(UnmanagedType.LPWStr)] string wallpaper);
        [return: MarshalAs(UnmanagedType.LPWStr)] string GetWallpaper([MarshalAs(UnmanagedType.LPWStr)] string monitorID);
        [return: MarshalAs(UnmanagedType.LPWStr)] string GetMonitorDevicePathAt(int monitorIndex);
        [return: MarshalAs(UnmanagedType.U4)] uint GetMonitorDevicePathCount();
        void GetMonitorRECT([MarshalAs(UnmanagedType.LPWStr)] string monitorID, out Rect rect);
        void SetBackgroundColor(uint color);
        [return: MarshalAs(UnmanagedType.U4)] uint GetBackgroundColor();
        void SetPosition(int position);
        [return: MarshalAs(UnmanagedType.I4)] int GetPosition();
        void SetSlideshow(IntPtr items); // IShellItemArray* ; IntPtr.Zero = pas de diaporama
        [return: MarshalAs(UnmanagedType.IUnknown)] object? GetSlideshow();
        void SetSlideshowOptions(int options, uint interval);
        [return: MarshalAs(UnmanagedType.I4)] int GetSlideshowOptions(out uint interval);
        void AdvanceSlideshow([MarshalAs(UnmanagedType.LPWStr)] string? monitorId, int direction);
        [return: MarshalAs(UnmanagedType.U4)] uint GetStatus();
        void Enable([MarshalAs(UnmanagedType.Bool)] bool enable);
    }

    // Instanciation via le CLSID (recommandé) plutôt que via le type RCW privé :
    // Activator.CreateInstance sur un type non public peut échouer selon le runtime.
    private static IDesktopWallpaper Create()
    {
        var type = Type.GetTypeFromCLSID(new Guid("C2CF3110-460E-4FC1-B9D0-8A1C0C9CC4BD"))!;
        return (IDesktopWallpaper)Activator.CreateInstance(type)!;
    }

    /// <summary>Applique le wallpaper à tous les écrans et coupe le diaporama Windows.</summary>
    public static void SetForAllMonitors(string wallpaperPath)
    {
        if (!File.Exists(wallpaperPath))
            throw new FileNotFoundException("Wallpaper introuvable.", wallpaperPath);

        try
        {
            var wp = Create();
            try { wp.SetSlideshow(IntPtr.Zero); }
            catch { /* le diaporama n'est peut-être pas actif : non bloquant */ }

            uint count = wp.GetMonitorDevicePathCount();
            if (count == 0)
            {
                wp.SetWallpaper("", wallpaperPath);
            }
            else
            {
                for (uint i = 0; i < count; i++)
                {
                    var monitorId = wp.GetMonitorDevicePathAt((int)i);
                    wp.SetWallpaper(monitorId, wallpaperPath);
                }
            }
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException)
        {
            // Fallback historique (écran principal uniquement) si le COM échoue.
            if (!SetViaSpi(wallpaperPath))
                throw new InvalidOperationException($"IDesktopWallpaper a échoué et le fallback a échoué : {ex.Message}", ex);
        }
        finally
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }
    }

    public static string? TryGetCurrent(string monitorId = "")
    {
        try { return Create().GetWallpaper(monitorId); }
        catch { return null; }
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool SystemParametersInfo(uint uiAction, uint uiParam, string pvParam, uint fWinIni);

    private const uint SpiSetDeskWallpaper = 0x0014;
    private const uint SpifUpdateIniFile = 0x01;
    private const uint SpifSendChange = 0x02;

    private static bool SetViaSpi(string path) =>
        SystemParametersInfo(SpiSetDeskWallpaper, 0, path, SpifUpdateIniFile | SpifSendChange);
}
