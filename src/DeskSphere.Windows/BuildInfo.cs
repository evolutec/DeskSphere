using System.Runtime.InteropServices;

namespace DeskSphere.Windows;

/// <summary>
/// Détection de build réelle via RtlGetVersion (Environment.OSVersion peut être
/// shimé par le manifeste de compatibilité). C'est la clé de voûte de l'adaptateur
/// bureaux virtuels : AUCUNE interface interne n'est tentée hors de sa famille de build.
/// </summary>
public static class BuildInfo
{
    [StructLayout(LayoutKind.Sequential)]
    private struct RtlOsVersionInfoEx
    {
        public int DwOSVersionInfoSize;
        public uint DwMajorVersion;
        public uint DwMinorVersion;
        public uint DwBuildNumber;
        public uint DwPlatformId;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string SzCSDVersion;
        public ushort WServicePackMajor;
        public ushort WServicePackMinor;
        public ushort WSuiteMask;
        public byte WProductType;
        public byte WReserved;
    }

    [DllImport("ntdll.dll", EntryPoint = "RtlGetVersion")]
    private static extern int RtlGetVersion(ref RtlOsVersionInfoEx versionInfo);

    public static int GetBuild()
    {
        try
        {
            var info = new RtlOsVersionInfoEx { DwOSVersionInfoSize = Marshal.SizeOf<RtlOsVersionInfoEx>() };
            if (RtlGetVersion(ref info) == 0 && info.DwBuildNumber > 0)
                return (int)info.DwBuildNumber;
        }
        catch { /* fallback ci-dessous */ }
        return Environment.OSVersion.Version.Build;
    }

    /// <summary>
    /// Builds couverts par les adaptateurs internes VD : 22000 → 26999.
    /// La famille 26100 (GUID 53F5CA0B) couvre 26100–26999 selon les tables communautaires
    /// (Windhawk) et a été validée empiriquement sur build 26300 (énumération + GUID courant).
    /// </summary>
    public static bool BuildInInternalRange(int build) => build is >= 22000 and <= 26999;
}
