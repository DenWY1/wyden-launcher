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
        var wb = new WriteableBitmap(new PixelSize(w, h), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul);
        using (var fb = wb.Lock())
        {
            bitmap.CopyPixels(new PixelRect(0, 0, w, h), fb.Address, fb.RowBytes * h, fb.RowBytes);
        }

        var pixels = ReadPixelsFromWriteable(wb);
        // Unpremultiply semi-transparent pixels from Skia's native Premul buffer into exact straight BGRA
        for (var i = 0; i < pixels.Length; i++)
        {
            var px = pixels[i];
            var a = (px >> 24) & 0xFF;
            if (a is > 0 and < 255)
            {
                var r = Math.Min(255u, (((px >> 16) & 0xFF) * 255u + (a >> 1)) / a);
                var g = Math.Min(255u, (((px >> 8) & 0xFF) * 255u + (a >> 1)) / a);
                var b = Math.Min(255u, ((px & 0xFF) * 255u + (a >> 1)) / a);
                pixels[i] = (a << 24) | (r << 16) | (g << 8) | b;
            }
            else if (a == 0)
            {
                pixels[i] = 0;
            }
        }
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
/// Загружает встроенные оригинальные PNG-скины Steve и Alex из ресурсов.
/// </summary>
public static class BuiltInMinecraftTextures
{
    public static PixelTexture CreateSteveSkin() =>
        PixelTexture.TryLoadSkinFromAsset("avares://WyDen/Assets/Skins/steve.png")
        ?? CreateSolidFallback(0xFF009EA8u);

    public static PixelTexture CreateAlexSkin() =>
        PixelTexture.TryLoadSkinFromAsset("avares://WyDen/Assets/Skins/alex.png")
        ?? CreateSolidFallback(0xFF6DA342u);

    private static PixelTexture CreateSolidFallback(uint color)
    {
        var p = new uint[64 * 64];
        Array.Fill(p, color);
        return new PixelTexture(64, 64, p);
    }
}
