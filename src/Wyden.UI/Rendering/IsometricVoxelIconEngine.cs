using System.Collections.Concurrent;
using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Wyden.Core.Models;

namespace Wyden.UI.Rendering;

public sealed record IconBackgroundOption(string Id, string Label, string HexColor, SolidColorBrush Brush);
public sealed record VoxelModelOption(string Id, string Label, McIconCategory Category, Bitmap Preview);

public static class IsometricVoxelIconEngine
{
    private static readonly ConcurrentDictionary<string, Bitmap> RawModelCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, Bitmap> ComposedCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, Bitmap> CustomFileCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<ModLoaderType, Bitmap> LoaderEmblemCache = new();
    private static readonly Dictionary<ModPlatform, Bitmap> PlatformLogoCache = new();

    private static readonly HashSet<string> LegacyBundledIds = new(StringComparer.OrdinalIgnoreCase)
    {
        "grass", "crafting", "furnace", "chest", "enderchest", "bookshelf", "redstone",
        "diamond", "emerald", "gold", "tnt", "slime", "creeper", "skeleton", "zombie",
        "beacon", "enchant", "lantern", "anvil", "sword", "pickaxe", "command",
        "netherportal", "pumpkin", "cake", "bed", "campfire", "compass", "potion", "spawner"
    };

    private static IReadOnlyList<VoxelModelOption>? _cachedModels;

    public static IReadOnlyList<IconBackgroundOption> Backgrounds { get; } =
    [
        MakeBg("slate", "Графит", "#2A2F3A"),
        MakeBg("night", "Оникс", "#181B22"),
        MakeBg("blue", "Синий", "#2563EB"),
        MakeBg("indigo", "Индиго", "#4F46E5"),
        MakeBg("cyan", "Бирюза", "#0891B2"),
        MakeBg("emerald", "Изумруд", "#16A34A"),
        MakeBg("lime", "Лайм", "#65A30D"),
        MakeBg("amber", "Янтарь", "#D97706"),
        MakeBg("orange", "Оранжевый", "#EA580C"),
        MakeBg("coral", "Коралл", "#E11D48"),
        MakeBg("crimson", "Рубин", "#B91C1C"),
        MakeBg("purple", "Пурпур", "#7C3AED")
    ];

    public static void InitializeMinecraftDirectories(string versionsDirectory, string cacheDirectory)
    {
        MinecraftClientIconRenderer.ConfigureDirectories(versionsDirectory, cacheDirectory);
        ClearRenderedCaches();
    }

    public static bool HasAuthenticMinecraftTextures => MinecraftClientIconRenderer.HasLocalMinecraftJar();

    public static void ClearRenderedCaches()
    {
        var rawCopy = RawModelCache.Values.ToArray();
        RawModelCache.Clear();
        _cachedModels = null;
        foreach (var bmp in rawCopy)
        {
            try { bmp.Dispose(); } catch { /* ignore */ }
        }

        // Note: do NOT dispose ComposedCache here because live InstanceCardViewModel items may still reference them until refreshed
        ComposedCache.Clear();
        MinecraftClientIconRenderer.ResetJarDiscovery();
    }

    public static void TrimPickerCache()
    {
        _cachedModels = null;
        var rawCopy = RawModelCache.Values.ToArray();
        RawModelCache.Clear();
        foreach (var bmp in rawCopy)
        {
            try { bmp.Dispose(); } catch { /* ignore */ }
        }
    }

    public static IReadOnlyList<VoxelModelOption> Models
    {
        get
        {
            if (_cachedModels is not null)
                return _cachedModels;

            // Warm jar discovery once before parallel icon rendering
            _ = MinecraftClientIconRenderer.HasLocalMinecraftJar();
            var defs = MinecraftClientIconRenderer.Definitions;
            var results = new VoxelModelOption[defs.Count];
            Parallel.For(0, defs.Count, new ParallelOptions { MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount, 2, 8) }, i =>
            {
                var def = defs[i];
                results[i] = new VoxelModelOption(def.Id, def.Label, def.Category, LoadRawModelBitmap(def.Id));
            });

            _cachedModels = results;
            return _cachedModels;
        }
    }

    public static Task<IReadOnlyList<VoxelModelOption>> GetModelsAsync()
    {
        if (_cachedModels is not null)
            return Task.FromResult(_cachedModels);

        return Task.Run(() => Models);
    }

    public static string MakeVoxelKey(string bgId, string modelId) => $"voxel:{bgId}:{modelId}";

    public static (string BgId, string ModelId) ParseVoxelKey(string? iconPath, ModLoaderType fallbackLoader)
    {
        if (!string.IsNullOrWhiteSpace(iconPath))
        {
            if (iconPath.StartsWith("voxel:", StringComparison.OrdinalIgnoreCase))
            {
                var parts = iconPath.Split(':');
                if (parts.Length == 3)
                    return (parts[1], parts[2]);
            }

            if (iconPath.StartsWith("preset:", StringComparison.OrdinalIgnoreCase))
            {
                return iconPath.ToLowerInvariant() switch
                {
                    "preset:grass" or "preset:cube" => ("emerald", "grass"),
                    "preset:tech" or "preset:layers" or "preset:cpu" => ("blue", "beacon"),
                    "preset:furnace" or "preset:wrench" => ("amber", "furnace"),
                    "preset:redstone" or "preset:zap" => ("crimson", "redstone"),
                    "preset:tnt" or "preset:sword" => ("coral", "tnt"),
                    "preset:bookshelf" or "preset:book" => ("purple", "enchant"),
                    "preset:ender" or "preset:star" => ("indigo", "ender_eye"),
                    "preset:crafting" or "preset:shield" => ("orange", "crafting"),
                    "preset:flame" or "preset:obsidian" => ("night", "lantern"),
                    _ => ("slate", "crafting")
                };
            }
        }

        return fallbackLoader switch
        {
            ModLoaderType.Fabric => ("blue", "diamond"),
            ModLoaderType.Quilt => ("purple", "enchant"),
            ModLoaderType.Forge => ("amber", "furnace"),
            ModLoaderType.NeoForge => ("crimson", "redstone"),
            _ => ("emerald", "grass")
        };
    }

    public static string GetDefaultKeyForLoader(ModLoaderType loader)
    {
        var (bg, model) = ParseVoxelKey(null, loader);
        return MakeVoxelKey(bg, model);
    }

    public static string GenerateRandomVoxelKey()
    {
        var bg = Backgrounds[Random.Shared.Next(Backgrounds.Count)].Id;
        var list = MinecraftClientIconRenderer.Definitions;
        var model = list[Random.Shared.Next(list.Count)].Id;
        return MakeVoxelKey(bg, model);
    }

    public static IImage ResolveIcon(string? iconPath, ModLoaderType fallbackLoader)
    {
        if (!string.IsNullOrWhiteSpace(iconPath) &&
            !iconPath.StartsWith("voxel:", StringComparison.OrdinalIgnoreCase) &&
            !iconPath.StartsWith("preset:", StringComparison.OrdinalIgnoreCase) &&
            File.Exists(iconPath))
        {
            if (CustomFileCache.TryGetValue(iconPath, out var cachedFile))
                return cachedFile;

            try
            {
                using var stream = File.OpenRead(iconPath);
                var bmp = Bitmap.DecodeToWidth(stream, 96);
                CustomFileCache[iconPath] = bmp;
                return bmp;
            }
            catch
            {
                // fallback below
            }
        }

        var (bgId, modelId) = ParseVoxelKey(iconPath, fallbackLoader);
        return GetComposedIcon(bgId, modelId);
    }

    public static Bitmap GetComposedIcon(string bgId, string modelId, int size = 96)
    {
        var cacheKey = $"{bgId}:{modelId}:{size}";
        if (ComposedCache.TryGetValue(cacheKey, out var existing))
            return existing;

        var bgOpt = Backgrounds.FirstOrDefault(b => string.Equals(b.Id, bgId, StringComparison.OrdinalIgnoreCase))
                    ?? Backgrounds[0];

        var rawModel = LoadRawModelBitmap(modelId);
        var rtb = new RenderTargetBitmap(new PixelSize(size, size), new Vector(96, 96));

        using (var ctx = rtb.CreateDrawingContext())
        {
            ctx.FillRectangle(bgOpt.Brush, new Rect(0, 0, size, size));
            var dstRect = new Rect(0, 0, size, size);
            ctx.DrawImage(rawModel, dstRect);
        }

        ComposedCache[cacheKey] = rtb;
        return rtb;
    }

    public static void InvalidateCustomCache(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        if (CustomFileCache.TryRemove(path, out var old)) old.Dispose();
    }

    public static Bitmap GetLoaderEmblem(ModLoaderType loader)
    {
        if (LoaderEmblemCache.TryGetValue(loader, out var cached))
            return cached;

        var fileName = loader switch
        {
            ModLoaderType.Fabric => "fabric.png",
            ModLoaderType.Quilt => "quilt.png",
            ModLoaderType.Forge => "forge.png",
            ModLoaderType.NeoForge => "neoforge.png",
            _ => "vanilla.png"
        };

        var uri = new Uri($"avares://WyDen/Assets/Loaders/{fileName}");
        using var stream = AssetLoader.Open(uri);
        var bmp = Bitmap.DecodeToWidth(stream, 64);
        LoaderEmblemCache[loader] = bmp;
        return bmp;
    }

    public static Bitmap GetPlatformLogo(ModPlatform platform)
    {
        if (PlatformLogoCache.TryGetValue(platform, out var cached))
            return cached;

        var fileName = platform == ModPlatform.CurseForge ? "curseforge.png" : "modrinth.png";
        var uri = new Uri($"avares://WyDen/Assets/Platforms/{fileName}");
        using var stream = AssetLoader.Open(uri);
        var bmp = Bitmap.DecodeToWidth(stream, 64);
        PlatformLogoCache[platform] = bmp;
        return bmp;
    }

    private static Bitmap LoadRawModelBitmap(string modelId)
    {
        var normalized = string.IsNullOrWhiteSpace(modelId) ? "grass" : modelId.ToLowerInvariant();
        if (RawModelCache.TryGetValue(normalized, out var cached))
            return cached;

        // Primary: Minecraft 16x16 texture render from local client.jar
        var mcRendered = MinecraftClientIconRenderer.TryRenderOrLoadCached(normalized, 96);
        if (mcRendered is not null)
        {
            RawModelCache[normalized] = mcRendered;
            return mcRendered;
        }

        // Fallback before any Minecraft client.jar (or when an older local jar lacks 1.21+ textures like mace):
        // crisp 16x16 pixelated procedural block or item sprite
        var procedural = MinecraftClientIconRenderer.RenderProceduralIcon(normalized, 96);
        RawModelCache[normalized] = procedural;
        return procedural;
    }

    private static IconBackgroundOption MakeBg(string id, string label, string hex) =>
        new(id, label, hex, new SolidColorBrush(Color.Parse(hex)));
}
