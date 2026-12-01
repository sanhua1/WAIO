using System.Runtime.InteropServices;
using Waio.Feature.Clipboard.Domain;

namespace Waio.Feature.Clipboard.Infrastructure;

/// <summary>
/// 提取 Windows 文件/文件夹的系统图标并转成预乘 BGRA(供 WinUI WriteableBitmap 显示)。
/// 文件仍在磁盘时优先用 IShellItemImageFactory 取匹配 DPI 的清晰图标;文件已被删除或移动时,
/// 退回 SHGetFileInfoW(SHGFI_USEFILEATTRIBUTES) 按扩展名/目录属性取系统关联图标。
/// </summary>
internal static unsafe class FileIcons
{
    private const int ImageIconOnly = 0x1 | 0x4; // SIIGBF_BIGGERSIZEOK | SIIGBF_ICONONLY
    private const uint ShgfiIcon = 0x000000100;
    private const uint ShgfiLargeIcon = 0x000000000;
    private const uint ShgfiUseFileAttributes = 0x000000010;
    private const uint FileAttributeDirectory = 0x00000010;
    private const uint FileAttributeNormal = 0x00000080;

    private static readonly Guid IidShellItem = new("43826d1e-e718-42ee-bc55-a1e261c37bfe");
    private static readonly Guid IidShellItemImageFactory = new("bcc18b79-ba16-442f-80c4-8a59c30c463b");

    /// <summary>必须在 STA 线程调用。</summary>
    public static FileIconResult Load(string path, int size)
    {
        var trimmed = path.Trim();
        var isDirectory = FileIconInfo.LooksLikeDirectory(trimmed) || Directory.Exists(trimmed);
        var key = FileIconInfo.CacheKey(trimmed, isDirectory);
        var clamped = Math.Clamp(size, 16, 128);

        IconPixels? pixels = null;
        if (isDirectory || File.Exists(trimmed))
        {
            pixels = TryLoadViaShellItem(trimmed, clamped);
        }

        pixels ??= TryLoadByAttributes(trimmed, isDirectory);
        return new FileIconResult(key, isDirectory, pixels);
    }

    private static IconPixels? TryLoadViaShellItem(string path, int size)
    {
        if (SHCreateItemFromParsingName(path, 0, IidShellItem, out var item) < 0 || item == 0)
        {
            return null;
        }

        nint factory = 0;
        nint bitmap = 0;
        try
        {
            var vtbl = *(void***)item;
            var iid = IidShellItemImageFactory;
            var qi = (delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)vtbl[0];
            if (qi(item, &iid, &factory) < 0 || factory == 0)
            {
                return null;
            }

            var factoryVtbl = *(void***)factory;
            var getImage = (delegate* unmanaged[Stdcall]<nint, NativeSize, int, nint*, int>)factoryVtbl[3];
            if (getImage(factory, new NativeSize(size, size), ImageIconOnly, &bitmap) < 0 || bitmap == 0)
            {
                return null;
            }

            return ReadBitmap(bitmap, mask: 0);
        }
        finally
        {
            if (bitmap != 0)
            {
                _ = DeleteObject(bitmap);
            }

            Release(ref factory);
            Release(ref item);
        }
    }

    private static IconPixels? TryLoadByAttributes(string path, bool isDirectory)
    {
        var ext = Path.GetExtension(path.TrimEnd('\\', '/'));
        var query = isDirectory ? "folder" : (string.IsNullOrEmpty(ext) ? "file" : "file" + ext);
        var attrs = isDirectory ? FileAttributeDirectory : FileAttributeNormal;
        var flags = ShgfiIcon | ShgfiLargeIcon | ShgfiUseFileAttributes;

        if (SHGetFileInfo(query, attrs, out var info, (uint)Marshal.SizeOf<ShFileInfo>(), flags) == 0 || info.Icon == 0)
        {
            return null;
        }

        try
        {
            return ReadIcon(info.Icon);
        }
        finally
        {
            _ = DestroyIcon(info.Icon);
        }
    }

    private static IconPixels? ReadIcon(nint icon)
    {
        if (!GetIconInfo(icon, out var info))
        {
            return null;
        }

        try
        {
            return info.ColorBitmap != 0 ? ReadBitmap(info.ColorBitmap, info.MaskBitmap) : null;
        }
        finally
        {
            if (info.ColorBitmap != 0)
            {
                _ = DeleteObject(info.ColorBitmap);
            }

            if (info.MaskBitmap != 0)
            {
                _ = DeleteObject(info.MaskBitmap);
            }
        }
    }

    private static IconPixels? ReadBitmap(nint bitmap, nint mask)
    {
        if (GetObject(bitmap, Marshal.SizeOf<BitmapHeader>(), out var header) == 0 || header.Width <= 0 || header.Height <= 0)
        {
            return null;
        }

        var width = header.Width;
        var height = Math.Abs(header.Height);
        var pixels = ReadBgra(bitmap, width, height);
        if (pixels is null)
        {
            return null;
        }

        var maskPixels = !HasAnyAlpha(pixels) && mask != 0 ? ReadBgra(mask, width, height) : null;
        FixAlpha(pixels, maskPixels);
        return new IconPixels(width, height, pixels);
    }

    private static byte[]? ReadBgra(nint bitmap, int width, int height)
    {
        var info = new BitmapInfoHeader
        {
            Size = Marshal.SizeOf<BitmapInfoHeader>(),
            Width = width,
            Height = -height, // 自顶向下
            Planes = 1,
            BitCount = 32,
        };
        var pixels = new byte[width * height * 4];
        var dc = CreateCompatibleDC(0);
        try
        {
            return GetDIBits(dc, bitmap, 0, (uint)height, pixels, ref info, 0) == 0 ? null : pixels;
        }
        finally
        {
            _ = DeleteDC(dc);
        }
    }

    private static bool HasAnyAlpha(byte[] bgra)
    {
        for (var i = 3; i < bgra.Length; i += 4)
        {
            if (bgra[i] != 0)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// 统一成预乘 BGRA:带 alpha 通道但未预乘的按 alpha 预乘;无 alpha 通道的若提供掩码位图则按掩码扣透明边,否则置不透明。
    /// </summary>
    internal static void FixAlpha(byte[] bgra, byte[]? maskBgra = null)
    {
        var anyAlpha = false;
        var straight = false;
        for (var i = 0; i < bgra.Length; i += 4)
        {
            var a = bgra[i + 3];
            anyAlpha |= a != 0;
            straight |= bgra[i] > a || bgra[i + 1] > a || bgra[i + 2] > a;
        }

        if (!anyAlpha)
        {
            var hasMask = maskBgra is not null && maskBgra.Length == bgra.Length;
            for (var i = 0; i < bgra.Length; i += 4)
            {
                if (hasMask && (maskBgra![i] != 0 || maskBgra[i + 1] != 0 || maskBgra[i + 2] != 0))
                {
                    bgra[i] = 0;
                    bgra[i + 1] = 0;
                    bgra[i + 2] = 0;
                    bgra[i + 3] = 0;
                }
                else
                {
                    bgra[i + 3] = 255;
                }
            }

            return;
        }

        if (straight)
        {
            for (var i = 0; i < bgra.Length; i += 4)
            {
                var a = bgra[i + 3];
                bgra[i] = (byte)(bgra[i] * a / 255);
                bgra[i + 1] = (byte)(bgra[i + 1] * a / 255);
                bgra[i + 2] = (byte)(bgra[i + 2] * a / 255);
            }
        }
    }

    private static void Release(ref nint obj)
    {
        if (obj != 0)
        {
            var vtbl = *(void***)obj;
            ((delegate* unmanaged[Stdcall]<nint, uint>)vtbl[2])(obj);
            obj = 0;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly struct NativeSize(int width, int height)
    {
        public readonly int Width = width;
        public readonly int Height = height;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ShFileInfo
    {
        public nint Icon;
        public int Index;
        public uint Attributes;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string DisplayName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)]
        public string TypeName;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IconInfo
    {
        public int IsIcon;
        public int HotspotX;
        public int HotspotY;
        public nint MaskBitmap;
        public nint ColorBitmap;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapHeader
    {
        public int Type;
        public int Width;
        public int Height;
        public int WidthBytes;
        public ushort Planes;
        public ushort BitsPixel;
        public nint Bits;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfoHeader
    {
        public int Size;
        public int Width;
        public int Height;
        public ushort Planes;
        public ushort BitCount;
        public int Compression;
        public int SizeImage;
        public int XPelsPerMeter;
        public int YPelsPerMeter;
        public int ClrUsed;
        public int ClrImportant;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHCreateItemFromParsingName(string path, nint bindContext, in Guid iid, out nint item);

    [DllImport("shell32.dll", EntryPoint = "SHGetFileInfoW", CharSet = CharSet.Unicode)]
    private static extern nint SHGetFileInfo(string path, uint fileAttributes, out ShFileInfo info, uint size, uint flags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetIconInfo(nint icon, out IconInfo info);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(nint icon);

    [DllImport("gdi32.dll", EntryPoint = "GetObjectW")]
    private static extern int GetObject(nint obj, int size, out BitmapHeader header);

    [DllImport("gdi32.dll")]
    private static extern int GetDIBits(nint dc, nint bitmap, uint start, uint lines, byte[] bits, ref BitmapInfoHeader info, uint usage);

    [DllImport("gdi32.dll")]
    private static extern nint CreateCompatibleDC(nint dc);

    [DllImport("gdi32.dll")]
    private static extern int DeleteDC(nint dc);

    [DllImport("gdi32.dll")]
    private static extern int DeleteObject(nint obj);
}
