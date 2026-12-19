using Avalonia.Media;
using Wyden.Core.Models;

namespace Wyden.UI.Rendering;

/// <summary>
/// Фасад совместимости поверх IsometricVoxelIconEngine — все иконки сборок теперь 3D изометрические
/// воксельные объекты с настраиваемым фоном (в стиле Modrinth) или пользовательские PNG/JPG.
/// </summary>
public static class InstanceIconLibrary
{
    public static IReadOnlyList<IconBackgroundOption> Backgrounds => IsometricVoxelIconEngine.Backgrounds;
    public static IReadOnlyList<VoxelModelOption> Models => IsometricVoxelIconEngine.Models;

    public static string GetDefaultKeyForLoader(ModLoaderType loader) =>
        IsometricVoxelIconEngine.GetDefaultKeyForLoader(loader);

    public static string GenerateRandomVoxelKey() =>
        IsometricVoxelIconEngine.GenerateRandomVoxelKey();

    public static IImage ResolveIcon(string? iconPath, ModLoaderType fallbackLoader) =>
        IsometricVoxelIconEngine.ResolveIcon(iconPath, fallbackLoader);

    public static void InvalidateCustomCache(string? path) =>
        IsometricVoxelIconEngine.InvalidateCustomCache(path);
}
