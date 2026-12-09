using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Text;

namespace LiquidDock;

/// <summary>Shortcuts, app identities, names and icons from the Windows shell. Call on an STA thread.</summary>
internal static class Shell
{
    private static readonly Guid IidPropertyStore = new("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99");
    private static readonly Guid IidImageFactory = new("BCC18B79-BA16-442F-80C4-8A59C30C463B");
    private static readonly Guid IidShellItem = new("43826D1E-E718-42EE-BC55-A1E261C37BFE");

    private static PROPERTYKEY _appIdKey = new() { fmtid = new Guid("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3"), pid = 5 };

    /// <summary>The app identity a window declares, if any.</summary>
    public static string? AppIdOfWindow(nint hwnd)
    {
        var iid = IidPropertyStore;
        if (SHGetPropertyStoreForWindow(hwnd, ref iid, out var store) != 0 || store is null) return null;
        try { return ReadAppId(store); }
        finally { Marshal.ReleaseComObject(store); }
    }

    /// <summary>The app identity of a Store or MSIX process, if it is one.</summary>
    public static string? AppIdOfProcess(uint pid)
    {
        nint h = OpenProcess(0x1000 /* QUERY_LIMITED_INFORMATION */, false, pid);
        if (h == 0) return null;
        try
        {
            uint len = 512;
            var sb = new StringBuilder((int)len);
            return GetApplicationUserModelId(h, ref len, sb) == 0 ? sb.ToString() : null;
        }
        finally { Native.CloseHandle(h); }
    }

    public static string? ExeOfProcess(uint pid)
    {
        nint h = OpenProcess(0x1000, false, pid);
        if (h == 0) return null;
        try
        {
            uint len = 1024;
            var sb = new StringBuilder((int)len);
            return QueryFullProcessImageNameW(h, 0, sb, ref len) ? sb.ToString() : null;
        }
        finally { Native.CloseHandle(h); }
    }

    /// <summary>Where a shortcut points and the app identity it carries.</summary>
    public static (string? Target, string? AppId) ReadShortcut(string lnk)
    {
        object? link = null;
        try
        {
            link = new ShellLinkClass();
            ((IPersistFile)link).Load(lnk, 0);
            var sb = new StringBuilder(1024);
            ((IShellLinkW)link).GetPath(sb, sb.Capacity, 0, 0);
            return (sb.Length > 0 ? sb.ToString() : null, ReadAppId((IPropertyStore)link));
        }
        catch (Exception e) when (e is COMException or InvalidCastException or IOException) { return (null, null); }
        finally { if (link is not null) Marshal.ReleaseComObject(link); }
    }

    public static string? DisplayName(string parsingName)
    {
        var iid = IidShellItem;
        if (SHCreateItemFromParsingName(parsingName, 0, ref iid, out object? obj) != 0 || obj is null) return null;
        try { return ((IShellItem)obj).GetDisplayName(0, out nint p) == 0 ? TakeString(p) : null; }
        finally { Marshal.ReleaseComObject(obj); }
    }

    /// <summary>A large icon with transparency for a file, shortcut or shell: path.</summary>
    public static Bitmap? Icon(string parsingName)
    {
        var iid = IidImageFactory;
        if (SHCreateItemFromParsingName(parsingName, 0, ref iid, out object? obj) != 0 || obj is null) return null;
        nint hbm = 0;
        try
        {
            if (((IShellItemImageFactory)obj).GetImage(new SIZE { cx = 256, cy = 256 }, 0x1 | 0x4 /* BIGGERSIZEOK | ICONONLY */, out hbm) != 0) return null;
            return FromHBitmap(hbm);
        }
        finally
        {
            if (hbm != 0) DeleteObject(hbm);
            Marshal.ReleaseComObject(obj);
        }
    }

    /// <summary>Opens something the way a double-click would.</summary>
    public static void Open(string path, string? arguments = null)
    {
        // Can take seconds, so never on a thread that anything waits for.
        var t = new Thread(() =>
        {
            try { Process.Start(new ProcessStartInfo(path, arguments ?? "") { UseShellExecute = true })?.Dispose(); }
            catch (Exception e) { Program.LogError(e); }
        }) { IsBackground = true, Name = "Open" };
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
    }

    private static string? ReadAppId(IPropertyStore store)
    {
        if (store.GetValue(ref _appIdKey, out var v) != 0) return null;
        try { return v.vt == 31 /* VT_LPWSTR */ ? Marshal.PtrToStringUni(v.p) is { Length: > 0 } s ? s : null : null; }
        finally { PropVariantClear(ref v); }
    }

    private static string? TakeString(nint p)
    {
        string? s = Marshal.PtrToStringUni(p);
        Marshal.FreeCoTaskMem(p);
        return s;
    }

    private static Bitmap? FromHBitmap(nint hbm)
    {
        if (GetObjectW(hbm, Marshal.SizeOf<BITMAP>(), out BITMAP bm) == 0 || bm.bmBitsPixel != 32) return null;
        var header = new BITMAPINFOHEADER { biSize = 40, biWidth = bm.bmWidth, biHeight = -bm.bmHeight, biPlanes = 1, biBitCount = 32 };
        var result = new Bitmap(bm.bmWidth, bm.bmHeight, PixelFormat.Format32bppPArgb);
        var data = result.LockBits(new Rectangle(Point.Empty, result.Size), ImageLockMode.WriteOnly, PixelFormat.Format32bppPArgb);
        nint dc = GetDC(0);
        try { GetDIBits(dc, hbm, 0, (uint)bm.bmHeight, data.Scan0, ref header, 0); }
        finally { ReleaseDC(0, dc); result.UnlockBits(data); }
        return result;
    }

    [StructLayout(LayoutKind.Sequential)] private struct SIZE { public int cx, cy; }
    [StructLayout(LayoutKind.Sequential)] private struct PROPERTYKEY { public Guid fmtid; public uint pid; }
    [StructLayout(LayoutKind.Sequential)] private struct PROPVARIANT { public ushort vt, r1, r2, r3; public nint p, p2; }
    [StructLayout(LayoutKind.Sequential)] private struct BITMAP { public int bmType, bmWidth, bmHeight, bmWidthBytes; public ushort bmPlanes, bmBitsPixel; public nint bmBits; }
    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER { public int biSize, biWidth, biHeight; public short biPlanes, biBitCount; public int biCompression, biSizeImage, biX, biY, biClrUsed, biClrImportant; }

    [ComImport, Guid("00021401-0000-0000-C000-000000000046")] private class ShellLinkClass { }

    [ComImport, Guid("000214F9-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellLinkW
    {
        [PreserveSig] int GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder file, int max, nint findData, uint flags);
    }

    [ComImport, Guid("0000010B-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPersistFile
    {
        void GetClassID(out Guid id);
        [PreserveSig] int IsDirty();
        void Load([MarshalAs(UnmanagedType.LPWStr)] string file, uint mode);
    }

    [ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPropertyStore
    {
        [PreserveSig] int GetCount(out uint count);
        [PreserveSig] int GetAt(uint index, out PROPERTYKEY key);
        [PreserveSig] int GetValue(ref PROPERTYKEY key, out PROPVARIANT value);
    }

    [ComImport, Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItem
    {
        [PreserveSig] int BindToHandler(nint bc, ref Guid handler, ref Guid iid, out nint result);
        [PreserveSig] int GetParent(out nint parent);
        [PreserveSig] int GetDisplayName(uint form, out nint name);
    }

    [ComImport, Guid("BCC18B79-BA16-442F-80C4-8A59C30C463B"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItemImageFactory
    {
        [PreserveSig] int GetImage(SIZE size, int flags, out nint hbitmap);
    }

    [DllImport("shell32")] private static extern int SHGetPropertyStoreForWindow(nint hwnd, ref Guid iid, [MarshalAs(UnmanagedType.Interface)] out IPropertyStore? store);
    [DllImport("shell32", CharSet = CharSet.Unicode)]
    private static extern int SHCreateItemFromParsingName(string name, nint bindCtx, ref Guid iid, [MarshalAs(UnmanagedType.Interface)] out object? item);
    [DllImport("ole32")] private static extern int PropVariantClear(ref PROPVARIANT v);
    [DllImport("gdi32")] private static extern int GetObjectW(nint h, int size, out BITMAP bm);
    [DllImport("gdi32")] private static extern int GetDIBits(nint dc, nint hbm, uint start, uint lines, nint bits, ref BITMAPINFOHEADER info, uint usage);
    [DllImport("gdi32")] private static extern bool DeleteObject(nint h);
    [DllImport("user32")] private static extern nint GetDC(nint hwnd);
    [DllImport("user32")] private static extern int ReleaseDC(nint hwnd, nint dc);
    [DllImport("kernel32")] private static extern nint OpenProcess(uint access, bool inherit, uint pid);
    [DllImport("kernel32", CharSet = CharSet.Unicode)] private static extern int GetApplicationUserModelId(nint process, ref uint length, StringBuilder id);
    [DllImport("kernel32", CharSet = CharSet.Unicode)] private static extern bool QueryFullProcessImageNameW(nint process, uint flags, StringBuilder name, ref uint size);
}
