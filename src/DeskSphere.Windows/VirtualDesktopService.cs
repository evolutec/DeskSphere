using System.Runtime.InteropServices;
using DeskSphere.Core;

namespace DeskSphere.Windows;

/// <summary>
/// Bureaux virtuels Windows : deux niveaux, jamais confondus (plan §2.1/§6).
///
/// 1) API PUBLIQUE (stable) — IVirtualDesktopManager {A5CD92FF-29BE-454C-8D04-D82879FB3F1B} :
///    IsWindowOnCurrentVirtualDesktop / GetWindowDesktopId / MoveWindowToDesktop.
///    Pas de création, pas de switch, pas d'énumération.
///
/// 2) API INTERNE (non documentée) — IVirtualDesktopManagerInternal via ImmersiveShell :
///    GUID différents par famille de build, slots vtable différents (24H2 insère
///    SwitchDesktopAndMoveForegroundView avant CreateDesktop). Chaque famille a son
///    interface déclarée séparément ; un probing valide GetCount() avant tout usage ;
///    tout échec dégrade en mode manuel. Minimum supporté : build 22000 (lecture seule),
///    switch/create activés à partir de 22621 uniquement.
///    Sources des GUID/signatures : projets communautaires VirtualDesktop (MScholtes),
///    VirtualDesktopAccessor, et WindowsVirtualDesktopService de microsoft/TypeAgent.
/// </summary>
public sealed class VirtualDesktopService : IDisposable
{
    // CLSIDs fixes (stables entre builds)
    private static readonly Guid ClsidImmersiveShell = new("C2F03A33-21F5-47FA-B4BB-156362A2F239");
    private static readonly Guid ClsidVirtualDesktopManagerInternal = new("C5E0CDCA-7B6E-41B2-9FC4-D93975CC467B");
    private static readonly Guid ClsidVirtualDesktopManager = new("AA509086-5CA9-4C25-8F95-589D3C07B48A");

    // IServiceProvider (ImmersiveShell)
    [ComImport]
    [Guid("6D5140C1-7436-11CE-8034-00AA006009FA")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IServiceProvider
    {
        [return: MarshalAs(UnmanagedType.IUnknown)]
        object QueryService(ref Guid guidService, ref Guid riid);
    }

    // IObjectArray
    [ComImport]
    [Guid("92CA9DCD-5622-4BBA-A805-5E9F541BD8C9")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IObjectArray
    {
        void GetCount(out int pcObjects);
        void GetAt(int uiIndex, ref Guid riid, [MarshalAs(UnmanagedType.IUnknown)] out object element);
    }

    // IApplicationView : uniquement comme type de paramètre (jamais appelé).
    [ComImport]
    [Guid("372E1D3B-38D3-42E4-A15B-8AB2B178F513")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IApplicationView { }

    // IVirtualDesktop — famille 22000
    [ComImport]
    [Guid("536D3495-B208-4CC9-AE26-DE8111275BF8")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IVirtualDesktop22000
    {
        [return: MarshalAs(UnmanagedType.Bool)] bool IsViewVisible(IApplicationView view);
        Guid GetId();
    }

    // IVirtualDesktop — familles 22621 et 26100 (même IID)
    [ComImport]
    [Guid("3F07F4BE-B107-441A-AF0F-39D82529072C")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IVirtualDesktopModern
    {
        [return: MarshalAs(UnmanagedType.Bool)] bool IsViewVisible(IApplicationView view);
        Guid GetId();
        // GetName/GetWallpaperPath : HSTRING* en sortie — lus manuellement (voir TryGetDesktopName),
        // le marshaling automatique retourne vide sur les builds récents (.NET Core).
        [PreserveSig] int GetName(out IntPtr name);
        [PreserveSig] int GetWallpaperPath(out IntPtr path);
        [return: MarshalAs(UnmanagedType.Bool)] bool IsRemote();
    }

    // Manager interne — famille 22621/22631 (CreateDesktop en slot juste après SwitchDesktop)
    [ComImport]
    [Guid("A3175F2D-239C-4BD2-8AA0-EEBA8B0B138E")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IVirtualDesktopManagerInternal22621
    {
        int GetCount();
        void MoveViewToDesktop(IApplicationView view, IVirtualDesktopModern desktop);
        [return: MarshalAs(UnmanagedType.Bool)] bool CanViewMoveDesktops(IApplicationView view);
        IVirtualDesktopModern GetCurrentDesktop();
        void GetDesktops(out IObjectArray desktops);
        [PreserveSig] int GetAdjacentDesktop(IVirtualDesktopModern from, int direction, out IVirtualDesktopModern desktop);
        void SwitchDesktop(IVirtualDesktopModern desktop);
        IVirtualDesktopModern CreateDesktop();
        void MoveDesktop(IVirtualDesktopModern desktop, int nIndex);
        void RemoveDesktop(IVirtualDesktopModern desktop, IVirtualDesktopModern fallback);
        IVirtualDesktopModern FindDesktop(ref Guid desktopId);
        void GetDesktopSwitchIncludeExcludeViews(IVirtualDesktopModern desktop, out IObjectArray unknown1, out IObjectArray unknown2);
        void SetDesktopName(IVirtualDesktopModern desktop, IntPtr nameHString); // HSTRING manuel : [MarshalAs(HString)] sur un paramètre lève MarshalDirectiveException en .NET Core
    }

    // Manager interne — famille 26100+ (24H2/25H2 : SwitchDesktopAndMoveForegroundView inséré, CreateDesktop décalé)
    [ComImport]
    [Guid("53F5CA0B-158F-4124-900C-057158060B27")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IVirtualDesktopManagerInternal26100
    {
        int GetCount();
        void MoveViewToDesktop(IApplicationView view, IVirtualDesktopModern desktop);
        [return: MarshalAs(UnmanagedType.Bool)] bool CanViewMoveDesktops(IApplicationView view);
        IVirtualDesktopModern GetCurrentDesktop();
        void GetDesktops(out IObjectArray desktops);
        [PreserveSig] int GetAdjacentDesktop(IVirtualDesktopModern from, int direction, out IVirtualDesktopModern desktop);
        void SwitchDesktop(IVirtualDesktopModern desktop);
        void SwitchDesktopAndMoveForegroundView(IVirtualDesktopModern desktop);
        IVirtualDesktopModern CreateDesktop();
        void MoveDesktop(IVirtualDesktopModern desktop, int nIndex);
        void RemoveDesktop(IVirtualDesktopModern desktop, IVirtualDesktopModern fallback);
        IVirtualDesktopModern FindDesktop(ref Guid desktopId);
        void GetDesktopSwitchIncludeExcludeViews(IVirtualDesktopModern desktop, out IObjectArray unknown1, out IObjectArray unknown2);
        void SetDesktopName(IVirtualDesktopModern desktop, IntPtr nameHString); // HSTRING manuel : [MarshalAs(HString)] sur un paramètre lève MarshalDirectiveException en .NET Core
    }

    // Manager interne — famille 22000 (lecture seule dans DeskSphere : signature SwitchDesktop ambiguë < 22449)
    [ComImport]
    [Guid("B2F925B9-5A0F-4D2E-9F4D-2B1507593C10")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IVirtualDesktopManagerInternal22000
    {
        int GetCount();
        void MoveViewToDesktop(IApplicationView view, IVirtualDesktop22000 desktop);
        [return: MarshalAs(UnmanagedType.Bool)] bool CanViewMoveDesktops(IApplicationView view);
        IVirtualDesktop22000 GetCurrentDesktop();
        void GetDesktops(out IObjectArray desktops);
        [PreserveSig] int GetAdjacentDesktop(IVirtualDesktop22000 from, int direction, out IVirtualDesktop22000 desktop);
        void SwitchDesktop(IVirtualDesktop22000 desktop);
        IVirtualDesktop22000 CreateDesktop();
    }

    // API publique
    [ComImport]
    [Guid("A5CD92FF-29BE-454C-8D04-D82879FB3F1B")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IVirtualDesktopManagerPublic
    {
        [return: MarshalAs(UnmanagedType.Bool)] bool IsWindowOnCurrentVirtualDesktop(IntPtr topLevelWindow);
        Guid GetWindowDesktopId(IntPtr topLevelWindow);
        void MoveWindowToDesktop(IntPtr topLevelWindow, ref Guid desktopId);
    }

    private enum Family { None, Build22000, Build22621, Build26100 }

    private readonly int _build;
    private object? _manager;
    private Family _family = Family.None;
    private bool _probed;
    private DateTime _nextProbeAt = DateTime.MinValue;
    private DateTime _lastProbeFailLog = DateTime.MinValue;
    private bool _disposed;

    public VirtualDesktopService(int? buildOverride = null)
    {
        _build = buildOverride ?? BuildInfo.GetBuild();
    }

    /// <summary>Build détecté (utile au diagnostic affiché dans l'UI).</summary>
    public int Build => _build;

    public FeatureStatus GetStatus()
    {
        ProbeInternal();
        return _family switch
        {
            Family.Build26100 => new FeatureStatus("Bureaux virtuels (interne)", FeatureState.Supported, $"build {_build}, famille 26100+"),
            Family.Build22621 => new FeatureStatus("Bureaux virtuels (interne)", FeatureState.Supported, $"build {_build}, famille 22621"),
            Family.Build22000 => new FeatureStatus("Bureaux virtuels (interne)", FeatureState.Degraded, $"build {_build} : énumération seule, switch manuel (signature &lt; 22449 ambiguë)"),
            _ => new FeatureStatus("Bureaux virtuels (interne)", FeatureState.Unsupported, $"build {_build} non couvert par un adaptateur connu ; bascule manuelle + inférence par fenêtre (API publique)"),
        };
    }

    /// <summary>Force un nouveau probing au prochain appel (bouton « Rafraîchir » de l'onglet Bureaux virtuels).</summary>
    public void ResetProbe()
    {
        if (_manager is null)
        {
            _probed = false;
            _nextProbeAt = DateTime.MinValue;
        }
    }

    /// <summary>
    /// Probing paresseux : essaie les GUID de la famille du build dans l'ordre, valide par GetCount().
    /// Seul un SUCCÈS est mis en cache : un échec transitoire (COM indisponible au démarrage,
    /// Explorer occupé…) est réessayé au plus toutes les 2 s — sinon l'adaptateur restait
    /// abandonné pour toute la vie du processus et l'énumération des bureaux renvoyait
    /// toujours vide (onglet Bureaux virtuels sans aucun bureau, lien GUID impossible).
    /// Hors plage de build connue : échec définitif, pas de retry.
    /// </summary>
    private void ProbeInternal()
    {
        if (_probed) return;
        if (DateTime.UtcNow < _nextProbeAt) return;
        _nextProbeAt = DateTime.UtcNow.AddSeconds(2);
        if (!BuildInfo.BuildInInternalRange(_build)) { _probed = true; return; }

        var candidates = _build >= 26100
            ? new[] { Family.Build26100, Family.Build22621 }
            : _build >= 22621
                ? new[] { Family.Build22621, Family.Build26100 }
                : new[] { Family.Build22000 };

        try
        {
            var shell = (IServiceProvider)Activator.CreateInstance(Type.GetTypeFromCLSID(ClsidImmersiveShell)!)!;
            try
            {
                foreach (var family in candidates)
                {
                    var managerGuid = ManagerGuid(family);
                    try
                    {
                        object raw = shell.QueryService(ClsidVirtualDesktopManagerInternal, managerGuid);
                        // Le cast déclenche QueryInterface(managerGuid) : échoue proprement si GUID inconnu sur ce build.
                        object mgr = family switch
                        {
                            Family.Build26100 => (IVirtualDesktopManagerInternal26100)raw,
                            Family.Build22621 => (IVirtualDesktopManagerInternal22621)raw,
                            _ => (IVirtualDesktopManagerInternal22000)raw,
                        };
                        int count = family switch
                        {
                            Family.Build26100 => ((IVirtualDesktopManagerInternal26100)mgr).GetCount(),
                            Family.Build22621 => ((IVirtualDesktopManagerInternal22621)mgr).GetCount(),
                            _ => ((IVirtualDesktopManagerInternal22000)mgr).GetCount(),
                        };
                        if (count >= 1)
                        {
                            _manager = mgr;
                            _family = family;
                            _probed = true;
                            FileLog.Write("vd", $"Probing OK : famille {family}, build {_build}, {count} bureau(x)");
                            return;
                        }
                        LogProbeFailure($"famille {family} GetCount={count}", null);
                    }
                    catch (COMException ex) { LogProbeFailure($"famille {family}", ex); }
                    catch (InvalidCastException ex) { LogProbeFailure($"famille {family}", ex); }
                }
            }
            finally { Release(shell); }
        }
        catch (COMException ex) { LogProbeFailure("ImmersiveShell", ex); }
    }

    /// <summary>Journalise un échec de probing (throttlé à 30 s : les retries ont lieu toutes les 2 s).</summary>
    private void LogProbeFailure(string what, Exception? ex)
    {
        var now = DateTime.UtcNow;
        if (now - _lastProbeFailLog < TimeSpan.FromSeconds(30)) return;
        _lastProbeFailLog = now;
        FileLog.Write("vd", ex is null
            ? $"Probing {what}"
            : $"Probing {what} échoué : {ex.GetType().Name} 0x{ex.HResult:X8} {ex.Message}");
    }

    private static Guid ManagerGuid(Family f) => f switch
    {
        Family.Build26100 => new Guid("53F5CA0B-158F-4124-900C-057158060B27"),
        Family.Build22621 => new Guid("A3175F2D-239C-4BD2-8AA0-EEBA8B0B138E"),
        _ => new Guid("B2F925B9-5A0F-4D2E-9F4D-2B1507593C10"),
    };

    private static Guid DesktopGuid(Family f) => f == Family.Build22000
        ? new Guid("536D3495-B208-4CC9-AE26-DE8111275BF8")
        : new Guid("3F07F4BE-B107-441A-AF0F-39D82529072C");

    private static Guid DesktopIdOf(object desktop, Family family) => family switch
    {
        Family.Build22000 => ((IVirtualDesktop22000)desktop).GetId(),
        _ => ((IVirtualDesktopModern)desktop).GetId(),
    };

    public bool TryGetCurrentDesktopId(out Guid id)
    {
        ProbeInternal();
        id = Guid.Empty;
        if (_manager is not null)
        {
            try
            {
                object current = _family switch
                {
                    Family.Build26100 => ((IVirtualDesktopManagerInternal26100)_manager).GetCurrentDesktop(),
                    Family.Build22621 => ((IVirtualDesktopManagerInternal22621)_manager).GetCurrentDesktop(),
                    _ => ((IVirtualDesktopManagerInternal22000)_manager).GetCurrentDesktop(),
                };
                try { id = DesktopIdOf(current, _family); return id != Guid.Empty; }
                finally { Release(current); }
            }
            catch (COMException) { /* fallback API publique ci-dessous */ }
        }

        // Fallback publique : le bureau de la fenêtre au premier plan.
        try
        {
            var hwnd = GetForegroundWindow();
            if (hwnd == IntPtr.Zero) return false;
            var pub = CreatePublicManager();
            try { id = pub.GetWindowDesktopId(hwnd); return id != Guid.Empty; }
            finally { Release(pub); }
        }
        catch (COMException) { return false; }
    }

    public IReadOnlyList<Guid> EnumerateDesktopIds()
    {
        ProbeInternal();
        if (_manager is null) return Array.Empty<Guid>();
        var result = new List<Guid>();
        IObjectArray? array = null;
        try
        {
            array = _family switch
            {
                Family.Build26100 => Desktops26100(),
                Family.Build22621 => Desktops22621(),
                _ => Desktops22000(),
            };
            array.GetCount(out int count);
            var riid = DesktopGuid(_family);
            for (int i = 0; i < count; i++)
            {
                array.GetAt(i, ref riid, out object element);
                try { result.Add(DesktopIdOf(element, _family)); }
                catch (COMException) { /* élément illisible : on continue */ }
                finally { Release(element); }
            }
        }
        catch (COMException) { /* dégradé : liste vide = inconnu, jamais d'exception propagée */ }
        finally { Release(array); }
        return result;
    }

    private IObjectArray Desktops26100() { ((IVirtualDesktopManagerInternal26100)_manager!).GetDesktops(out var a); return a; }
    private IObjectArray Desktops22621() { ((IVirtualDesktopManagerInternal22621)_manager!).GetDesktops(out var a); return a; }
    private IObjectArray Desktops22000() { ((IVirtualDesktopManagerInternal22000)_manager!).GetDesktops(out var a); return a; }

    /// <summary>Switch vers un bureau virtuel connu. Familles 22621+ uniquement (22000 = dégradé lecture seule).</summary>
    public bool TrySwitchTo(Guid desktopId)
    {
        bool TryOnce()
        {
            ProbeInternal();
            if (_manager is null || _family == Family.Build22000) return false;
            IObjectArray? array = null;
            try
            {
                array = _family == Family.Build26100 ? Desktops26100() : Desktops22621();
                array.GetCount(out int count);
                FileLog.Write("vd", $"TrySwitchTo {desktopId} : {count} bureau(s) énuméré(s), famille {_family}");
                var riid = DesktopGuid(_family);
                for (int i = 0; i < count; i++)
                {
                    array.GetAt(i, ref riid, out object element);
                    try
                    {
                        var id = DesktopIdOf(element, _family);
                        if (id != desktopId) continue;
                        FileLog.Write("vd", $"Bureau trouvé à l'index {i} (id={id}) : SwitchDesktop");
                        if (_family == Family.Build26100)
                            ((IVirtualDesktopManagerInternal26100)_manager).SwitchDesktop((IVirtualDesktopModern)element);
                        else
                            ((IVirtualDesktopManagerInternal22621)_manager).SwitchDesktop((IVirtualDesktopModern)element);
                        return true;
                    }
                    finally { Release(element); }
                }
                FileLog.Write("vd", $"TrySwitchTo {desktopId} : bureau non trouvé dans l'énumération");
                return false;
            }
            catch (COMException ex) { FileLog.Write("vd", $"TrySwitchTo COMException : 0x{ex.HResult:X8} {ex.Message}"); return false; }
            finally { Release(array); }
        }

        if (TryOnce()) return true;
        // Échec : le manager COM cached peut être obsolète après un premier switch.
        // On force un nouveau probing et on réessaie une fois.
        FileLog.Write("vd", $"TrySwitchTo {desktopId} échoué : reset du probe et nouvel essai");
        ResetProbe();
        return TryOnce();
    }

    /// <summary>Crée un bureau virtuel Windows. Familles 22621+ uniquement ; la signature CreateDesktop dépend de la famille (slot décalé en 26100).</summary>
    public bool TryCreateDesktop(out Guid id)
    {
        ProbeInternal();
        id = Guid.Empty;
        if (_manager is null || _family == Family.Build22000) return false;
        try
        {
            object created = _family == Family.Build26100
                ? ((IVirtualDesktopManagerInternal26100)_manager).CreateDesktop()
                : ((IVirtualDesktopManagerInternal22621)_manager).CreateDesktop();
            try { id = DesktopIdOf(created, _family); return id != Guid.Empty; }
            finally { Release(created); }
        }
        catch (COMException) { return false; }
    }

    /// <summary>
    /// Retire un bureau virtuel Windows (familles 22621+ uniquement : RemoveDesktop n'est
    /// pas déclaré pour la famille 22000, maintenue en lecture seule). Windows déplace les
    /// fenêtres du bureau retiré vers le bureau de repli (le premier autre bureau existant).
    /// Refusé si c'est le dernier bureau. Best-effort : tout échec retourne false.
    /// </summary>
    public bool TryRemoveDesktop(Guid desktopId)
    {
        if (desktopId == Guid.Empty) return false;

        bool TryOnce()
        {
            ProbeInternal();
            if (_manager is null || _family == Family.Build22000)
            {
                FileLog.Write("vd", $"TryRemoveDesktop {desktopId} abandonné : famille {_family} (manager={_manager is not null})");
                return false;
            }

            IObjectArray? array = null;
            var elements = new List<object>();
            try
            {
                array = _family == Family.Build26100 ? Desktops26100() : Desktops22621();
                array.GetCount(out int count);
                var riid = DesktopGuid(_family);
                object? target = null;
                object? fallback = null;
                for (int i = 0; i < count; i++)
                {
                    array.GetAt(i, ref riid, out object element);
                    elements.Add(element);
                    var id = DesktopIdOf(element, _family);
                    if (id == desktopId) target = element;
                    else if (fallback is null) fallback = element;
                }

                if (target is null)
                {
                    FileLog.Write("vd", $"TryRemoveDesktop {desktopId} : bureau introuvable parmi {count} bureau(x)");
                    return false;
                }
                if (fallback is null)
                {
                    FileLog.Write("vd", $"TryRemoveDesktop {desktopId} refusé : dernier bureau virtuel");
                    return false;
                }

                if (_family == Family.Build26100)
                    ((IVirtualDesktopManagerInternal26100)_manager).RemoveDesktop((IVirtualDesktopModern)target, (IVirtualDesktopModern)fallback);
                else
                    ((IVirtualDesktopManagerInternal22621)_manager).RemoveDesktop((IVirtualDesktopModern)target, (IVirtualDesktopModern)fallback);

                FileLog.Write("vd", $"Bureau virtuel {desktopId} retiré (repli {DesktopIdOf(fallback, _family)})");
                return true;
            }
            catch (COMException ex) { FileLog.Write("vd", $"TryRemoveDesktop COMException : 0x{ex.HResult:X8} {ex.Message}"); return false; }
            catch (InvalidCastException ex) { FileLog.Write("vd", $"TryRemoveDesktop InvalidCastException : {ex.Message}"); return false; }
            catch (UnauthorizedAccessException ex) { FileLog.Write("vd", $"TryRemoveDesktop UnauthorizedAccessException : {ex.Message}"); return false; }
            finally
            {
                foreach (var element in elements) Release(element);
                Release(array);
            }
        }

        if (TryOnce()) return true;
        // Échec : le manager COM cached peut être obsolète ; nouveau probing et un second essai.
        FileLog.Write("vd", $"TryRemoveDesktop {desktopId} échoué : reset du probe et nouvel essai");
        ResetProbe();
        return TryOnce();
    }

    /// <summary>
    /// Nomme un bureau virtuel Windows (slots SetDesktopName propres à chaque famille).
    /// Best-effort : le marshaling HSTRING de SetDesktopName est capricieux selon les builds
    /// (signalé par TypeAgent) ; tout échec retourne false sans propager.
    /// </summary>
    // HSTRING WinRT manuel (combase) : le marshaling automatique HString en paramètre
    // n'existe pas en interop COM classique .NET Core (MarshalDirectiveException vérifié en réel).
    [DllImport("combase.dll", CharSet = CharSet.Unicode)]
    private static extern int WindowsCreateString(string value, uint length, out IntPtr hstring);
    [DllImport("combase.dll")]
    private static extern int WindowsDeleteString(IntPtr hstring);
    [DllImport("combase.dll")]
    private static extern IntPtr WindowsGetStringRawBuffer(IntPtr hstring, out uint length);

    public bool TrySetDesktopName(Guid desktopId, string name)
    {
        ProbeInternal();
        if (_manager is null || _family == Family.Build22000) return false;
        if (WindowsCreateString(name, (uint)name.Length, out IntPtr hstring) != 0 || hstring == IntPtr.Zero)
            return false;
        try
        {
            return WithDesktopElement(desktopId, element =>
            {
                if (_family == Family.Build26100)
                    ((IVirtualDesktopManagerInternal26100)_manager).SetDesktopName((IVirtualDesktopModern)element, hstring);
                else
                    ((IVirtualDesktopManagerInternal22621)_manager).SetDesktopName((IVirtualDesktopModern)element, hstring);
            });
        }
        finally { WindowsDeleteString(hstring); }
    }

    /// <summary>Nom Windows d'un bureau virtuel (IVirtualDesktop.GetName, familles modernes uniquement).</summary>
    public bool TryGetDesktopName(Guid desktopId, out string? name)
    {
        ProbeInternal();
        name = null;
        if (_manager is null || _family == Family.Build22000) return false;
        string? found = null;
        bool ok = WithDesktopElement(desktopId, element =>
        {
            var desktop = (IVirtualDesktopModern)element;
            if (desktop.GetName(out IntPtr hstring) == 0 && hstring != IntPtr.Zero)
            {
                try
                {
                    IntPtr buffer = WindowsGetStringRawBuffer(hstring, out uint len);
                    found = len == 0 ? "" : Marshal.PtrToStringUni(buffer, (int)len);
                }
                finally { WindowsDeleteString(hstring); }
            }
        });
        name = found;
        return ok && !string.IsNullOrEmpty(name);
    }

    /// <summary>Exécute une action sur l'objet COM du bureau <paramref name="desktopId"/> (libéré ensuite).</summary>
    private bool WithDesktopElement(Guid desktopId, Action<object> action)
    {
        IObjectArray? array = null;
        try
        {
            array = _family == Family.Build26100 ? Desktops26100() : _family == Family.Build22621 ? Desktops22621() : Desktops22000();
            array.GetCount(out int count);
            var riid = DesktopGuid(_family);
            for (int i = 0; i < count; i++)
            {
                array.GetAt(i, ref riid, out object element);
                try
                {
                    if (DesktopIdOf(element, _family) != desktopId) continue;
                    action(element);
                    return true;
                }
                finally { Release(element); }
            }
            return false;
        }
        catch (COMException) { return false; }
        catch (InvalidCastException) { return false; }
        catch (MarshalDirectiveException) { return false; }
        finally { Release(array); }
    }

    /// <summary>Déplace une fenêtre vers un bureau virtuel via l'API publique (stable).</summary>
    public bool TryMoveWindowToDesktop(IntPtr hwnd, Guid desktopId)
    {
        if (hwnd == IntPtr.Zero || desktopId == Guid.Empty) return false;
        if (TryMoveViaPublicApi(hwnd, desktopId)) return true;
        // Repli : l'API publique refuse les déplacements inter-processus dans de nombreux
        // contextes (constaté : E_ACCESSDENIED systématique en processus élevé, y compris
        // vers des fenêtres élevées). Le manager interne, lui, fonctionne.
        return TryMoveViaDesktopSwitch(hwnd, desktopId);
    }

    private bool TryMoveViaPublicApi(IntPtr hwnd, Guid desktopId)
    {
        try
        {
            var pub = CreatePublicManager();
            try { pub.MoveWindowToDesktop(hwnd, ref desktopId); return true; }
            finally { Release(pub); }
        }
        catch (COMException) { return false; }
        // E_ACCESSDENIED (0x80070005) est projeté en UnauthorizedAccessException par le CLR,
        // pas en COMException : cas fréquent constaté en inter-processus.
        catch (UnauthorizedAccessException ex)
        {
            FileLog.Write("vd", $"MoveWindowToDesktop refusé ({ex.GetType().Name}) pour la fenêtre 0x{hwnd.ToInt64():X} — repli interne");
            return false;
        }
    }

    /// <summary>
    /// Repli (famille 26100+) : bascule temporaire vers le bureau cible en emportant la fenêtre
    /// au premier plan (SwitchDesktopAndMoveForegroundView), puis retour au bureau d'origine.
    /// Évite l'API publique refusée ; effet de bord assumé : brève bascule visible et reprise
    /// du focus par la fenêtre au premier plan du bureau d'origine au retour.
    /// </summary>
    private bool TryMoveViaDesktopSwitch(IntPtr hwnd, Guid desktopId)
    {
        ProbeInternal();
        if (_manager is null || _family != Family.Build26100) return false;
        var mgr = (IVirtualDesktopManagerInternal26100)_manager;
        IVirtualDesktopModern? current = null;
        IVirtualDesktopModern? target = null;
        try
        {
            current = mgr.GetCurrentDesktop();
            if (current.GetId() == desktopId) return true; // déjà sur le bureau demandé
            target = mgr.FindDesktop(ref desktopId);
            if (target is null) return false;

            // SwitchDesktopAndMoveForegroundView ne déplace que la vue au premier plan :
            // s'assurer que la fenêtre cible l'est (le clic sur le bouton vient d'arriver,
            // le processus a donc le droit de passer au premier plan).
            SetForegroundWindow(hwnd);
            for (int i = 0; i < 10 && GetAncestor(GetForegroundWindow(), GaRoot) != hwnd; i++)
                System.Threading.Thread.Sleep(40);
            if (GetAncestor(GetForegroundWindow(), GaRoot) != hwnd)
            {
                FileLog.Write("vd", $"Repli interne abandonné : fenêtre 0x{hwnd.ToInt64():X} impossible à passer au premier plan");
                return false;
            }

            mgr.SwitchDesktopAndMoveForegroundView(target);
            System.Threading.Thread.Sleep(150);
            mgr.SwitchDesktop(current);

            // Vérification par l'API publique (GetWindowDesktopId est fiable dans tous les contextes testés).
            var pub = CreatePublicManager();
            try { return pub.GetWindowDesktopId(hwnd) == desktopId; }
            finally { Release(pub); }
        }
        catch (COMException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
        catch (InvalidCastException) { return false; }
        finally
        {
            Release(target);
            Release(current);
        }
    }

    private IVirtualDesktopManagerPublic CreatePublicManager() =>
        (IVirtualDesktopManagerPublic)Activator.CreateInstance(Type.GetTypeFromCLSID(ClsidVirtualDesktopManager)!)!;

    private const uint GaRoot = 2;

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern IntPtr GetAncestor(IntPtr hwnd, uint gaFlags);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hwnd);

    private static void Release(object? comObject)
    {
        if (comObject is not null && Marshal.IsComObject(comObject))
        {
            try { Marshal.ReleaseComObject(comObject); } catch (ArgumentException) { /* déjà libéré */ }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Release(_manager);
        _manager = null;
    }
}
