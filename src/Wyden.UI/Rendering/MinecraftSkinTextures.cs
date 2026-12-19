using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;

namespace Wyden.UI.Rendering;

/// <summary>
/// Хранит декодированную пиксельную текстуру (BGRA8888) для скина (64x64) или плаща (64x32),
/// загружает PNG из файлов и встроенных ресурсов (avares://), поддерживает legacy 64x32 скины.
/// </summary>
public sealed class PixelTexture
{
    public PixelTexture(int width, int height, uint[] pixelsBgra)
    {
        Width = width;
        Height = height;
        Pixels = pixelsBgra;
    }

    public int Width { get; }
    public int Height { get; }
    public uint[] Pixels { get; }

    public void SaveAsPng(string filePath)
    {
        var wb = new WriteableBitmap(new PixelSize(Width, Height), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Unpremul);
        using (var fb = wb.Lock())
        {
            var rowInts = new int[Width];
            for (var y = 0; y < Height; y++)
            {
                for (var x = 0; x < Width; x++)
                    rowInts[x] = unchecked((int)Pixels[y * Width + x]);
                var dstPtr = IntPtr.Add(fb.Address, y * fb.RowBytes);
                System.Runtime.InteropServices.Marshal.Copy(rowInts, 0, dstPtr, Width);
            }
        }

        wb.Save(filePath, PngBitmapEncoderOptions.Default);
    }

    public static PixelTexture? TryLoadSkinFromFile(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            return null;

        try
        {
            using var stream = File.OpenRead(filePath);
            using var bitmap = new Bitmap(stream);
            return ExtractSkinTexture(bitmap);
        }
        catch
        {
            return null;
        }
    }

    public static PixelTexture? TryLoadSkinFromAsset(string assetUri)
    {
        try
        {
            var uri = new Uri(assetUri);
            if (!AssetLoader.Exists(uri))
                return null;

            using var stream = AssetLoader.Open(uri);
            using var bitmap = new Bitmap(stream);
            return ExtractSkinTexture(bitmap);
        }
        catch
        {
            return null;
        }
    }

    public static PixelTexture? TryLoadCapeFromFile(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            return null;

        try
        {
            using var stream = File.OpenRead(filePath);
            using var bitmap = new Bitmap(stream);
            return ExtractRawTexture(bitmap);
        }
        catch
        {
            return null;
        }
    }

    private static PixelTexture ExtractRawTexture(Bitmap bitmap)
    {
        var w = bitmap.PixelSize.Width;
        var h = bitmap.PixelSize.Height;
        var wb = new WriteableBitmap(new PixelSize(w, h), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Unpremul);
        using (var fb = wb.Lock())
        {
            bitmap.CopyPixels(new PixelRect(0, 0, w, h), fb.Address, fb.RowBytes * h, fb.RowBytes);
        }

        var pixels = ReadPixelsFromWriteable(wb);
        return new PixelTexture(w, h, pixels);
    }

    private static PixelTexture ExtractSkinTexture(Bitmap bitmap)
    {
        var raw = ExtractRawTexture(bitmap);

        // Legacy 64x32 skin -> upgrade to 64x64 by copying Right Arm & Right Leg into Left slots.
        if (raw.Width == raw.Height * 2)
        {
            var w = raw.Width;
            var h = raw.Width;
            var upgraded = new uint[w * h];
            Array.Copy(raw.Pixels, upgraded, raw.Pixels.Length);

            var scale = w / 64;
            CopyRegion(upgraded, w, 0 * scale, 16 * scale, 16 * scale, 48 * scale, 16 * scale, 16 * scale);
            CopyRegion(upgraded, w, 40 * scale, 16 * scale, 32 * scale, 48 * scale, 16 * scale, 16 * scale);
            return new PixelTexture(w, h, upgraded);
        }

        return raw;
    }

    private static uint[] ReadPixelsFromWriteable(WriteableBitmap wb)
    {
        var w = wb.PixelSize.Width;
        var h = wb.PixelSize.Height;
        var result = new uint[w * h];

        using var fb = wb.Lock();
        var rowInts = new int[w];
        for (var y = 0; y < h; y++)
        {
            var srcPtr = IntPtr.Add(fb.Address, y * fb.RowBytes);
            System.Runtime.InteropServices.Marshal.Copy(srcPtr, rowInts, 0, w);
            for (var x = 0; x < w; x++)
                result[y * w + x] = unchecked((uint)rowInts[x]);
        }

        return result;
    }

    private static void CopyRegion(uint[] pixels, int stride, int srcX, int srcY, int dstX, int dstY, int w, int h)
    {
        for (var y = 0; y < h; y++)
            for (var x = 0; x < w; x++)
                pixels[(dstY + y) * stride + (dstX + x)] = pixels[(srcY + y) * stride + (srcX + x)];
    }

    public WriteableBitmap CreateHeadPreview(int outputSize = 96)
    {
        var wb = new WriteableBitmap(new PixelSize(outputSize, outputSize), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul);
        var scale = Math.Max(1, Width / 64);
        var faceX = 8 * scale;
        var faceY = 8 * scale;
        var hatX = 40 * scale;
        var hatY = 8 * scale;
        var faceSize = 8 * scale;

        var row = new int[outputSize];
        using var fb = wb.Lock();
        for (var y = 0; y < outputSize; y++)
        {
            var ty = (int)((long)y * faceSize / outputSize);
            for (var x = 0; x < outputSize; x++)
            {
                var tx = (int)((long)x * faceSize / outputSize);
                var basePx = Pixels[(faceY + ty) * Width + (faceX + tx)];
                var hatPx = Pixels[(hatY + ty) * Width + (hatX + tx)];
                var finalPx = BlendOver(basePx | 0xFF000000u, hatPx);
                row[x] = unchecked((int)ToPremultiplied(finalPx));
            }

            System.Runtime.InteropServices.Marshal.Copy(row, 0, IntPtr.Add(fb.Address, y * fb.RowBytes), outputSize);
        }

        return wb;
    }

    public WriteableBitmap CreateCapePreview(int outputWidth = 80, int outputHeight = 128)
    {
        var wb = new WriteableBitmap(new PixelSize(outputWidth, outputHeight), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul);
        var sx = Math.Max(1, Width / 64);
        var sy = Math.Max(1, Height / 32);
        var capeX = 1 * sx;
        var capeY = 1 * sy;
        var capeW = 10 * sx;
        var capeH = 16 * sy;

        var row = new int[outputWidth];
        using var fb = wb.Lock();
        for (var y = 0; y < outputHeight; y++)
        {
            var ty = Math.Clamp((int)((long)y * capeH / outputHeight), 0, capeH - 1);
            for (var x = 0; x < outputWidth; x++)
            {
                var tx = Math.Clamp((int)((long)x * capeW / outputWidth), 0, capeW - 1);
                var px = Pixels[(capeY + ty) * Width + (capeX + tx)] | 0xFF000000u;
                row[x] = unchecked((int)ToPremultiplied(px));
            }

            System.Runtime.InteropServices.Marshal.Copy(row, 0, IntPtr.Add(fb.Address, y * fb.RowBytes), outputWidth);
        }

        return wb;
    }

    private static uint BlendOver(uint dst, uint src)
    {
        var sa = (src >> 24) & 0xFF;
        if (sa == 0) return dst;
        if (sa == 255) return src;

        var inv = 255 - sa;
        var sr = (src >> 16) & 0xFF;
        var sg = (src >> 8) & 0xFF;
        var sb = src & 0xFF;

        var dr = (dst >> 16) & 0xFF;
        var dg = (dst >> 8) & 0xFF;
        var db = dst & 0xFF;

        var r = (sr * sa + dr * inv) / 255;
        var g = (sg * sa + dg * inv) / 255;
        var b = (sb * sa + db * inv) / 255;
        return 0xFF000000u | (r << 16) | (g << 8) | b;
    }

    private static uint ToPremultiplied(uint bgra)
    {
        var a = (bgra >> 24) & 0xFF;
        if (a == 255) return bgra;
        if (a == 0) return 0;

        var r = ((bgra >> 16) & 0xFF) * a / 255;
        var g = ((bgra >> 8) & 0xFF) * a / 255;
        var b = (bgra & 0xFF) * a / 255;
        return (a << 24) | (r << 16) | (g << 8) | b;
    }
}

/// <summary>
/// Загружает встроенные оригинальные PNG-скины Steve и Alex из ресурсов, а также встроенные плащи для предпросмотра.
/// </summary>
public static class BuiltInMinecraftTextures
{
    public static PixelTexture CreateSteveSkin() =>
        PixelTexture.TryLoadSkinFromAsset("avares://WyDen/Assets/Skins/steve.png")
        ?? CreateSolidFallback(0xFF009EA8u);

    public static PixelTexture CreateAlexSkin() =>
        PixelTexture.TryLoadSkinFromAsset("avares://WyDen/Assets/Skins/alex.png")
        ?? CreateSolidFallback(0xFF6DA342u);

    public static PixelTexture CreateBlueBannerCape()
    {
        var p = new uint[64 * 32];
        var bg = C(0x16, 0x24, 0x3D);
        var border = C(0x25, 0x63, 0xEB);
        var accent = C(0x60, 0xA5, 0xFA);
        var trim = C(0x0E, 0x17, 0x28);

        FillRect(p, 0, 0, 22, 17, trim);
        DrawCapeEmblem(p, 1, 1, bg, border, accent);
        DrawCapeEmblem(p, 12, 1, bg, border, accent);
        return new PixelTexture(64, 32, p);
    }

    public static PixelTexture CreateCrimsonGoldCape()
    {
        var p = new uint[64 * 32];
        var bg = C(0x7F, 0x1D, 0x1D);
        var border = C(0xDC, 0x26, 0x26);
        var gold = C(0xF5, 0x9E, 0x0B);
        var trim = C(0x45, 0x0A, 0x0A);

        FillRect(p, 0, 0, 22, 17, trim);
        DrawCapeEmblem(p, 1, 1, bg, border, gold);
        DrawCapeEmblem(p, 12, 1, bg, border, gold);
        return new PixelTexture(64, 32, p);
    }

    public static PixelTexture CreateEmeraldCape()
    {
        var p = new uint[64 * 32];
        var bg = C(0x14, 0x53, 0x2D);
        var border = C(0x16, 0xA3, 0x4A);
        var gem = C(0x86, 0xEF, 0xAC);
        var trim = C(0x0A, 0x2E, 0x19);

        FillRect(p, 0, 0, 22, 17, trim);
        DrawCapeEmblem(p, 1, 1, bg, border, gem);
        DrawCapeEmblem(p, 12, 1, bg, border, gem);
        return new PixelTexture(64, 32, p);
    }

    public static PixelTexture CreateObsidianPortalCape()
    {
        var p = new uint[64 * 32];
        var bg = C(0x1E, 0x15, 0x33);
        var border = C(0x7E, 0x22, 0xCE);
        var glow = C(0xC0, 0x84, 0xFC);
        var trim = C(0x11, 0x0B, 0x1E);

        FillRect(p, 0, 0, 22, 17, trim);
        DrawCapeEmblem(p, 1, 1, bg, border, glow);
        DrawCapeEmblem(p, 12, 1, bg, border, glow);
        return new PixelTexture(64, 32, p);
    }

    public static PixelTexture CreateSteelMinimalCape()
    {
        var p = new uint[64 * 32];
        var bg = C(0x1C, 0x24, 0x31);
        var border = C(0x3D, 0x4E, 0x68);
        var accent = C(0x94, 0xA3, 0xB8);
        var trim = C(0x10, 0x14, 0x1B);

        FillRect(p, 0, 0, 22, 17, trim);
        DrawCapeEmblem(p, 1, 1, bg, border, accent);
        DrawCapeEmblem(p, 12, 1, bg, border, accent);
        return new PixelTexture(64, 32, p);
    }

    private static PixelTexture CreateSolidFallback(uint color)
    {
        var p = new uint[64 * 64];
        Array.Fill(p, color);
        return new PixelTexture(64, 64, p);
    }

    private static void DrawCapeEmblem(uint[] p, int ox, int oy, uint bg, uint border, uint accent)
    {
        FillRect(p, ox, oy, 10, 16, bg);
        FillRect(p, ox, oy, 10, 1, border);
        FillRect(p, ox, oy + 15, 10, 1, border);
        FillRect(p, ox, oy, 1, 16, border);
        FillRect(p, ox + 9, oy, 1, 16, border);
        FillRect(p, ox + 4, oy + 4, 2, 8, accent);
        FillRect(p, ox + 3, oy + 5, 4, 6, accent);
        FillRect(p, ox + 2, oy + 6, 6, 4, accent);
        FillRect(p, ox + 4, oy + 6, 2, 4, bg);
        FillRect(p, ox + 2, oy + 13, 6, 1, accent);
    }

    private static void FillRect(uint[] p, int x, int y, int w, int h, uint color, int stride = 64)
    {
        for (var j = 0; j < h; j++)
        {
            var py = y + j;
            if (py < 0 || py * stride >= p.Length) continue;
            for (var i = 0; i < w; i++)
            {
                var px = x + i;
                if (px < 0 || px >= stride) continue;
                p[py * stride + px] = color;
            }
        }
    }

    private static uint C(byte r, byte g, byte b, byte a = 255) =>
        ((uint)a << 24) | ((uint)r << 16) | ((uint)g << 8) | b;
}
