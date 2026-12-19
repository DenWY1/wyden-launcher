using System.IO.Compression;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;

namespace Wyden.UI.Rendering;

public enum McIconCategory
{
    Block = 0,
    Item = 1
}

public sealed record McIconDefinition(
    string Id,
    string Label,
    McIconCategory Category,
    string TopOrItemTexture,
    string? LeftTexture = null,
    string? RightTexture = null,
    string? LeftOverlayTexture = null,
    string? RightOverlayTexture = null,
    uint? TopTintRgb = null,
    uint? OverlayTintRgb = null,
    double BlockHeightScale = 1.0);

/// <summary>
/// Рендерер аутентичных иконок сборок прямо из оригинальных 16×16 текстур локального Minecraft client.jar:
/// - Изометрические 3D-блоки с точным пиксельным nearest-neighbor сэмплингом, 2x SSAA краёв и каноничным освещением граней (1.0 / 0.80 / 0.62)
/// - Чёткие пиксель-арт предметы 16×16 с мягкой подложкой-тенью
/// - Поддержка анимированных полос текстур (берётся верхний квадрат) и биомной окраски травы (#79C05A)
/// </summary>
public static class MinecraftClientIconRenderer
{
    private const uint PlainsGrassTint = 0x79C05Au;

    public static IReadOnlyList<McIconDefinition> Definitions { get; } =
    [
        // Isometric block icons rendered from client.jar textures
        new("grass", "Блок травы", McIconCategory.Block, "grass_block_top.png", "grass_block_side.png", "grass_block_side.png", "grass_block_side_overlay.png", "grass_block_side_overlay.png", PlainsGrassTint, PlainsGrassTint),
        new("crafting", "Верстак", McIconCategory.Block, "crafting_table_top.png", "crafting_table_front.png", "crafting_table_side.png"),
        new("furnace", "Печь", McIconCategory.Block, "furnace_top.png", "furnace_front_on.png", "furnace_side.png"),
        new("blast_furnace", "Плавильная печь", McIconCategory.Block, "blast_furnace_top.png", "blast_furnace_front_on.png", "blast_furnace_side.png"),
        new("smoker", "Коптильня", McIconCategory.Block, "smoker_top.png", "smoker_front_on.png", "smoker_side.png"),
        new("smithing", "Стол кузнеца", McIconCategory.Block, "smithing_table_top.png", "smithing_table_front.png", "smithing_table_side.png"),
        new("crafter", "Сборщик", McIconCategory.Block, "crafter_top.png", "crafter_north.png", "crafter_east.png"),
        new("barrel", "Бочка", McIconCategory.Block, "barrel_top.png", "barrel_side.png", "barrel_side.png"),
        new("bookshelf", "Книжная полка", McIconCategory.Block, "oak_planks.png", "bookshelf.png", "bookshelf.png"),
        new("chiseled_bookshelf", "Резная полка", McIconCategory.Block, "chiseled_bookshelf_top.png", "chiseled_bookshelf_occupied.png", "chiseled_bookshelf_side.png"),
        new("tnt", "Динамит", McIconCategory.Block, "tnt_top.png", "tnt_side.png", "tnt_side.png"),
        new("enchant", "Стол чар", McIconCategory.Block, "enchanting_table_top.png", "enchanting_table_side.png", "enchanting_table_side.png", BlockHeightScale: 0.75),
        new("command", "Командный блок", McIconCategory.Block, "command_block_side.png", "command_block_front.png", "command_block_side.png"),
        new("repeating_command", "Цикличный блок", McIconCategory.Block, "repeating_command_block_side.png", "repeating_command_block_front.png", "repeating_command_block_side.png"),
        new("diamond", "Алмазная руда", McIconCategory.Block, "diamond_ore.png", "diamond_ore.png", "diamond_ore.png"),
        new("deepslate_diamond", "Глубинный алмаз", McIconCategory.Block, "deepslate_diamond_ore.png", "deepslate_diamond_ore.png", "deepslate_diamond_ore.png"),
        new("emerald", "Изумрудная руда", McIconCategory.Block, "emerald_ore.png", "emerald_ore.png", "emerald_ore.png"),
        new("gold", "Золотой блок", McIconCategory.Block, "gold_block.png", "gold_block.png", "gold_block.png"),
        new("redstone", "Блок редстоуна", McIconCategory.Block, "redstone_block.png", "redstone_block.png", "redstone_block.png"),
        new("netherite", "Незеритовый блок", McIconCategory.Block, "netherite_block.png", "netherite_block.png", "netherite_block.png"),
        new("ancient_debris", "Древние обломки", McIconCategory.Block, "ancient_debris_top.png", "ancient_debris_side.png", "ancient_debris_side.png"),
        new("amethyst", "Аметист", McIconCategory.Block, "amethyst_block.png", "amethyst_block.png", "amethyst_block.png"),
        new("copper", "Медный блок", McIconCategory.Block, "copper_block.png", "copper_block.png", "copper_block.png"),
        new("obsidian", "Обсидиан", McIconCategory.Block, "obsidian.png", "obsidian.png", "obsidian.png"),
        new("crying_obsidian", "Плачущий обсидиан", McIconCategory.Block, "crying_obsidian.png", "crying_obsidian.png", "crying_obsidian.png"),
        new("glowstone", "Светокамень", McIconCategory.Block, "glowstone.png", "glowstone.png", "glowstone.png"),
        new("sea_lantern", "Морской фонарь", McIconCategory.Block, "sea_lantern.png", "sea_lantern.png", "sea_lantern.png"),
        new("magma", "Магма", McIconCategory.Block, "magma.png", "magma.png", "magma.png"),
        new("slime", "Блок слизи", McIconCategory.Block, "slime_block.png", "slime_block.png", "slime_block.png"),
        new("pumpkin", "Светильник Джека", McIconCategory.Block, "pumpkin_top.png", "jack_o_lantern.png", "pumpkin_side.png"),
        new("jukebox", "Проигрыватель", McIconCategory.Block, "jukebox_top.png", "jukebox_side.png", "jukebox_side.png"),
        new("spawner", "Спавнер", McIconCategory.Block, "spawner.png", "spawner.png", "spawner.png"),
        new("trial_spawner", "Спавнер испытаний", McIconCategory.Block, "trial_spawner_top_active.png", "trial_spawner_side_active.png", "trial_spawner_side_active.png"),
        new("vault", "Хранилище", McIconCategory.Block, "vault_top.png", "vault_front_on.png", "vault_side_on.png"),
        new("sculk_catalyst", "Скалк-катализатор", McIconCategory.Block, "sculk_catalyst_top.png", "sculk_catalyst_side.png", "sculk_catalyst_side.png"),
        new("lodestone", "Магнетит", McIconCategory.Block, "lodestone_top.png", "lodestone_side.png", "lodestone_side.png"),
        new("respawn_anchor", "Якорь возрождения", McIconCategory.Block, "respawn_anchor_top.png", "respawn_anchor_side4.png", "respawn_anchor_side4.png"),
        new("target", "Мишень", McIconCategory.Block, "target_top.png", "target_side.png", "target_side.png"),
        new("beehive", "Улей", McIconCategory.Block, "beehive_end.png", "beehive_front_honey.png", "beehive_side.png"),
        new("moss", "Блок мха", McIconCategory.Block, "moss_block.png", "moss_block.png", "moss_block.png"),
        new("beacon", "Маяк", McIconCategory.Block, "beacon.png", "beacon.png", "beacon.png"),

        // 16x16 pixel-art item icons extracted from client.jar
        new("sword", "Алмазный меч", McIconCategory.Item, "diamond_sword.png"),
        new("netherite_sword", "Незеритовый меч", McIconCategory.Item, "netherite_sword.png"),
        new("pickaxe", "Алмазная кирка", McIconCategory.Item, "diamond_pickaxe.png"),
        new("netherite_pickaxe", "Незеритовая кирка", McIconCategory.Item, "netherite_pickaxe.png"),
        new("mace", "Булава", McIconCategory.Item, "mace.png"),
        new("trident", "Трезубец", McIconCategory.Item, "trident.png"),
        new("elytra", "Элитры", McIconCategory.Item, "elytra.png"),
        new("totem", "Тотем бессмертия", McIconCategory.Item, "totem_of_undying.png"),
        new("ender_pearl", "Жемчуг Края", McIconCategory.Item, "ender_pearl.png"),
        new("ender_eye", "Око Края", McIconCategory.Item, "ender_eye.png"),
        new("nether_star", "Звезда Незера", McIconCategory.Item, "nether_star.png"),
        new("heart_of_the_sea", "Сердце моря", McIconCategory.Item, "heart_of_the_sea.png"),
        new("diamond_gem", "Алмаз", McIconCategory.Item, "diamond.png"),
        new("emerald_gem", "Изумруд", McIconCategory.Item, "emerald.png"),
        new("amethyst_shard", "Осколок аметиста", McIconCategory.Item, "amethyst_shard.png"),
        new("echo_shard", "Осколок эха", McIconCategory.Item, "echo_shard.png"),
        new("golden_apple", "Золотое яблоко", McIconCategory.Item, "golden_apple.png"),
        new("enchanted_book", "Зачарованная книга", McIconCategory.Item, "enchanted_book.png"),
        new("compass", "Компас", McIconCategory.Item, "compass_16.png"),
        new("clock", "Часы", McIconCategory.Item, "clock_00.png"),
        new("lantern", "Фонарь", McIconCategory.Item, "lantern.png"),
        new("soul_lantern", "Фонарь душ", McIconCategory.Item, "soul_lantern.png"),
        new("campfire", "Костёр", McIconCategory.Item, "campfire.png"),
        new("music_disc", "Пластинка", McIconCategory.Item, "music_disc_pigstep.png")
    ];

    private static readonly Dictionary<string, McIconDefinition> DefById =
        Definitions.ToDictionary(d => d.Id, StringComparer.OrdinalIgnoreCase);

    private static string? _versionsDirectory;
    private static string? _cacheDirectory;
    private static IReadOnlyList<string>? _discoveredJarPaths;
    private static bool _jarSearched;

    public static void ConfigureDirectories(string versionsDirectory, string cacheDirectory)
    {
        _versionsDirectory = versionsDirectory;
        _cacheDirectory = Path.Combine(cacheDirectory, "mc-icons-v4");
        ResetJarDiscovery();
    }

    public static void ResetJarDiscovery()
    {
        _jarSearched = false;
        _discoveredJarPaths = null;
    }

    public static bool HasLocalMinecraftJar() => FindClientJarsOrdered().Count > 0;

    public static McIconDefinition? GetDefinition(string id) =>
        DefById.TryGetValue(id, out var def) ? def : null;

    /// <summary>
    /// Возвращает прозрачный 160×160 PNG-битмап выбранного блока или предмета из локального client.jar
    /// (с дисковым кэшем в cache/mc-icons-v1/ для мгновенного старта).
    /// </summary>
    public static Bitmap? TryRenderOrLoadCached(string id, int size = 160)
    {
        if (!DefById.TryGetValue(id, out var def))
            return null;

        // 1. Fast path: load already-rendered PNG from disk cache
        string? cachePath = null;
        if (!string.IsNullOrWhiteSpace(_cacheDirectory))
        {
            cachePath = Path.Combine(_cacheDirectory, $"{def.Id}_{size}.png");
            if (File.Exists(cachePath))
            {
                try
                {
                    using var fs = File.OpenRead(cachePath);
                    return new Bitmap(fs);
                }
                catch
                {
                    // Re-render if cache corrupted
                }
            }
        }

        // 2. Render from local client.jar(s), newest Minecraft dataVersion first (so 1.21+ textures like mace are found even if 1.20.1 was touched more recently)
        var jarPaths = FindClientJarsOrdered();
        if (jarPaths.Count == 0)
            return null;

        WriteableBitmap? rendered = null;
        foreach (var jarPath in jarPaths)
        {
            try
            {
                using var zip = ZipFile.OpenRead(jarPath);
                rendered = def.Id switch
                {
                    "beacon" => RenderBeaconBlock(zip, size),
                    "enchant" => RenderEnchantingTableBlock(zip, size),
                    _ => def.Category == McIconCategory.Block
                        ? RenderIsometricBlock(zip, def, size)
                        : RenderPixelItem(zip, def, size)
                };

                if (rendered is not null)
                    break;
            }
            catch
            {
                // Try next local client.jar
            }
        }

        if (rendered is null)
            return null;

        if (!string.IsNullOrWhiteSpace(cachePath))
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(cachePath)!);
                rendered.Save(cachePath, PngBitmapEncoderOptions.Default);
            }
            catch
            {
                // Non-critical cache write error
            }
        }

        return rendered;
    }

    private static IReadOnlyList<string> FindClientJarsOrdered()
    {
        if (_jarSearched && _discoveredJarPaths is not null &&
            (_discoveredJarPaths.Count == 0 || File.Exists(_discoveredJarPaths[0])))
        {
            return _discoveredJarPaths;
        }

        _jarSearched = true;

        var searchDirs = new List<string>();
        if (!string.IsNullOrWhiteSpace(_versionsDirectory) && Directory.Exists(_versionsDirectory))
            searchDirs.Add(_versionsDirectory);

        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var externalCandidates = new[]
        {
            Path.Combine(appData, ".minecraft", "versions"),
            Path.Combine(appData, "ModrinthApp", "meta", "versions"),
            Path.Combine(appData, "PrismLauncher", "libraries", "com", "mojang", "minecraft"),
            Path.Combine(userProfile, "curseforge", "minecraft", "Install", "versions"),
            Path.Combine(appData, "ATLauncher", "libraries", "com", "mojang", "minecraft"),
            Path.Combine(appData, "ATLauncher", "downloads")
        };

        foreach (var extDir in externalCandidates)
        {
            if (Directory.Exists(extDir) &&
                !searchDirs.Any(d => string.Equals(d, extDir, StringComparison.OrdinalIgnoreCase)))
            {
                searchDirs.Add(extDir);
            }
        }

        if (searchDirs.Count == 0)
        {
            _discoveredJarPaths = [];
            return _discoveredJarPaths;
        }

        // Collect downloaded Vanilla client JARs containing Minecraft block textures, ordered by world_version DESC then LastWriteTimeUtc DESC
        var seenFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var candidates = new List<FileInfo>();
        foreach (var dir in searchDirs)
        {
            try
            {
                foreach (var p in Directory.EnumerateFiles(dir, "*.jar", SearchOption.AllDirectories))
                {
                    if (!seenFiles.Add(p)) continue;
                    var fi = new FileInfo(p);
                    if (fi.Length > 10 * 1024 * 1024)
                        candidates.Add(fi);
                }
            }
            catch
            {
                // Skip unreadable directories
            }
        }

        var validJars = new List<(string Path, int WorldVersion, DateTime LastWriteUtc)>();
        foreach (var fi in candidates.OrderByDescending(fi => fi.LastWriteTimeUtc).Take(24))
        {
            try
            {
                using var zip = ZipFile.OpenRead(fi.FullName);
                if (zip.GetEntry("assets/minecraft/textures/block/grass_block_top.png") is null)
                    continue;

                var worldVersion = 0;
                var verEntry = zip.GetEntry("version.json");
                if (verEntry is not null)
                {
                    try
                    {
                        using var s = verEntry.Open();
                        using var doc = System.Text.Json.JsonDocument.Parse(s);
                        if (doc.RootElement.TryGetProperty("world_version", out var wv) && wv.ValueKind == System.Text.Json.JsonValueKind.Number)
                            worldVersion = wv.GetInt32();
                    }
                    catch
                    {
                        // Non-critical version.json parse error
                    }
                }

                validJars.Add((fi.FullName, worldVersion, fi.LastWriteTimeUtc));
            }
            catch
            {
                // Skip invalid archive
            }
        }

        _discoveredJarPaths = validJars
            .OrderByDescending(x => x.WorldVersion)
            .ThenByDescending(x => x.LastWriteUtc)
            .Select(x => x.Path)
            .ToList();

        return _discoveredJarPaths;
    }

    private static WriteableBitmap? RenderIsometricBlock(ZipArchive zip, McIconDefinition def, int size)
    {
        var topTex = LoadJarSquareTexture(zip, "block", def.TopOrItemTexture);
        var leftTex = LoadJarSquareTexture(zip, "block", def.LeftTexture ?? def.TopOrItemTexture) ?? topTex;
        var rightTex = LoadJarSquareTexture(zip, "block", def.RightTexture ?? def.LeftTexture ?? def.TopOrItemTexture) ?? leftTex;

        if (topTex is null || leftTex is null || rightTex is null)
            return null;

        if (def.TopTintRgb.HasValue)
            topTex = ApplyTint(topTex, def.TopTintRgb.Value);

        if (!string.IsNullOrWhiteSpace(def.LeftOverlayTexture))
        {
            var ovL = LoadJarSquareTexture(zip, "block", def.LeftOverlayTexture);
            if (ovL is not null)
            {
                if (def.OverlayTintRgb.HasValue) ovL = ApplyTint(ovL, def.OverlayTintRgb.Value);
                leftTex = CompositeOverlay(leftTex, ovL);
            }
        }

        if (!string.IsNullOrWhiteSpace(def.RightOverlayTexture))
        {
            var ovR = LoadJarSquareTexture(zip, "block", def.RightOverlayTexture);
            if (ovR is not null)
            {
                if (def.OverlayTintRgb.HasValue) ovR = ApplyTint(ovR, def.OverlayTintRgb.Value);
                rightTex = CompositeOverlay(rightTex, ovR);
            }
        }

        return RenderIsometricFromFaces(topTex, leftTex, rightTex, def.BlockHeightScale, size);
    }

    private static WriteableBitmap RenderIsometricFromFaces(
        PixelTexture topTex,
        PixelTexture leftTex,
        PixelTexture rightTex,
        double blockHeightScale,
        int size)
    {
        // Render at 2x supersampling for ultra-crisp diagonal cube silhouette while keeping 100% sharp nearest-neighbor texels!
        var ss = size * 2;
        var buf = new uint[ss * ss];

        // Canonical isometric cube parameters:
        // Edge length L gives horizontal width = 2 * L * cos(30°) = 1.732 * L, total height = 2 * L
        var cx = ss * 0.50;
        var hScale = Math.Clamp(blockHeightScale, 0.4, 1.0);
        var L = ss * 0.39;
        var dx = L * 0.8660254037844386; // L * cos(30°)
        var dy = L * 0.5;                // L * sin(30°)
        var sideH = L * hScale;

        // Center vertically accounting for block height (e.g. enchanting table 0.75 sits neatly centered)
        var totalHeight = dy * 2.0 + sideH;
        var topPeakY = (ss - totalHeight) * 0.5;

        // 7 projected vertices of the isometric block:
        // Top diamond: P0 (top), P1 (right), P2 (front-center), P3 (left)
        var p0x = cx;      var p0y = topPeakY;
        var p1x = cx + dx; var p1y = topPeakY + dy;
        var p2x = cx;      var p2y = topPeakY + 2 * dy;
        var p3x = cx - dx; var p3y = topPeakY + dy;

        // Bottom vertices shifted down by sideH:
        var b1x = p1x;     var b1y = p1y + sideH;
        var b2x = p2x;     var b2y = p2y + sideH;
        var b3x = p3x;     var b3y = p3y + sideH;

        // Draw faces with exact Minecraft inventory directional shading (Top=1.00, Left=0.80, Right=0.62)
        RasterizeParallelogram(buf, ss, p0x, p0y, p1x - p0x, p1y - p0y, p3x - p0x, p3y - p0y, topTex, 1.00, 1.0);
        RasterizeParallelogram(buf, ss, p3x, p3y, p2x - p3x, p2y - p3y, b3x - p3x, b3y - p3y, leftTex, 0.80, hScale);
        RasterizeParallelogram(buf, ss, p2x, p2y, p1x - p2x, p1y - p2y, b2x - p2x, b2y - p2y, rightTex, 0.62, hScale);

        // Downsample 2x -> 1x cleanly (smooths ONLY outer diagonal cube edges; interior texels stay razor-sharp!)
        var finalPixels = Downsample2x(buf, ss, size);
        return CreateWriteableBitmap(finalPixels, size, size);
    }

    /// <summary>
    /// Универсальный процедурный 16×16 пиксель-арт рендер блоков и предметов (включая булаву),
    /// используемый до первого скачивания Minecraft client.jar или если текстура отсутствует в старом локальном client.jar.
    /// </summary>
    public static WriteableBitmap RenderProceduralIcon(string id, int size = 160)
    {
        var key = string.IsNullOrWhiteSpace(id) ? "grass" : id.ToLowerInvariant();
        var def = GetDefinition(key);
        if (def?.Category == McIconCategory.Item)
            return RenderProceduralPixelItem(key, size);

        return RenderProceduralIsometricBlock(key, size);
    }

    /// <summary>
    /// Оригинальный процедурный 16×16 пиксель-арт рендер изометрических блоков,
    /// используемый до первого скачивания Minecraft client.jar (без копирования ассетов Mojang).
    /// </summary>
    public static WriteableBitmap RenderProceduralIsometricBlock(string id, int size = 160)
    {
        var key = string.IsNullOrWhiteSpace(id) ? "grass" : id.ToLowerInvariant();
        var def = GetDefinition(key);
        var hScale = def?.BlockHeightScale ?? 1.0;

        static uint Rgb(uint hex) => 0xFF000000u | (hex & 0x00FFFFFFu);
        static uint NoiseRgb(uint hex, int x, int y, int seed, int variance = 16)
        {
            var h = unchecked((uint)(x * 374761393 + y * 668265263 + seed * 1442695041));
            h = (h ^ (h >> 13)) * 1274126177u;
            var delta = (int)((h >> 24) % (uint)(variance * 2 + 1)) - variance;
            var r = Math.Clamp((int)((hex >> 16) & 0xFF) + delta, 0, 255);
            var g = Math.Clamp((int)((hex >> 8) & 0xFF) + delta, 0, 255);
            var b = Math.Clamp((int)(hex & 0xFF) + delta, 0, 255);
            return 0xFF000000u | ((uint)r << 16) | ((uint)g << 8) | (uint)b;
        }

        static PixelTexture Make16(Func<int, int, uint> gen)
        {
            var px = new uint[16 * 16];
            for (var y = 0; y < 16; y++)
                for (var x = 0; x < 16; x++)
                    px[y * 16 + x] = gen(x, y);
            return new PixelTexture(16, 16, px);
        }

        static PixelTexture MakeSpeckled(uint baseHex, uint speckHex, int seed, int variance = 14, int threshold = 225) =>
            Make16((x, y) =>
            {
                var h = unchecked((uint)(x * 1597334677 + y * 3812015801 + seed * 2971215073));
                h = (h ^ (h >> 15)) * 2246822519u;
                var v = (int)((h >> 24) & 0xFF);
                if (v >= threshold && x > 0 && x < 15 && y > 0 && y < 15)
                    return NoiseRgb(speckHex, x, y, seed + 7, 10);
                return NoiseRgb(baseHex, x, y, seed, variance);
            });

        static PixelTexture MakeFramed(uint borderHex, uint fillHex, uint accentHex, int seed, bool cross = false) =>
            Make16((x, y) =>
            {
                if (x == 0 || x == 15 || y == 0 || y == 15) return NoiseRgb(borderHex, x, y, seed, 8);
                if (x == 1 || x == 14 || y == 1 || y == 14) return NoiseRgb(accentHex, x, y, seed + 3, 10);
                if (cross && (x == 7 || x == 8 || y == 7 || y == 8)) return NoiseRgb(borderHex, x, y, seed + 5, 8);
                return NoiseRgb(fillHex, x, y, seed, 12);
            });

        PixelTexture top;
        PixelTexture left;
        PixelTexture right;

        switch (key)
        {
            case "grass":
                top = Make16((x, y) => NoiseRgb(0x6BB64E, x, y, 1, 16));
                left = Make16((x, y) =>
                {
                    var drip = 3 + ((x * 7 + 3) % 3);
                    if (y < drip) return NoiseRgb(0x63AD48, x, y, 2, 14);
                    return NoiseRgb(0x8B6342, x, y, 3, 16);
                });
                right = left;
                break;

            case "crafting":
                top = Make16((x, y) =>
                {
                    if (x == 0 || x == 15 || y == 0 || y == 15) return NoiseRgb(0x704B2A, x, y, 10, 8);
                    if (x == 5 || x == 10 || y == 5 || y == 10) return Rgb(0x4F331B);
                    return NoiseRgb(0xC2955E, x, y, 11, 10);
                });
                left = Make16((x, y) =>
                {
                    if (y < 3 || y > 13 || x == 0 || x == 15) return NoiseRgb(0x7C542F, x, y, 12, 8);
                    if (x is 4 or 5 && y is >= 5 and <= 11) return Rgb(0x6C737D);
                    if (x is 10 or 11 && y is >= 5 and <= 11) return Rgb(0x525861);
                    return NoiseRgb(0xB38652, x, y, 13, 10);
                });
                right = MakeFramed(0x704B2A, 0xB38652, 0x9B7042, 14);
                break;

            case "furnace" or "blast_furnace" or "smoker":
                top = MakeFramed(0x5E646D, 0x7D848F, 0x6D747E, 20);
                left = Make16((x, y) =>
                {
                    if (y is >= 3 and <= 5 && x is >= 3 and <= 12) return Rgb(0x262930);
                    if (y is >= 9 and <= 13 && x is >= 4 and <= 11)
                        return y >= 11 ? NoiseRgb(0xFF9F1C, x, y, 21, 18) : NoiseRgb(0xE0531A, x, y, 22, 16);
                    return NoiseRgb(0x7B828D, x, y, 23, 14);
                });
                right = Make16((x, y) => (y % 4 == 0) ? NoiseRgb(0x606670, x, y, 24, 8) : NoiseRgb(0x7E8590, x, y, 25, 14));
                break;

            case "bookshelf" or "chiseled_bookshelf":
                top = Make16((x, y) => (y % 4 == 0) ? Rgb(0x8D663E) : NoiseRgb(0xBA905E, x, y, 30, 10));
                left = Make16((x, y) =>
                {
                    if (y <= 1 || y == 7 || y == 8 || y >= 14) return NoiseRgb(0xA67C4E, x, y, 31, 9);
                    uint[] spineColors = [0xC93838, 0x2F6FD6, 0x389955, 0xD99A2B, 0x8E4EC6, 0xD6D2C4];
                    var bookIdx = (x / 2 + (y > 8 ? 3 : 0)) % spineColors.Length;
                    return (x % 2 == 0) ? NoiseRgb(spineColors[bookIdx], x, y, 32, 10) : NoiseRgb(0x3A2E26, x, y, 33, 6);
                });
                right = left;
                break;

            case "tnt":
                top = Make16((x, y) => (x is 7 or 8 && y is 7 or 8) ? Rgb(0x252830) : (x % 4 == 0 ? Rgb(0xA8261E) : NoiseRgb(0xDB3B32, x, y, 40, 10)));
                left = Make16((x, y) =>
                {
                    if (y is >= 5 and <= 10)
                    {
                        if (y is 6 or 9 && (x is 3 or 7 or 8 or 12)) return Rgb(0x1E2026);
                        if (y is 7 or 8 && (x is 3 or 6 or 9 or 12)) return Rgb(0x1E2026);
                        return NoiseRgb(0xECEEF2, x, y, 41, 6);
                    }
                    return (x % 4 == 0) ? Rgb(0xA8261E) : NoiseRgb(0xDB3B32, x, y, 42, 10);
                });
                right = left;
                break;

            case "enchant":
                top = Make16((x, y) => (x is >= 2 and <= 13 && y is >= 2 and <= 13) ? NoiseRgb(0xB82432, x, y, 50, 12) : NoiseRgb(0x231A33, x, y, 51, 10));
                left = Make16((x, y) => (y < 3) ? NoiseRgb(0xB82432, x, y, 52, 10) : (y == 3 && x % 4 == 2 ? Rgb(0x4EE8E0) : NoiseRgb(0x231A33, x, y, 53, 12)));
                right = left;
                break;

            case "diamond" or "deepslate_diamond" or "diamond_gem" or "sword" or "pickaxe":
                var stoneBg = key == "deepslate_diamond" ? 0x4A4E57u : 0x7A808Au;
                top = MakeSpeckled(stoneBg, 0x46E6DC, 60, 12, 212);
                left = MakeSpeckled(stoneBg, 0x46E6DC, 61, 12, 212);
                right = MakeSpeckled(stoneBg, 0x46E6DC, 62, 12, 212);
                break;

            case "emerald" or "emerald_gem":
                top = MakeSpeckled(0x7A808A, 0x2BD96B, 65, 12, 214);
                left = MakeSpeckled(0x7A808A, 0x2BD96B, 66, 12, 214);
                right = MakeSpeckled(0x7A808A, 0x2BD96B, 67, 12, 214);
                break;

            case "gold" or "golden_apple" or "clock":
                top = MakeFramed(0xC9911E, 0xF5C842, 0xFFE37A, 70);
                left = top;
                right = top;
                break;

            case "redstone":
                top = MakeFramed(0x8C1510, 0xD92B21, 0xFF5A4E, 75);
                left = top;
                right = top;
                break;

            case "netherite" or "ancient_debris" or "netherite_sword" or "netherite_pickaxe":
                top = MakeFramed(0x2A262B, 0x4C464D, 0x625B63, 80, cross: true);
                left = top;
                right = top;
                break;

            case "obsidian" or "crying_obsidian" or "respawn_anchor":
                var obsAccent = key == "crying_obsidian" ? 0x9B4DFFu : 0x462F66u;
                top = MakeSpeckled(0x1D1629, obsAccent, 85, 10, 200);
                left = MakeSpeckled(0x1D1629, obsAccent, 86, 10, 200);
                right = MakeSpeckled(0x1D1629, obsAccent, 87, 10, 200);
                break;

            case "amethyst" or "amethyst_shard":
                top = MakeSpeckled(0x8D56C7, 0xD9B5FF, 90, 14, 210);
                left = MakeSpeckled(0x8D56C7, 0xD9B5FF, 91, 14, 210);
                right = MakeSpeckled(0x8D56C7, 0xD9B5FF, 92, 14, 210);
                break;

            case "copper":
                top = MakeFramed(0x944B2D, 0xCC734B, 0x52B091, 95, cross: true);
                left = top;
                right = top;
                break;

            case "glowstone" or "lantern" or "campfire":
                top = MakeSpeckled(0xC28229, 0xFFE47A, 100, 16, 180);
                left = MakeSpeckled(0xC28229, 0xFFE47A, 101, 16, 180);
                right = MakeSpeckled(0xC28229, 0xFFE47A, 102, 16, 180);
                break;

            case "beacon" or "sea_lantern" or "heart_of_the_sea":
                top = MakeFramed(0x79DCE8, 0x39B8CC, 0xD8FAFF, 105);
                left = top;
                right = top;
                break;

            case "magma":
                top = MakeSpeckled(0x3D1E19, 0xFF7B1A, 110, 12, 185);
                left = MakeSpeckled(0x3D1E19, 0xFF7B1A, 111, 12, 185);
                right = MakeSpeckled(0x3D1E19, 0xFF7B1A, 112, 12, 185);
                break;

            case "slime":
                top = MakeFramed(0x63B84E, 0x8CE070, 0x52A33E, 115);
                left = top;
                right = top;
                break;

            case "pumpkin":
                top = Make16((x, y) => (x is 7 or 8 && y is 7 or 8) ? Rgb(0x4E6E32) : (x % 4 == 0 ? Rgb(0xB86214) : NoiseRgb(0xE07D1E, x, y, 120, 10)));
                left = Make16((x, y) =>
                {
                    var isEye = y is >= 4 and <= 6 && (x is >= 3 and <= 5 || x is >= 10 and <= 12);
                    var isMouth = y is >= 10 and <= 12 && x is >= 3 and <= 12 && ((x + y) % 2 == 0 || y == 11);
                    if (isEye || isMouth) return Rgb(0xFFE066);
                    return (x % 4 == 0) ? Rgb(0xB86214) : NoiseRgb(0xE07D1E, x, y, 121, 10);
                });
                right = Make16((x, y) => (x % 4 == 0) ? Rgb(0xB86214) : NoiseRgb(0xE07D1E, x, y, 122, 10));
                break;

            case "spawner" or "trial_spawner" or "vault":
                top = Make16((x, y) => (x % 4 == 0 || y % 4 == 0 || x == 15 || y == 15) ? NoiseRgb(0x3A536B, x, y, 125, 10) : ((x is >= 5 and <= 10 && y is >= 5 and <= 10) ? Rgb(0xF59E0B) : Rgb(0x141D26)));
                left = top;
                right = top;
                break;

            case "sculk_catalyst" or "echo_shard" or "soul_lantern":
                top = MakeSpeckled(0x0E222B, 0x2ED6E6, 130, 8, 200);
                left = MakeSpeckled(0x0E222B, 0x2ED6E6, 131, 8, 200);
                right = MakeSpeckled(0x0E222B, 0x2ED6E6, 132, 8, 200);
                break;

            case "command" or "repeating_command":
                var cmdBase = key == "repeating_command" ? 0x6F5CA8u : 0xC4875Eu;
                top = MakeFramed(0x5A3F2B, cmdBase, 0x52B8A8, 135, cross: true);
                left = top;
                right = top;
                break;

            case "target":
                top = Make16((x, y) =>
                {
                    var d = Math.Max(Math.Abs(x - 7.5), Math.Abs(y - 7.5));
                    if (d < 2.0 || (d >= 4.0 && d < 6.0)) return NoiseRgb(0xD9362E, x, y, 140, 8);
                    return NoiseRgb(0xEAE4D3, x, y, 141, 8);
                });
                left = top;
                right = top;
                break;

            case "beehive":
                top = MakeFramed(0x8C6B3B, 0xC49A52, 0xA88142, 145);
                left = Make16((x, y) => (y is 5 or 10) ? Rgb(0xF2B830) : NoiseRgb(0xC49A52, x, y, 146, 10));
                right = top;
                break;

            case "moss":
                top = MakeSpeckled(0x548C38, 0x76B84D, 150, 14, 195);
                left = MakeSpeckled(0x548C38, 0x76B84D, 151, 14, 195);
                right = MakeSpeckled(0x548C38, 0x76B84D, 152, 14, 195);
                break;

            case "smithing":
                top = MakeFramed(0x2D313A, 0x454A56, 0x353944, 155);
                left = Make16((x, y) => y < 4 ? NoiseRgb(0x3F4450, x, y, 156, 8) : NoiseRgb(0x54262C, x, y, 157, 10));
                right = left;
                break;

            case "crafter":
                top = MakeFramed(0x4F5560, 0x7B828E, 0xA83232, 160, cross: true);
                left = Make16((x, y) => (y is >= 5 and <= 10 && x is >= 3 and <= 12) ? Rgb(0x23262E) : NoiseRgb(0x787F8A, x, y, 161, 10));
                right = MakeFramed(0x4F5560, 0x767D89, 0x5D636E, 162);
                break;

            case "barrel":
                top = MakeFramed(0x593E25, 0x8F673E, 0x434852, 165);
                left = Make16((x, y) => (y is 2 or 12) ? NoiseRgb(0x464B54, x, y, 166, 8) : (x % 4 == 0 ? Rgb(0x5C4026) : NoiseRgb(0x8D663D, x, y, 167, 10)));
                right = left;
                break;

            case "jukebox":
                top = Make16((x, y) => (y is 7 or 8 && x is >= 4 and <= 11) ? Rgb(0x181A20) : NoiseRgb(0x7D4F36, x, y, 170, 10));
                left = MakeFramed(0x543220, 0x7D4F36, 0x69402B, 171);
                right = left;
                break;

            case "lodestone":
                top = MakeFramed(0x5A5F69, 0x8E94A0, 0x737985, 175, cross: true);
                left = MakeFramed(0x545963, 0x828894, 0x676D78, 176);
                right = left;
                break;

            default:
                var seed = Math.Abs(StringComparer.OrdinalIgnoreCase.GetHashCode(key)) % 997;
                top = MakeFramed(0x525B6B, 0x7A8599, 0x3B82F6, seed);
                left = MakeFramed(0x47505E, 0x697385, 0x2563EB, seed + 1);
                right = left;
                break;
        }

        return RenderIsometricFromFaces(top, left, right, hScale, size);
    }

    /// <summary>
    /// Аутентичный 3D-рендер Маяка: обсидиановое основание (1..15, h=3/16) + светящийся кристалл beacon.png (3..13, y=3..14/16)
    /// + внешний стеклянный куб glass.png (0..16) с лёгкой прозрачностью граней.
    /// </summary>
    private static WriteableBitmap? RenderBeaconBlock(ZipArchive zip, int size)
    {
        var glassTex = LoadJarSquareTexture(zip, "block", "glass.png");
        var obsidianTex = LoadJarSquareTexture(zip, "block", "obsidian.png");
        var coreTex = LoadJarSquareTexture(zip, "block", "beacon.png");
        if (glassTex is null || obsidianTex is null || coreTex is null)
            return null;

        // Add subtle translucent cyan-white glass pane fill so outer cube reads crisply on dark & colored cards
        var tintedGlass = EnhanceGlassTexture(glassTex);

        var ss = size * 2;
        var buf = new uint[ss * ss];
        var cx = ss * 0.50;
        var L = ss * 0.39;
        var dx = L * 0.8660254037844386;
        var dy = L * 0.5;
        var baseTopY = (ss - 2.0 * L) * 0.5;

        // 1. Subtle back glass tint so the hollow cube depth reads clearly
        DrawIsoBox(buf, ss, cx, baseTopY, L, dx, dy,
            0.0, 0.0, 0.0, 1.0, 1.0, 1.0,
            tintedGlass, tintedGlass, tintedGlass,
            shadeTop: 0.90, shadeLeft: 0.72, shadeRight: 0.58, drawOnlyBackTint: true);

        // 2. Obsidian pedestal at bottom [1/16..15/16, 0..3/16, 1/16..15/16]
        DrawIsoBox(buf, ss, cx, baseTopY, L, dx, dy,
            1.0 / 16.0, 0.0, 1.0 / 16.0,
            15.0 / 16.0, 3.0 / 16.0, 15.0 / 16.0,
            obsidianTex, obsidianTex, obsidianTex,
            shadeTop: 1.00, shadeLeft: 0.80, shadeRight: 0.62);

        // 3. Glowing inner beacon core [3/16..13/16, 3/16..14/16, 3/16..13/16]
        DrawIsoBox(buf, ss, cx, baseTopY, L, dx, dy,
            3.0 / 16.0, 3.0 / 16.0, 3.0 / 16.0,
            13.0 / 16.0, 14.0 / 16.0, 13.0 / 16.0,
            coreTex, coreTex, coreTex,
            shadeTop: 1.00, shadeLeft: 0.92, shadeRight: 0.80);

        // 4. Outer glass frame shell [0..1, 0..1, 0..1]
        DrawIsoBox(buf, ss, cx, baseTopY, L, dx, dy,
            0.0, 0.0, 0.0, 1.0, 1.0, 1.0,
            tintedGlass, tintedGlass, tintedGlass,
            shadeTop: 1.00, shadeLeft: 0.86, shadeRight: 0.74);

        var finalPixels = Downsample2x(buf, ss, size);
        return CreateWriteableBitmap(finalPixels, size, size);
    }

    /// <summary>
    /// Аутентичный 3D-рендер Стола зачарований (высота 12/16) с парящей раскрытой книгой (entity/enchanting_table_book.png),
    /// развёрнутой страницами к зрителю.
    /// </summary>
    private static WriteableBitmap? RenderEnchantingTableBlock(ZipArchive zip, int size)
    {
        var topTex = LoadJarSquareTexture(zip, "block", "enchanting_table_top.png");
        var sideTex = LoadJarSquareTexture(zip, "block", "enchanting_table_side.png");
        var bookSheet = LoadJarRawTexture(zip, "entity", "enchanting_table_book.png");
        if (topTex is null || sideTex is null)
            return null;

        var ss = size * 2;
        var buf = new uint[ss * ss];
        var cx = ss * 0.50;
        var L = ss * 0.36;
        var dx = L * 0.8660254037844386;
        var dy = L * 0.5;
        // Shift slightly down so floating book above top face fits dead-center vertically inside icon
        var baseTopY = (ss - 2.0 * L) * 0.5 + L * 0.09;

        // 1. Enchanting table base (height 0..0.75, sampling bottom 75% of side texture)
        DrawIsoBox(buf, ss, cx, baseTopY, L, dx, dy,
            0.0, 0.0, 0.0, 1.0, 0.75, 1.0,
            topTex, sideTex, sideTex,
            shadeTop: 1.00, shadeLeft: 0.80, shadeRight: 0.62,
            sideVStart: 0.25, sideVRatio: 0.75);

        // 2. Floating open enchanting book above the crimson cloth, tilted cleanly toward the viewer
        if (bookSheet is not null)
        {
            var coverTex = CropSubTexture(bookSheet, 0, 1, 6, 9);   // brown leather + gold trim corners
            var leftPageTex = CropSubTexture(bookSheet, 1, 11, 5, 8);  // cream parchment with dark runes
            var rightPageTex = CropSubTexture(bookSheet, 7, 11, 5, 8); // second open page with runes
            var pageEdgeTex = CropSubTexture(bookSheet, 1, 10, 5, 1);  // warm page stack edge
            var spineTex = CropSubTexture(bookSheet, 12, 1, 2, 9);     // leather spine strip

            (double sx, double sy) Proj(double x, double y, double z) =>
                (cx + (x - z) * dx, baseTopY + (x + z) * dy + (1.0 - y) * L);

            // Book frame in world coordinates above center of table (0.5, 0.96, 0.5):
            // Camera looks from (+1, +, +1) -> toward camera is fwd=(+0.707, 0, +0.707), screen-right is rt=(+0.707, 0, -0.707)
            const double invSqrt2 = 0.7071067811865476;
            const double bx = 0.50;
            const double by = 1.04;
            const double bz = 0.50;

            // Spine runs from top-back (v=0) to bottom-front (v=1), tilted 26° toward camera so open pages face viewer
            const double halfH = 0.21;
            const double tiltFwd = 0.16;
            const double tiltY = -0.10;
            const double wingW = 0.29;
            const double wingLift = 0.085;
            const double coverDrop = -0.055;

            // Spine endpoints (top-back and bottom-front)
            var spTop = (x: bx - tiltFwd * invSqrt2, y: by - tiltY, z: bz - tiltFwd * invSqrt2);
            var spBot = (x: bx + tiltFwd * invSqrt2, y: by + tiltY, z: bz + tiltFwd * invSqrt2);

            // Right/Left wing vectors (slightly lifted in a gentle open V)
            var rtVec = (x: wingW * invSqrt2, y: wingLift, z: -wingW * invSqrt2);
            var lfVec = (x: -wingW * invSqrt2, y: wingLift, z: wingW * invSqrt2);

            // Cover vectors slightly wider & lower underneath pages
            var covRt = (x: (wingW + 0.045) * invSqrt2, y: wingLift - 0.015, z: -(wingW + 0.045) * invSqrt2);
            var covLf = (x: -(wingW + 0.045) * invSqrt2, y: wingLift - 0.015, z: (wingW + 0.045) * invSqrt2);
            var covTop = (x: spTop.x - 0.02 * invSqrt2, y: spTop.y + coverDrop, z: spTop.z - 0.02 * invSqrt2);
            var covBot = (x: spBot.x + 0.02 * invSqrt2, y: spBot.y + coverDrop, z: spBot.z + 0.02 * invSqrt2);

            void DrawQuad3D(
                (double x, double y, double z) o,
                (double x, double y, double z) uEnd,
                (double x, double y, double z) vEnd,
                PixelTexture tex,
                double shade)
            {
                var pO = Proj(o.x, o.y, o.z);
                var pU = Proj(uEnd.x, uEnd.y, uEnd.z);
                var pV = Proj(vEnd.x, vEnd.y, vEnd.z);
                RasterizeParallelogram(buf, ss, pO.sx, pO.sy, pU.sx - pO.sx, pU.sy - pO.sy, pV.sx - pO.sx, pV.sy - pO.sy, tex, shade, 1.0);
            }

            // A. Left & Right leather covers (visible golden-cornered rim underneath the open pages)
            var covLfTipTop = (covTop.x + covLf.x, covTop.y + covLf.y, covTop.z + covLf.z);
            var covRtTipTop = (covTop.x + covRt.x, covTop.y + covRt.y, covTop.z + covRt.z);
            DrawQuad3D(covLfTipTop, covTop, (covLfTipTop.Item1 + (covBot.x - covTop.x), covLfTipTop.Item2 + (covBot.y - covTop.y), covLfTipTop.Item3 + (covBot.z - covTop.z)), coverTex, 0.88);
            DrawQuad3D(covTop, covRtTipTop, covBot, coverTex, 0.74);

            // B. Front page-block edge thickness (between cover and top open page surface, visible along front edge)
            var lfTipBot = (spBot.x + lfVec.x, spBot.y + lfVec.y, spBot.z + lfVec.z);
            var rtTipBot = (spBot.x + rtVec.x, spBot.y + rtVec.y, spBot.z + rtVec.z);
            var lfEdgeBot = (lfTipBot.Item1, lfTipBot.Item2 + coverDrop + 0.015, lfTipBot.Item3);
            var rtEdgeBot = (rtTipBot.Item1, rtTipBot.Item2 + coverDrop + 0.015, rtTipBot.Item3);
            var spEdgeBot = (spBot.x, spBot.y + coverDrop + 0.015, spBot.z);
            DrawQuad3D(lfTipBot, spBot, lfEdgeBot, pageEdgeTex, 0.78);
            DrawQuad3D(spBot, rtTipBot, spEdgeBot, pageEdgeTex, 0.68);

            // C. Open Left & Right parchment pages facing the viewer!
            var lfTipTop = (spTop.x + lfVec.x, spTop.y + lfVec.y, spTop.z + lfVec.z);
            var rtTipTop = (spTop.x + rtVec.x, spTop.y + rtVec.y, spTop.z + rtVec.z);
            DrawQuad3D(lfTipTop, spTop, lfTipBot, leftPageTex, 0.98);
            DrawQuad3D(spTop, rtTipTop, spBot, rightPageTex, 0.88);

            // D. Subtle center spine crease line so both open pages separate crisply
            var creaseOff = 0.016 * invSqrt2;
            var crO = (spTop.x - creaseOff, spTop.y - 0.005, spTop.z + creaseOff);
            var crU = (spTop.x + creaseOff, spTop.y - 0.005, spTop.z - creaseOff);
            var crV = (spBot.x - creaseOff, spBot.y - 0.005, spBot.z + creaseOff);
            DrawQuad3D(crO, crU, crV, spineTex, 0.55);
            _ = halfH;
            _ = rtEdgeBot;
        }

        var finalPixels = Downsample2x(buf, ss, size);
        return CreateWriteableBitmap(finalPixels, size, size);
    }

    private static void DrawIsoBox(
        uint[] buf,
        int ss,
        double cx,
        double baseTopY,
        double L,
        double dx,
        double dy,
        double x0, double y0, double z0,
        double x1, double y1, double z1,
        PixelTexture topTex,
        PixelTexture leftTex,
        PixelTexture rightTex,
        double shadeTop,
        double shadeLeft,
        double shadeRight,
        double sideVStart = 0.0,
        double sideVRatio = 1.0,
        bool drawOnlyBackTint = false)
    {
        (double sx, double sy) Proj(double x, double y, double z) =>
            (cx + (x - z) * dx, baseTopY + (x + z) * dy + (1.0 - y) * L);

        var t00 = Proj(x0, y1, z0); // top-back
        var t10 = Proj(x1, y1, z0); // top-right
        var t11 = Proj(x1, y1, z1); // top-front
        var t01 = Proj(x0, y1, z1); // top-left

        var b01 = Proj(x0, y0, z1); // bottom-left
        var b11 = Proj(x1, y0, z1); // bottom-front

        if (drawOnlyBackTint)
        {
            var b00 = Proj(x0, y0, z0);
            var b10 = Proj(x1, y0, z0);
            var subtlePane = new PixelTexture(1, 1, [0x22C8E8F4u]);
            // Back-left & back-right interior glass depth tint
            RasterizeParallelogram(buf, ss, t00.sx, t00.sy, t01.sx - t00.sx, t01.sy - t00.sy, b00.sx - t00.sx, b00.sy - t00.sy, subtlePane, shadeLeft, 1.0);
            RasterizeParallelogram(buf, ss, t00.sx, t00.sy, t10.sx - t00.sx, t10.sy - t00.sy, b00.sx - t00.sx, b00.sy - t00.sy, subtlePane, shadeRight, 1.0);
            RasterizeParallelogram(buf, ss, b00.sx, b00.sy, b10.sx - b00.sx, b10.sy - b00.sy, b01.sx - b00.sx, b01.sy - b00.sy, subtlePane, shadeTop, 1.0);
            return;
        }

        // Top face (y = y1)
        RasterizeParallelogram(buf, ss, t00.sx, t00.sy, t10.sx - t00.sx, t10.sy - t00.sy, t01.sx - t00.sx, t01.sy - t00.sy, topTex, shadeTop, 1.0);
        // Front-left face (z = z1)
        RasterizeParallelogram(buf, ss, t01.sx, t01.sy, t11.sx - t01.sx, t11.sy - t01.sy, b01.sx - t01.sx, b01.sy - t01.sy, leftTex, shadeLeft, sideVRatio, sideVStart);
        // Front-right face (x = x1)
        RasterizeParallelogram(buf, ss, t11.sx, t11.sy, t10.sx - t11.sx, t10.sy - t11.sy, b11.sx - t11.sx, b11.sy - t11.sy, rightTex, shadeRight, sideVRatio, sideVStart);
    }

    private static PixelTexture EnhanceGlassTexture(PixelTexture glass)
    {
        var outPx = new uint[glass.Pixels.Length];
        for (var i = 0; i < glass.Pixels.Length; i++)
        {
            var c = glass.Pixels[i];
            var a = (c >> 24) & 0xFF;
            if (a == 0)
            {
                // Very subtle translucent cyan-white glass sheen across interior pane
                outPx[i] = 0x1CDCF4FFu;
            }
            else
            {
                // Keep crisp glass border frame slightly translucent so core & obsidian stay vivid
                var na = (uint)Math.Clamp((int)(a * 0.84), 0, 255);
                outPx[i] = (na << 24) | (c & 0x00FFFFFFu);
            }
        }
        return new PixelTexture(glass.Width, glass.Height, outPx);
    }

    private static PixelTexture CropSubTexture(PixelTexture src, int rx, int ry, int rw, int rh)
    {
        var outPx = new uint[rw * rh];
        for (var y = 0; y < rh; y++)
        {
            var sy = Math.Clamp(ry + y, 0, src.Height - 1);
            for (var x = 0; x < rw; x++)
            {
                var sx = Math.Clamp(rx + x, 0, src.Width - 1);
                outPx[y * rw + x] = src.Pixels[sy * src.Width + sx];
            }
        }
        return new PixelTexture(rw, rh, outPx);
    }

    private static PixelTexture? LoadJarRawTexture(ZipArchive zip, string folder, string fileName) =>
        LoadJarTextureInternal(zip, folder, fileName, cropToSquare: false);

    private static PixelTexture? LoadJarSquareTexture(ZipArchive zip, string folder, string fileName) =>
        LoadJarTextureInternal(zip, folder, fileName, cropToSquare: true);

    private static PixelTexture? LoadJarTextureInternal(ZipArchive zip, string folder, string fileName, bool cropToSquare)
    {
        var entry = zip.GetEntry($"assets/minecraft/textures/{folder}/{fileName}");
        if (entry is null) return null;

        try
        {
            using var stream = entry.Open();
            using var ms = new MemoryStream();
            stream.CopyTo(ms);
            ms.Position = 0;

            using var bmp = new Bitmap(ms);
            var w = bmp.PixelSize.Width;
            var h = bmp.PixelSize.Height;
            if (w <= 0 || h <= 0) return null;

            // Animated Minecraft strips (magma, command_block, sea_lantern) are W x (W*N): crop top W x W frame!
            var cropH = cropToSquare && h > w ? w : h;

            // Draw into RenderTargetBitmap so Skia converts ANY PNG color type (Gray8, GrayAlpha, Indexed8, RGB24, RGBA32)
            // cleanly into 32-bit Bgra8888 Premul, then unpremultiply back to exact RGBA pixels!
            using var rtb = new RenderTargetBitmap(new PixelSize(w, cropH), new Vector(96, 96));
            using (var ctx = rtb.CreateDrawingContext())
            {
                ctx.DrawImage(bmp, new Rect(0, 0, w, cropH), new Rect(0, 0, w, cropH));
            }

            using var wb = new WriteableBitmap(new PixelSize(w, cropH), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul);
            using (var fb = wb.Lock())
            {
                rtb.CopyPixels(new PixelRect(0, 0, w, cropH), fb.Address, fb.RowBytes * cropH, fb.RowBytes);
            }

            var pixels = new uint[w * cropH];
            using (var fb = wb.Lock())
            {
                var row = new int[w];
                for (var y = 0; y < cropH; y++)
                {
                    System.Runtime.InteropServices.Marshal.Copy(IntPtr.Add(fb.Address, y * fb.RowBytes), row, 0, w);
                    for (var x = 0; x < w; x++)
                    {
                        var px = unchecked((uint)row[x]);
                        var a = (px >> 24) & 0xFF;
                        if (a == 0)
                        {
                            pixels[y * w + x] = 0;
                        }
                        else if (a == 255)
                        {
                            pixels[y * w + x] = px;
                        }
                        else
                        {
                            var r = Math.Min(255u, (((px >> 16) & 0xFF) * 255u + (a >> 1)) / a);
                            var g = Math.Min(255u, (((px >> 8) & 0xFF) * 255u + (a >> 1)) / a);
                            var b = Math.Min(255u, ((px & 0xFF) * 255u + (a >> 1)) / a);
                            pixels[y * w + x] = (a << 24) | (r << 16) | (g << 8) | b;
                        }
                    }
                }
            }

            return new PixelTexture(w, cropH, pixels);
        }
        catch
        {
            return null;
        }
    }

    private static WriteableBitmap? RenderPixelItem(ZipArchive zip, McIconDefinition def, int size)
    {
        var tex = LoadJarSquareTexture(zip, "item", def.TopOrItemTexture);
        if (tex is null)
            return null;

        return RenderPixelItemFromTexture(tex, size);
    }

    /// <summary>
    /// Оригинальный процедурный 16×16 пиксель-арт рендер всех 24 предметов (включая Булаву),
    /// чтобы иконки предметов отображались чётко и узнаваемо даже до первого скачивания Minecraft 1.21+ client.jar.
    /// </summary>
    public static WriteableBitmap RenderProceduralPixelItem(string id, int size = 160)
    {
        var key = string.IsNullOrWhiteSpace(id) ? "mace" : id.ToLowerInvariant();
        var (grid, palette) = GetProceduralItemSprite(key);
        var pixels = new uint[16 * 16];
        for (var y = 0; y < 16; y++)
        {
            var row = grid[y];
            for (var x = 0; x < 16; x++)
            {
                var ch = x < row.Length ? row[x] : '.';
                if (ch != '.' && palette.TryGetValue(ch, out var hex))
                    pixels[y * 16 + x] = 0xFF000000u | (hex & 0x00FFFFFFu);
            }
        }

        return RenderPixelItemFromTexture(new PixelTexture(16, 16, pixels), size);
    }

    private static (string[] Grid, Dictionary<char, uint> Palette) GetProceduralItemSprite(string key)
    {
        static Dictionary<char, uint> Pal(params (char k, uint v)[] pairs)
        {
            var d = new Dictionary<char, uint>(pairs.Length);
            foreach (var (k, v) in pairs) d[k] = v;
            return d;
        }

        return key switch
        {
            // Heavy Core head (top-right) + diagonal Breeze Rod handle (bottom-left)
            "mace" => ([
                "................",
                ".......dddddd...",
                "......dMMMMMMd..",
                ".....dMMLLLLMMd.",
                ".....dMLcCCcLMd.",
                ".....dMLCwwCLMd.",
                ".....dMLcCCcLMd.",
                ".....dMMLLLLMMd.",
                "......dMMMMMMd..",
                ".....bBrdddd....",
                "....bBBr........",
                "...bBBr.........",
                "..bBBr..........",
                ".bBBr...........",
                ".bbr............",
                "................"
            ], Pal(('d', 0x262B36), ('M', 0x4E5666), ('L', 0x7A8499), ('c', 0x3898B8), ('C', 0x5EEAD4), ('w', 0xCFFAFE), ('b', 0x6E85B2), ('B', 0xB8CCF0), ('r', 0x4C5C7D))),

            "sword" or "netherite_sword" => ([
                "................",
                "............dd..",
                "...........dLLd.",
                "..........dLMd..",
                ".........dLMd...",
                "........dLMd....",
                ".......dLMd.....",
                "......dLMd......",
                "...dd.dMd.......",
                "....dGgd........",
                "....dGgd........",
                "...dHhd.........",
                "..dHhd..........",
                ".dHhd...........",
                ".ddd............",
                "................"
            ], key == "netherite_sword"
                ? Pal(('d', 0x1E1B20), ('L', 0x756E78), ('M', 0x4D4750), ('G', 0x3B353D), ('g', 0x29252B), ('H', 0x6B4A2D), ('h', 0x4A311C))
                : Pal(('d', 0x164E54), ('L', 0x6EF5EC), ('M', 0x2BC4BC), ('G', 0x267C7A), ('g', 0x185759), ('H', 0x8F6238), ('h', 0x5C3D20))),

            "pickaxe" or "netherite_pickaxe" => ([
                "................",
                ".....dddddd.....",
                "...ddLLLLMMdd...",
                "..dLLMMMMMMMLd..",
                "..dMMddddddMMd..",
                ".........dHhd...",
                "........dHhd....",
                ".......dHhd.....",
                "......dHhd......",
                ".....dHhd.......",
                "....dHhd........",
                "...dHhd.........",
                "..dHhd..........",
                ".dHhd...........",
                ".ddd............",
                "................"
            ], key == "netherite_pickaxe"
                ? Pal(('d', 0x1E1B20), ('L', 0x756E78), ('M', 0x4D4750), ('H', 0x6B4A2D), ('h', 0x4A311C))
                : Pal(('d', 0x164E54), ('L', 0x6EF5EC), ('M', 0x2BC4BC), ('H', 0x8F6238), ('h', 0x5C3D20))),

            "trident" => ([
                "................",
                "..........d.d.d.",
                "..........L.L.L.",
                ".........dLdLdLd",
                ".........dMMMMMd",
                "..........dMMMd.",
                ".........dMMd...",
                "........dMMd....",
                ".......dMMd.....",
                "......dMMd......",
                ".....dMMd.......",
                "....dMMd........",
                "...dMMd.........",
                "..dMMd..........",
                ".ddd............",
                "................"
            ], Pal(('d', 0x184F4B), ('L', 0x8BF5E6), ('M', 0x39B5A8))),

            "elytra" => ([
                "................",
                "....dd....dd....",
                "...dLLd..dLLd...",
                "..dLMMd..dMMLd..",
                "..dMMMd..dMMMd..",
                ".dMMMMd..dMMMMd.",
                ".dMMmMd..dMmMMd.",
                ".dMMmMd..dMmMMd.",
                ".dMMmmddddmmMMd.",
                "..dMMmddddmMMd..",
                "..dMMd....dMMd..",
                "...dMd....dMd...",
                "...ddd....ddd...",
                "................",
                "................",
                "................"
            ], Pal(('d', 0x2F333D), ('L', 0xB8C0D0), ('M', 0x8C94A6), ('m', 0x636A7A))),

            "totem" => ([
                "................",
                ".....dddddd.....",
                "....dYYYYYYd....",
                "....dYgYYgYd....",
                "....dYYYYYYd....",
                "..dddYyyyyYddd..",
                ".dYYYyyyyyyYYYd.",
                ".dYYdYyyyyYdYYd.",
                "..dddYyyyyYddd..",
                "....dYyyyyYd....",
                "....dYyyyyYd....",
                ".....dYyyYd.....",
                ".....dYddYd.....",
                ".....dYddYd.....",
                ".....dd..dd.....",
                "................"
            ], Pal(('d', 0x6E490E), ('Y', 0xF5C842), ('y', 0xD99B1E), ('g', 0x22C55E))),

            "ender_pearl" or "ender_eye" => ([
                "................",
                "................",
                ".....dddddd.....",
                "...ddMMMMMMdd...",
                "..dMMLLLLMMMMd..",
                "..dMLwLLMMMMMd..",
                ".dMMLLMMccMMMMd.",
                ".dMMMMMccccMMMd.",
                ".dMMMMMccccMMMd.",
                ".dMMMMMMccMMMMd.",
                "..dMMMMMMMMMMd..",
                "..dMMmmmmMMMMd..",
                "...ddmmmmmmdd...",
                ".....dddddd.....",
                "................",
                "................"
            ], key == "ender_eye"
                ? Pal(('d', 0x0B2B26), ('M', 0x1F8A70), ('L', 0x6EE7B7), ('w', 0xECFDF5), ('c', 0x0D1B1E), ('m', 0x125447))
                : Pal(('d', 0x0A262A), ('M', 0x136F78), ('L', 0x38BDF8), ('w', 0xE0F2FE), ('c', 0x0B3D47), ('m', 0x0D4E59))),

            "nether_star" => ([
                "................",
                ".......dd.......",
                "......dwwd......",
                "......dwwd......",
                ".....dLwwLd.....",
                "....dLLwwLLd....",
                ".dddLwwwwwwLddd.",
                "dwwwwwwwwwwwwwwd",
                "dwwwwwwwwwwwwwwd",
                ".dddLwwwwwwLddd.",
                "....dLLwwLLd....",
                ".....dLwwLd.....",
                "......dwwd......",
                "......dwwd......",
                ".......dd.......",
                "................"
            ], Pal(('d', 0x8B95B0), ('L', 0xD8E4FF), ('w', 0xFFFFFF))),

            "heart_of_the_sea" => ([
                "................",
                "................",
                ".....dddddd.....",
                "...ddLLLLLLdd...",
                "..dLLccccccLLd..",
                "..dLcCCCCCCcLd..",
                ".dLLcCCwwCCcLLd.",
                ".dLLcCCwwCCcLLd.",
                ".dLLcCCCCCCcLLd.",
                "..dLLccccccLLd..",
                "..dLLLccccLLLd..",
                "...ddLLLLLLdd...",
                ".....dddddd.....",
                "................",
                "................",
                "................"
            ], Pal(('d', 0x164E63), ('L', 0xBAE6FD), ('c', 0x0284C7), ('C', 0x38BDF8), ('w', 0xF0F9FF))),

            "diamond_gem" => ([
                "................",
                "................",
                ".....dddddd.....",
                "...ddLLLLLLdd...",
                "..dLLwwLLLLMMd..",
                ".dLLwLLLLMMMMMd.",
                ".dLLLLMMMMMMMMd.",
                ".dLLLMMMMMMMMMd.",
                "..dMMMMMMMMMMd..",
                "...dMMMMMMMMd...",
                "....dMMMMMMd....",
                ".....dMMMMd.....",
                "......dMMd......",
                ".......dd.......",
                "................",
                "................"
            ], Pal(('d', 0x115E59), ('w', 0xE6FFFA), ('L', 0x67E8F9), ('M', 0x06B6D4))),

            "emerald_gem" => ([
                "................",
                ".....dddddd.....",
                "....dLLLLLLd....",
                "...dLLwwLLMMd...",
                "..dLLwLLLMMMMd..",
                "..dLLLLMMMMMMd..",
                "..dLLLMMMMMMMd..",
                "..dLLMMMMMMMMd..",
                "..dMMMMMMMMMMd..",
                "..dMMMMmmmmMMd..",
                "...dMMmmmmMMd...",
                "....dmmmmmmdd...",
                ".....dddddd.....",
                "................",
                "................",
                "................"
            ], Pal(('d', 0x064E3B), ('w', 0xECFDF5), ('L', 0x6EE7B7), ('M', 0x10B981), ('m', 0x047857))),

            "amethyst_shard" or "echo_shard" => ([
                "................",
                ".........dd.....",
                "........dLLd....",
                ".......dLwLd....",
                "......dLLLMd....",
                ".....dLLMMMd....",
                "....dLLMMMMd....",
                "...dLLMMMMd.....",
                "...dLMMMMd......",
                "..dLMMMMd.......",
                "..dMMMMd........",
                "..dMMmd.........",
                "..dmmdd.........",
                "...ddd..........",
                "................",
                "................"
            ], key == "echo_shard"
                ? Pal(('d', 0x082026), ('w', 0x99F6E4), ('L', 0x2DD4BF), ('M', 0x0F766E), ('m', 0x115E59))
                : Pal(('d', 0x3B0764), ('w', 0xF3E8FF), ('L', 0xD8B4FE), ('M', 0x9333EA), ('m', 0x6B21A8))),

            "golden_apple" => ([
                "................",
                "........dd......",
                ".......dHd......",
                "......dHd.......",
                "....dddHddd.....",
                "...dYYYYYYYd....",
                "..dYYwYYYYYYd...",
                "..dYwwYYYYYYd...",
                "..dYYYYYYYYyd...",
                "..dYYYYYYYyyyd..",
                "..dYYYYYYyyyyd..",
                "...dYYYYyyyyd...",
                "....dYYyyyyd....",
                ".....dd..dd.....",
                "................",
                "................"
            ], Pal(('d', 0x713F12), ('H', 0x6B4A2D), ('w', 0xFEF9C3), ('Y', 0xFACC15), ('y', 0xCA8A04))),

            "enchanted_book" => ([
                "................",
                "......ddddddd...",
                ".....dPPPPPPPd..",
                "....dPppPPPpPPd.",
                "...dPppPPPPppPd.",
                "..dPppPPPPppPPd.",
                ".dPppPPPPppPPPd.",
                ".dPpppppPppPPd..",
                ".dPPPrrrrPPPd...",
                "..dPPrrwwPPd....",
                "...dPPwwwwd.....",
                "....dPwwwd......",
                ".....dwwd.......",
                "......dd........",
                "................",
                "................"
            ], Pal(('d', 0x2E1065), ('P', 0x7C3AED), ('p', 0xC4B5FD), ('r', 0xE11D48), ('w', 0xFEF3C7))),

            "compass" or "clock" => ([
                "................",
                "................",
                ".....dddddd.....",
                "...ddBBBBBBdd...",
                "..dBBccccccBBd..",
                "..dBccccccccBd..",
                ".dBBcccrrcccBBd.",
                ".dBBcccrrcccBBd.",
                ".dBBcccwwcccBBd.",
                ".dBBcccwwcccBBd.",
                "..dBccccccccBd..",
                "..dBBccccccBBd..",
                "...ddBBBBBBdd...",
                ".....dddddd.....",
                "................",
                "................"
            ], key == "clock"
                ? Pal(('d', 0x713F12), ('B', 0xFACC15), ('c', 0x1D4ED8), ('r', 0xFDE047), ('w', 0x1E293B))
                : Pal(('d', 0x27272A), ('B', 0x94A3B8), ('c', 0x334155), ('r', 0xEF4444), ('w', 0xE2E8F0))),

            "lantern" or "soul_lantern" => ([
                "................",
                "......dddd......",
                "......d..d......",
                ".....dddddd.....",
                "....dMMMMMMd....",
                "...dMMMMMMMMd...",
                "...dMccccccMd...",
                "...dMcCCCCcMd...",
                "...dMcCwwCcMd...",
                "...dMcCwwCcMd...",
                "...dMcCCCCcMd...",
                "...dMccccccMd...",
                "...dMMMMMMMMd...",
                "....dddddddd....",
                "................",
                "................"
            ], key == "soul_lantern"
                ? Pal(('d', 0x1E293B), ('M', 0x475569), ('c', 0x0284C7), ('C', 0x38BDF8), ('w', 0xE0F2FE))
                : Pal(('d', 0x1E293B), ('M', 0x475569), ('c', 0xD97706), ('C', 0xFBBF24), ('w', 0xFEF3C7))),

            "campfire" => ([
                "................",
                ".......f........",
                "......fFf.......",
                ".....fFFwf......",
                ".....fFwwf......",
                "....fFFwwwf.....",
                "....fFwwwwf.....",
                ".....fFwwf......",
                "..dddddddddddd..",
                ".dHHhHHHHHHhHHd.",
                "..dHHHHHHHHHHd..",
                ".dHHhHHHHHHhHHd.",
                "..dddddddddddd..",
                "................",
                "................",
                "................"
            ], Pal(('d', 0x3B2314), ('H', 0x784B2A), ('h', 0x5C381E), ('f', 0xEA580C), ('F', 0xF59E0B), ('w', 0xFEF08A))),

            "music_disc" => ([
                "................",
                "................",
                "................",
                "....dddddddd....",
                "..ddMMMMMMMMdd..",
                ".dMMmmMMMMmmMMd.",
                ".dMmMMGGGGMMmMd.",
                ".dMMMGg..gGMMMd.",
                ".dMMMGg..gGMMMd.",
                ".dMmMMGGGGMMmMd.",
                ".dMMmmMMMMmmMMd.",
                "..ddMMMMMMMMdd..",
                "....dddddddd....",
                "................",
                "................",
                "................"
            ], Pal(('d', 0x0F172A), ('M', 0x1E293B), ('m', 0x334155), ('G', 0xF59E0B), ('g', 0xB45309))),

            _ => ([
                "................",
                "................",
                ".....dddddd.....",
                "...ddLLLLLLdd...",
                "..dLLMMMMMMLLd..",
                "..dLMMMMMMMMMd..",
                ".dLMMMMwwMMMMMd.",
                ".dLMMMMwwMMMMMd.",
                ".dLMMMMMMMMMMMd.",
                "..dMMMMMMMMMMd..",
                "..dMMmmmmMMMMd..",
                "...ddmmmmmmdd...",
                ".....dddddd.....",
                "................",
                "................",
                "................"
            ], Pal(('d', 0x1E3A8A), ('L', 0x93C5FD), ('M', 0x2563EB), ('m', 0x1D4ED8), ('w', 0xEFF6FF)))
        };
    }

    private static WriteableBitmap RenderPixelItemFromTexture(PixelTexture tex, int size)
    {

        // Compute largest integer pixel multiplier that fits with clean ~13% padding around the 16x16 item
        var targetInner = (int)(size * 0.74);
        var scale = Math.Max(1, targetInner / tex.Width);
        var drawW = tex.Width * scale;
        var drawH = tex.Height * scale;
        var offX = (size - drawW) / 2;
        var offY = (size - drawH) / 2;

        var buf = new uint[size * size];

        // 1. Subtle crisp pixel drop-shadow (offset +scale/2 right & down, 28% black) for authentic Minecraft inventory pop
        var shOff = Math.Max(2, scale / 2);
        for (var ty = 0; ty < tex.Height; ty++)
        {
            for (var tx = 0; tx < tex.Width; tx++)
            {
                var c = tex.Pixels[ty * tex.Width + tx];
                var a = (c >> 24) & 0xFF;
                if (a < 20) continue;

                var sa = (uint)(a * 0.28);
                var shadowPixel = sa << 24; // premultiplied black

                for (var py = 0; py < scale; py++)
                {
                    var dy = offY + ty * scale + py + shOff;
                    if ((uint)dy >= (uint)size) continue;
                    for (var px = 0; px < scale; px++)
                    {
                        var dx = offX + tx * scale + px + shOff;
                        if ((uint)dx >= (uint)size) continue;
                        buf[dy * size + dx] = BlendOverPremul(buf[dy * size + dx], shadowPixel);
                    }
                }
            }
        }

        // 2. Crisp nearest-neighbor 16x16 item sprite on top
        for (var ty = 0; ty < tex.Height; ty++)
        {
            for (var tx = 0; tx < tex.Width; tx++)
            {
                var c = tex.Pixels[ty * tex.Width + tx];
                var a = (c >> 24) & 0xFF;
                if (a == 0) continue;

                var premul = ToPremul(c);
                for (var py = 0; py < scale; py++)
                {
                    var dy = offY + ty * scale + py;
                    if ((uint)dy >= (uint)size) continue;
                    for (var px = 0; px < scale; px++)
                    {
                        var dx = offX + tx * scale + px;
                        if ((uint)dx >= (uint)size) continue;
                        buf[dy * size + dx] = BlendOverPremul(buf[dy * size + dx], premul);
                    }
                }
            }
        }

        return CreateWriteableBitmap(buf, size, size);
    }

    private static void RasterizeParallelogram(
        uint[] dst,
        int size,
        double ox, double oy,
        double ux, double uy,
        double vx, double vy,
        PixelTexture tex,
        double shade,
        double vTexRatio,
        double? vStartOverride = null)
    {
        var det = ux * vy - uy * vx;
        if (Math.Abs(det) < 1e-6) return;

        var minX = Math.Max(0, (int)Math.Floor(Math.Min(Math.Min(ox, ox + ux), Math.Min(ox + vx, ox + ux + vx))) - 1);
        var maxX = Math.Min(size - 1, (int)Math.Ceiling(Math.Max(Math.Max(ox, ox + ux), Math.Max(ox + vx, ox + ux + vx))) + 1);
        var minY = Math.Max(0, (int)Math.Floor(Math.Min(Math.Min(oy, oy + uy), Math.Min(oy + vy, oy + uy + vy))) - 1);
        var maxY = Math.Min(size - 1, (int)Math.Ceiling(Math.Max(Math.Max(oy, oy + uy), Math.Max(oy + vy, oy + uy + vy))) + 1);

        var invDet = 1.0 / det;
        var texW = tex.Width;
        var texH = tex.Height;

        // For partial-height blocks (like enchanting table 0.75), sample bottom 75% of side texture just like Minecraft!
        var vStart = vStartOverride ?? (1.0 - vTexRatio);

        for (var y = minY; y <= maxY; y++)
        {
            var py = y + 0.5 - oy;
            for (var x = minX; x <= maxX; x++)
            {
                var px = x + 0.5 - ox;
                var u = (px * vy - py * vx) * invDet;
                var v = (ux * py - uy * px) * invDet;

                if (u < 0.0 || u >= 1.0 || v < 0.0 || v >= 1.0)
                    continue;

                var tx = Math.Clamp((int)(u * texW), 0, texW - 1);
                var ty = Math.Clamp((int)((vStart + v * vTexRatio) * texH), 0, texH - 1);
                var raw = tex.Pixels[ty * texW + tx];
                var a = (raw >> 24) & 0xFF;
                if (a == 0) continue;

                var r = (uint)Math.Clamp((int)(((raw >> 16) & 0xFF) * shade), 0, 255);
                var g = (uint)Math.Clamp((int)(((raw >> 8) & 0xFF) * shade), 0, 255);
                var b = (uint)Math.Clamp((int)((raw & 0xFF) * shade), 0, 255);

                var shaded = (a << 24) | (r << 16) | (g << 8) | b;
                var premul = ToPremul(shaded);
                dst[y * size + x] = BlendOverPremul(dst[y * size + x], premul);
            }
        }
    }

        // Legacy duplicate LoadJarSquareTexture removed — unified in LoadJarTextureInternal above

    private static PixelTexture ApplyTint(PixelTexture src, uint tintRgb)
    {
        var tr = (tintRgb >> 16) & 0xFF;
        var tg = (tintRgb >> 8) & 0xFF;
        var tb = tintRgb & 0xFF;

        var outPx = new uint[src.Pixels.Length];
        for (var i = 0; i < src.Pixels.Length; i++)
        {
            var c = src.Pixels[i];
            var a = (c >> 24) & 0xFF;
            var r = (((c >> 16) & 0xFF) * tr) / 255u;
            var g = (((c >> 8) & 0xFF) * tg) / 255u;
            var b = ((c & 0xFF) * tb) / 255u;
            outPx[i] = (a << 24) | (r << 16) | (g << 8) | b;
        }

        return new PixelTexture(src.Width, src.Height, outPx);
    }

    private static PixelTexture CompositeOverlay(PixelTexture baseTex, PixelTexture overlay)
    {
        if (baseTex.Width != overlay.Width || baseTex.Height != overlay.Height)
            return baseTex;

        var outPx = new uint[baseTex.Pixels.Length];
        for (var i = 0; i < outPx.Length; i++)
        {
            var bg = baseTex.Pixels[i];
            var fg = overlay.Pixels[i];
            var fa = (fg >> 24) & 0xFF;
            if (fa == 0) { outPx[i] = bg; continue; }
            if (fa == 255) { outPx[i] = fg; continue; }

            var inv = 255u - fa;
            var r = (((fg >> 16) & 0xFF) * fa + ((bg >> 16) & 0xFF) * inv) / 255u;
            var g = (((fg >> 8) & 0xFF) * fa + ((bg >> 8) & 0xFF) * inv) / 255u;
            var b = ((fg & 0xFF) * fa + (bg & 0xFF) * inv) / 255u;
            var a = Math.Min(255u, fa + ((bg >> 24) & 0xFF) * inv / 255u);
            outPx[i] = (a << 24) | (r << 16) | (g << 8) | b;
        }

        return new PixelTexture(baseTex.Width, baseTex.Height, outPx);
    }

    private static uint[] Downsample2x(uint[] src, int srcSize, int dstSize)
    {
        var dst = new uint[dstSize * dstSize];
        for (var y = 0; y < dstSize; y++)
        {
            var sy = y * 2;
            for (var x = 0; x < dstSize; x++)
            {
                var sx = x * 2;
                var c0 = src[sy * srcSize + sx];
                var c1 = src[sy * srcSize + sx + 1];
                var c2 = src[(sy + 1) * srcSize + sx];
                var c3 = src[(sy + 1) * srcSize + sx + 1];

                var a = (((c0 >> 24) & 0xFF) + ((c1 >> 24) & 0xFF) + ((c2 >> 24) & 0xFF) + ((c3 >> 24) & 0xFF) + 2) >> 2;
                var r = (((c0 >> 16) & 0xFF) + ((c1 >> 16) & 0xFF) + ((c2 >> 16) & 0xFF) + ((c3 >> 16) & 0xFF) + 2) >> 2;
                var g = (((c0 >> 8) & 0xFF) + ((c1 >> 8) & 0xFF) + ((c2 >> 8) & 0xFF) + ((c3 >> 8) & 0xFF) + 2) >> 2;
                var b = ((c0 & 0xFF) + (c1 & 0xFF) + (c2 & 0xFF) + (c3 & 0xFF) + 2) >> 2;
                dst[y * dstSize + x] = (a << 24) | (r << 16) | (g << 8) | b;
            }
        }
        return dst;
    }

    private static uint ToPremul(uint bgra)
    {
        var a = (bgra >> 24) & 0xFF;
        if (a == 255) return bgra;
        if (a == 0) return 0;
        var r = (((bgra >> 16) & 0xFF) * a + 127) / 255u;
        var g = (((bgra >> 8) & 0xFF) * a + 127) / 255u;
        var b = ((bgra & 0xFF) * a + 127) / 255u;
        return (a << 24) | (r << 16) | (g << 8) | b;
    }

    private static uint BlendOverPremul(uint dst, uint src)
    {
        var sa = (src >> 24) & 0xFF;
        if (sa == 0) return dst;
        if (sa == 255) return src;
        var inv = 255u - sa;
        var a = Math.Min(255u, sa + (((dst >> 24) & 0xFF) * inv + 127) / 255u);
        var r = Math.Min(255u, ((src >> 16) & 0xFF) + (((dst >> 16) & 0xFF) * inv + 127) / 255u);
        var g = Math.Min(255u, ((src >> 8) & 0xFF) + (((dst >> 8) & 0xFF) * inv + 127) / 255u);
        var b = Math.Min(255u, (src & 0xFF) + ((dst & 0xFF) * inv + 127) / 255u);
        return (a << 24) | (r << 16) | (g << 8) | b;
    }

    private static WriteableBitmap CreateWriteableBitmap(uint[] premulBgra, int w, int h)
    {
        var wb = new WriteableBitmap(new PixelSize(w, h), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul);
        using var fb = wb.Lock();
        var row = new int[w];
        for (var y = 0; y < h; y++)
        {
            for (var x = 0; x < w; x++)
                row[x] = unchecked((int)premulBgra[y * w + x]);
            System.Runtime.InteropServices.Marshal.Copy(row, 0, IntPtr.Add(fb.Address, y * fb.RowBytes), w);
        }
        return wb;
    }
}
