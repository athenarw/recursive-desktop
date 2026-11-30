// Virtual desktop interop.
//
// Windows only documents IVirtualDesktopManager, which can *read* which desktop a window is on but can
// only *move* windows that belong to the calling process. Moving other apps' windows needs the shell's
// internal interfaces, which change between Windows builds. The definitions below follow MScholtes'
// VirtualDesktop project (https://github.com/MScholtes/VirtualDesktop, MIT) for Windows 11 23H2 (22631)
// and 24H2/25H2 (26100/26200).
//
// To keep the fragile part small:
//   * only the handful of methods we call are declared, up to the last one we need in each vtable;
//   * interface pointers are passed as raw IntPtr, so no extra interface GUIDs are involved;
//   * names and ordering come from the registry, which has been stable since Windows 10;
//   * if none of the variants work, VirtualDesktopService falls back to the CLI backend, then to none.
//
// When a Windows update breaks this, update the GUIDs/method order below from the matching
// VirtualDesktop11-*.cs file in MScholtes' repo, or set settings.virtualDesktopBackend to "cli".

using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace RecursiveDesktop.Core.Interop;

internal static class VdGuids
{
    public static readonly Guid CLSID_ImmersiveShell = new("C2F03A33-21F5-47FA-B4BB-156362A2F239");
    public static readonly Guid CLSID_VirtualDesktopManagerInternal = new("C5E0CDCA-7B6E-41B2-9FC4-D93975CC467B");
    public static readonly Guid CLSID_VirtualDesktopManager = new("AA509086-5CA9-4C25-8F95-589D3C07B48A");
    public static readonly Guid IID_IVirtualDesktop = new("3F07F4BE-B107-441A-AF0F-39D82529072C");
}

[ComImport, Guid("6D5140C1-7436-11CE-8034-00AA006009FA"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IServiceProvider10
{
    [PreserveSig] int QueryService(ref Guid service, ref Guid riid, out IntPtr ppv);
}

[ComImport, Guid("92CA9DCD-5622-4BBA-A805-5E9F541BD8C9"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IObjectArray
{
    [PreserveSig] int GetCount(out int count);
    [PreserveSig] int GetAt(int index, ref Guid riid, out IntPtr ppv);
}

[ComImport, Guid("1841C6D7-4F9D-42C0-AF41-8747538F10E5"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IApplicationViewCollection
{
    [PreserveSig] int GetViews(out IntPtr array);
    [PreserveSig] int GetViewsByZOrder(out IntPtr array);
    [PreserveSig] int GetViewsByAppUserModelId([MarshalAs(UnmanagedType.LPWStr)] string id, out IntPtr array);
    [PreserveSig] int GetViewForHwnd(IntPtr hwnd, out IntPtr view);
}

[ComImport, Guid("3F07F4BE-B107-441A-AF0F-39D82529072C"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IVirtualDesktop
{
    [PreserveSig] int IsViewVisible(IntPtr view, out int visible);
    [PreserveSig] int GetId(out Guid id);
}

/// <summary>Windows 11 24H2 / 25H2 (builds 26100, 26200).</summary>
[ComImport, Guid("53F5CA0B-158F-4124-900C-057158060B27"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IVirtualDesktopManagerInternal24H2
{
    [PreserveSig] int GetCount(out int count);
    [PreserveSig] int MoveViewToDesktop(IntPtr view, IntPtr desktop);
    [PreserveSig] int CanViewMoveDesktops(IntPtr view, out int canMove);
    [PreserveSig] int GetCurrentDesktop(out IntPtr desktop);
    [PreserveSig] int GetDesktops(out IntPtr desktops);
    [PreserveSig] int GetAdjacentDesktop(IntPtr from, int direction, out IntPtr desktop);
    [PreserveSig] int SwitchDesktop(IntPtr desktop);
    [PreserveSig] int SwitchDesktopAndMoveForegroundView(IntPtr desktop);
    [PreserveSig] int CreateDesktop(out IntPtr desktop);
    [PreserveSig] int MoveDesktop(IntPtr desktop, int index);
    [PreserveSig] int RemoveDesktop(IntPtr desktop, IntPtr fallback);
    [PreserveSig] int FindDesktop(ref Guid id, out IntPtr desktop);
    [PreserveSig] int GetDesktopSwitchIncludeExcludeViews(IntPtr desktop, out IntPtr include, out IntPtr exclude);
    [PreserveSig] int SetDesktopName(IntPtr desktop, IntPtr hstringName);
}

/// <summary>Windows 11 23H2 (build 22631). Same as 24H2 minus SwitchDesktopAndMoveForegroundView.</summary>
[ComImport, Guid("A3175F2D-239C-4BD2-8AA0-EEBA8B0B138E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IVirtualDesktopManagerInternal23H2
{
    [PreserveSig] int GetCount(out int count);
    [PreserveSig] int MoveViewToDesktop(IntPtr view, IntPtr desktop);
    [PreserveSig] int CanViewMoveDesktops(IntPtr view, out int canMove);
    [PreserveSig] int GetCurrentDesktop(out IntPtr desktop);
    [PreserveSig] int GetDesktops(out IntPtr desktops);
    [PreserveSig] int GetAdjacentDesktop(IntPtr from, int direction, out IntPtr desktop);
    [PreserveSig] int SwitchDesktop(IntPtr desktop);
    [PreserveSig] int CreateDesktop(out IntPtr desktop);
    [PreserveSig] int MoveDesktop(IntPtr desktop, int index);
    [PreserveSig] int RemoveDesktop(IntPtr desktop, IntPtr fallback);
    [PreserveSig] int FindDesktop(ref Guid id, out IntPtr desktop);
    [PreserveSig] int GetDesktopSwitchIncludeExcludeViews(IntPtr desktop, out IntPtr include, out IntPtr exclude);
    [PreserveSig] int SetDesktopName(IntPtr desktop, IntPtr hstringName);
}

/// <summary>The documented interface (shobjidl_core.h). Stable; used for reading only.</summary>
[ComImport, Guid("A5CD92FF-29BE-454C-8D04-D82879FB3F1B"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IVirtualDesktopManagerPublic
{
    [PreserveSig] int IsWindowOnCurrentVirtualDesktop(IntPtr hwnd, out int onCurrent);
    [PreserveSig] int GetWindowDesktopId(IntPtr hwnd, out Guid desktopId);
    [PreserveSig] int MoveWindowToDesktop(IntPtr hwnd, ref Guid desktopId);
}

/// <summary>The subset of IVirtualDesktopManagerInternal we use, independent of the Windows version.</summary>
internal interface IVdmi
{
    int GetCount(out int count);
    int MoveViewToDesktop(IntPtr view, IntPtr desktop);
    int GetCurrentDesktop(out IntPtr desktop);
    int GetDesktops(out IntPtr desktops);
    int SwitchDesktop(IntPtr desktop);
    int CreateDesktop(out IntPtr desktop);
    int SetDesktopName(IntPtr desktop, IntPtr hstringName);
}

internal sealed class Vdmi24H2(IVirtualDesktopManagerInternal24H2 c) : IVdmi
{
    public int GetCount(out int count) => c.GetCount(out count);
    public int MoveViewToDesktop(IntPtr view, IntPtr desktop) => c.MoveViewToDesktop(view, desktop);
    public int GetCurrentDesktop(out IntPtr desktop) => c.GetCurrentDesktop(out desktop);
    public int GetDesktops(out IntPtr desktops) => c.GetDesktops(out desktops);
    public int SwitchDesktop(IntPtr desktop) => c.SwitchDesktop(desktop);
    public int CreateDesktop(out IntPtr desktop) => c.CreateDesktop(out desktop);
    public int SetDesktopName(IntPtr desktop, IntPtr name) => c.SetDesktopName(desktop, name);
}

internal sealed class Vdmi23H2(IVirtualDesktopManagerInternal23H2 c) : IVdmi
{
    public int GetCount(out int count) => c.GetCount(out count);
    public int MoveViewToDesktop(IntPtr view, IntPtr desktop) => c.MoveViewToDesktop(view, desktop);
    public int GetCurrentDesktop(out IntPtr desktop) => c.GetCurrentDesktop(out desktop);
    public int GetDesktops(out IntPtr desktops) => c.GetDesktops(out desktops);
    public int SwitchDesktop(IntPtr desktop) => c.SwitchDesktop(desktop);
    public int CreateDesktop(out IntPtr desktop) => c.CreateDesktop(out desktop);
    public int SetDesktopName(IntPtr desktop, IntPtr name) => c.SetDesktopName(desktop, name);
}

/// <summary>Desktop ids, order and names as Explorer stores them.</summary>
public static class VirtualDesktopRegistry
{
    private const string Key = @"Software\Microsoft\Windows\CurrentVersion\Explorer\VirtualDesktops";

    public static List<Guid> ReadIds()
    {
        var ids = new List<Guid>();
        using var k = Registry.CurrentUser.OpenSubKey(Key);
        if (k?.GetValue("VirtualDesktopIDs") is byte[] b)
            for (int i = 0; i + 16 <= b.Length; i += 16)
                ids.Add(new Guid(b.AsSpan(i, 16)));
        return ids;
    }

    public static Guid? ReadCurrent()
    {
        using var k = Registry.CurrentUser.OpenSubKey(Key);
        return k?.GetValue("CurrentVirtualDesktop") is byte[] { Length: 16 } b ? new Guid(b) : null;
    }

    public static string? ReadName(Guid id)
    {
        using var k = Registry.CurrentUser.OpenSubKey($@"{Key}\Desktops\{id:B}");
        return k?.GetValue("Name") as string;
    }
}
