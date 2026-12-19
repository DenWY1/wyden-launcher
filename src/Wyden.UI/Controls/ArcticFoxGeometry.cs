using System;
using Avalonia;
using Avalonia.Media;

namespace Wyden.UI.Controls;

internal enum FoxTone : byte
{
    White = 1,
    OffWhite = 2,
    LightGray = 3,
    Steel = 4,
    DarkInk = 5,
    Accent = 6,
    IceCyan = 7,
}

internal readonly record struct FoxFacet(FoxTone Tone, StreamGeometry Geometry, bool IsEye = false);

internal readonly record struct FoxHatPlacement(double AnchorX, double AnchorY, double Scale, double RotationDeg, bool FlipX);

internal static class ArcticFoxGeometry
{
    public const double LogicalWidth = 100.0;
    public const double LogicalHeight = 96.0;
    public const double DividerY = 75.0;

    public static readonly FoxFacet[] Curled =
    [
        Facet(FoxTone.OffWhite, [81.4f, 50.2f, 80f, 57.4f, 76.7f, 62.1f, 77.6f, 67.4f, 75.7f, 67.4f, 76.7f, 69f, 73.8f, 69.8f, 76.2f, 72.1f, 76f, 73.8f, 74f, 74.8f, 70.7f, 74.8f, 70.7f, 73.8f, 70.5f, 74.5f, 56.2f, 74.8f, 56.2f, 73.8f, 54.8f, 73.8f, 57.1f, 76.7f, 58.3f, 84.3f, 50f, 82.1f, 35.2f, 83.8f, 23.8f, 79.3f, 22.1f, 76.7f, 23.3f, 76.4f, 23.3f, 75.2f, 21.2f, 74.8f, 18.6f, 70f, 20.5f, 61.7f, 27.6f, 51.9f, 39f, 47.9f, 50.2f, 50.2f, 56f, 50.2f, 58.1f, 42.9f, 63.3f, 47.9f, 65f, 50.7f, 67.6f, 51f, 71.4f, 52.9f, 76.2f, 51f]),
        Facet(FoxTone.White, [52.4f, 60f, 54.8f, 60f, 58.3f, 64.8f, 58.3f, 67.4f, 57.1f, 69.8f, 58.1f, 72.1f, 56.4f, 70.7f, 56.4f, 66.7f, 55f, 64.3f, 54.3f, 64.3f, 54.5f, 63.6f, 53.8f, 63.6f]),
        Facet(FoxTone.White, [76.2f, 68.8f, 71.9f, 70.2f, 66f, 70f, 61f, 72.9f, 58.3f, 72.1f, 60.7f, 71.4f, 61.4f, 69.8f, 65.7f, 66.9f, 72.1f, 66.2f]),
        Facet(FoxTone.White, [58.1f, 83.8f, 50.2f, 78.6f, 42.4f, 78.6f, 45.7f, 76.9f, 45.7f, 76.2f, 42.4f, 74f, 47.6f, 73.3f, 45.7f, 70.7f, 47.9f, 70.5f, 48.1f, 69.8f, 52.9f, 71.7f, 57.1f, 77.4f]),
        Facet(FoxTone.LightGray, [42.1f, 78.6f, 50.5f, 78.8f, 57.4f, 83.8f, 49.8f, 81.9f, 42.4f, 82.9f, 45f, 80.7f]),
        Facet(FoxTone.Steel, [58.8f, 45.5f, 60.5f, 48.8f, 61f, 52.1f, 57.1f, 53.8f, 57.1f, 49f]),
        Facet(FoxTone.Steel, [55.2f, 50f, 56.2f, 50.2f, 56f, 54.8f, 52.1f, 58.1f, 53.3f, 59.8f, 51.9f, 60.5f, 53.8f, 63.3f, 52.6f, 64f, 51f, 60.2f, 51.9f, 59.5f, 51.2f, 57.9f, 54.8f, 54.8f]),
        Facet(FoxTone.Steel, [79.8f, 52.1f, 78.3f, 57.4f, 75.5f, 60.2f, 74.3f, 57.9f, 75.7f, 56.2f, 73.1f, 55.7f, 76.9f, 52.9f]),
        Facet(FoxTone.Steel, [76.2f, 73.1f, 75.2f, 74.3f, 70.7f, 74.5f, 69.3f, 71.7f, 66.2f, 71.2f, 62.6f, 74f, 61.7f, 73.8f, 61.9f, 74.5f, 56f, 74.5f, 56.2f, 73.8f, 54.5f, 73.8f, 52.9f, 71.4f, 43.1f, 67.9f, 28.3f, 69f, 26.2f, 65.2f, 31f, 68.1f, 42.6f, 66.7f, 44.3f, 61f, 41.2f, 56f, 36f, 55f, 41f, 54.8f, 45.7f, 60.5f, 45.7f, 64.5f, 48.1f, 62.6f, 46.2f, 67.6f, 54.8f, 71.2f, 55f, 67.9f, 54.3f, 66.4f, 55.2f, 65.5f, 56.2f, 66.7f, 56.2f, 70.5f, 57.4f, 72.1f, 61f, 73.1f, 66.2f, 70.2f, 71.7f, 70.5f, 73.6f, 69.8f, 75.5f, 71.2f]),
        Facet(FoxTone.Steel, [20.7f, 61.4f, 21.4f, 69.3f, 24.5f, 73.3f, 23.3f, 74.8f, 24.5f, 74.8f, 26.2f, 76.2f, 29.8f, 76.4f, 33.3f, 78.3f, 42.1f, 78.6f, 45f, 81f, 42.4f, 82.9f, 35f, 83.6f, 23.8f, 79f, 22.4f, 76.7f, 23.3f, 76.4f, 23.3f, 75.2f, 21.2f, 74.8f, 18.8f, 70.5f]),
        Facet(FoxTone.DarkInk, [57.1f, 59.8f, 59f, 61.7f, 59.5f, 61.7f, 59.5f, 63.8f, 59f, 62.6f, 57.4f, 61.2f]),
        Facet(FoxTone.DarkInk, [69.8f, 64.3f, 68.6f, 65f, 65.7f, 65f, 64.8f, 65.5f, 65.7f, 64f]),
        Facet(FoxTone.DarkInk, [60.7f, 71f, 58.3f, 71.9f, 57.4f, 69.8f, 57.6f, 69.3f, 60f, 69.8f, 60.5f, 70f]),
        Facet(FoxTone.DarkInk, [29.3f, 76.4f, 26.2f, 76.2f, 26f, 75.7f, 25f, 75.7f, 24.5f, 74.8f, 23.3f, 74.8f, 23.3f, 74.3f, 23.8f, 74.3f, 23.8f, 73.8f, 24.8f, 73.8f, 25.2f, 74.5f]),
        Facet(FoxTone.Accent, [54.3f, 64f, 55f, 65f, 54.3f, 66.9f, 51.9f, 67.4f, 50.7f, 66.2f, 51.4f, 64.5f, 52.9f, 63.8f]),
    ];

    public static readonly FoxFacet[] Alert =
    [
        Facet(FoxTone.OffWhite, [69.9f, 13.1f, 70.1f, 19.3f, 69.4f, 22.9f, 71.3f, 24.5f, 71.8f, 29f, 78f, 33.6f, 74.4f, 37.4f, 68.7f, 37.6f, 68f, 39f, 70.1f, 49f, 68.5f, 48.1f, 68.7f, 50.5f, 66.8f, 56.2f, 65.8f, 56.2f, 64.9f, 70f, 64.9f, 71.2f, 67.5f, 71.9f, 68f, 73.8f, 67f, 74.8f, 65.6f, 73.8f, 64.6f, 73.8f, 64.6f, 74.8f, 63.5f, 74.5f, 63.5f, 73.8f, 62.7f, 73.8f, 63f, 74.8f, 56.8f, 74.8f, 56.5f, 73.8f, 55.8f, 73.8f, 56.1f, 74.5f, 53.9f, 73.8f, 58.2f, 78.8f, 59.2f, 87.1f, 51.3f, 84.5f, 37f, 86f, 27f, 81.9f, 24.2f, 76.7f, 25.4f, 76.4f, 24.4f, 75.2f, 24.9f, 73.8f, 23.9f, 73.8f, 23.9f, 73.1f, 25.6f, 67.9f, 32.3f, 63.8f, 32.5f, 59.3f, 37.7f, 48.3f, 46.5f, 42.6f, 47.5f, 39.8f, 50.1f, 37.4f, 50.8f, 34.8f, 48.9f, 33.8f, 50.6f, 31.4f, 48.7f, 31.2f, 51.8f, 26f, 51.5f, 20.2f, 54.6f, 12.4f, 55.6f, 12.4f, 58.7f, 15.2f, 61.3f, 19.3f, 63f, 19.3f, 66.3f, 15.5f]),
        Facet(FoxTone.White, [74.6f, 33.3f, 75.6f, 35.5f, 74.2f, 36f, 66.1f, 34.8f, 67.3f, 36f, 71.1f, 36.9f, 74.6f, 36.7f, 73.5f, 37.6f, 64.9f, 37.1f, 60.4f, 38.3f, 63.9f, 41.7f, 63.2f, 43.8f, 64.9f, 45.5f, 66.1f, 44.5f, 66.5f, 42.4f, 68.2f, 41.2f, 69.9f, 48.1f, 68f, 47.9f, 68.5f, 50.5f, 67.7f, 51f, 66.8f, 55.5f, 65.8f, 54.5f, 64.6f, 56.2f, 63.9f, 55.7f, 64.4f, 56.4f, 60.6f, 60.2f, 60.1f, 51.7f, 58f, 44.8f, 56.1f, 46f, 56.1f, 43.1f, 58.2f, 37.6f, 55.1f, 35.5f, 56.8f, 33.6f, 53.9f, 32.9f, 58.2f, 30.5f, 59.9f, 30.5f]),
        Facet(FoxTone.White, [58.7f, 86.4f, 52f, 81.4f, 45.1f, 80.5f, 46.8f, 79f, 44.4f, 76.7f, 48.9f, 76f, 47.3f, 73.3f, 53.7f, 73.6f, 56.1f, 76.7f, 55.4f, 77.4f, 56.5f, 77.1f, 58f, 78.8f]),
        Facet(FoxTone.LightGray, [66.8f, 42.1f, 65.4f, 40.7f, 63.7f, 41.4f, 60.6f, 38.3f, 68.2f, 37.4f, 68.2f, 41f]),
        Facet(FoxTone.LightGray, [60.1f, 52.9f, 59.9f, 61f, 58.5f, 61.7f, 58.2f, 58.3f]),
        Facet(FoxTone.LightGray, [58.5f, 86.7f, 51.1f, 84.3f, 47f, 84.8f, 43.5f, 81.4f, 44.9f, 80.5f, 51.5f, 81.4f]),
        Facet(FoxTone.Steel, [69.9f, 13.6f, 70.1f, 18.8f, 69.2f, 22.6f, 66.3f, 20f, 62f, 19.5f, 67.7f, 14.5f]),
        Facet(FoxTone.Steel, [55.6f, 14.5f, 57.5f, 16.7f, 59.2f, 21.9f, 56.8f, 20.7f, 57f, 23.1f, 54.9f, 24.5f, 53.9f, 20f]),
        Facet(FoxTone.Steel, [57f, 37.6f, 50.1f, 37.1f, 51.1f, 34.8f]),
        Facet(FoxTone.Steel, [66.5f, 35f, 71.1f, 36.2f, 76.5f, 35.5f, 75.6f, 36.4f, 70.8f, 36.7f]),
        Facet(FoxTone.Steel, [51.3f, 54f, 51.3f, 59f, 54.4f, 67.4f, 52.3f, 70.5f, 55.6f, 70.7f, 56.1f, 74.5f, 53.7f, 73.8f, 53.2f, 72.9f, 45.1f, 70.5f, 34.4f, 71.4f, 31.5f, 69.8f, 32.7f, 66f, 33.7f, 69.3f, 35.4f, 70.2f, 43.5f, 69.3f, 47.5f, 70f, 49.6f, 65f, 48.2f, 60f, 44.9f, 57.1f, 40.1f, 57.4f, 44.6f, 56f, 49.4f, 58.6f]),
        Facet(FoxTone.Steel, [66.1f, 54.8f, 65.1f, 58.8f, 64.9f, 71.2f, 67f, 71.9f, 67.7f, 73.8f, 67f, 74.8f, 64.6f, 73.8f, 64.4f, 74.8f, 61.5f, 72.1f, 59.9f, 60.7f]),
        Facet(FoxTone.Steel, [25.6f, 68.3f, 26.1f, 74f, 25.4f, 74.3f, 26.3f, 76.4f, 28.5f, 76.2f, 32.7f, 80f, 44.9f, 80.5f, 43.5f, 81.7f, 47f, 84.8f, 36.5f, 85.7f, 27.3f, 81.9f, 24.4f, 76.7f, 25.4f, 76.4f, 24.4f, 75.2f, 24.9f, 73.8f, 23.9f, 73.8f]),
        Facet(FoxTone.DarkInk, [67.3f, 29.8f, 64.4f, 29.5f, 62.7f, 27.9f, 63.9f, 27.4f, 66.1f, 27.4f], true),
        Facet(FoxTone.DarkInk, [76.8f, 35.5f, 75.8f, 35.2f, 75.8f, 34.8f, 74.9f, 34f, 74.9f, 32.9f, 76.5f, 32.9f, 76.8f, 32.4f, 78f, 33.3f]),
        Facet(FoxTone.DarkInk, [66.1f, 55f, 66.5f, 55.5f, 66.3f, 56.2f, 65.8f, 56.2f]),
        Facet(FoxTone.DarkInk, [59.6f, 61f, 60.1f, 61f, 61.5f, 72.1f, 59.6f, 71.4f, 58.7f, 63.3f, 58.7f, 61.9f]),
        Facet(FoxTone.DarkInk, [54.4f, 67.9f, 55.4f, 70.7f, 52.3f, 70.5f]),
        Facet(FoxTone.DarkInk, [25.4f, 73.8f, 25.8f, 73.8f, 26.1f, 74.8f, 27.5f, 75.5f, 28.2f, 76.4f, 26.3f, 76.4f, 25.8f, 76f]),
        Facet(FoxTone.Accent, [65.6f, 41.8f, 67.4f, 44.5f, 65.6f, 47.2f, 63.8f, 44.5f]),
    ];

    public static readonly FoxFacet[] Running =
    [
        Facet(FoxTone.OffWhite, [72.9f, 12.6f, 73.3f, 18.6f, 72.1f, 23.6f, 73.1f, 25f, 76.9f, 25.2f, 76.9f, 26.7f, 76f, 30.2f, 73.8f, 31.4f, 76f, 33.1f, 75f, 36.2f, 72.9f, 38.1f, 69.3f, 38.1f, 69f, 38.8f, 71.2f, 48.8f, 69.5f, 48.1f, 69.8f, 50.2f, 67.9f, 56f, 67.1f, 55.2f, 66.7f, 56.7f, 66f, 70f, 66f, 71f, 69f, 72.4f, 69f, 73.8f, 66.2f, 73.8f, 66.2f, 74.5f, 64.5f, 73.8f, 63.8f, 73.8f, 64f, 74.5f, 55f, 73.8f, 59.3f, 78.8f, 60.2f, 86.9f, 51.9f, 84.3f, 37.6f, 85.7f, 28.3f, 81.9f, 25.5f, 76.4f, 26f, 75.2f, 27.1f, 75.2f, 27.9f, 76.4f, 29.5f, 76.2f, 26.9f, 73.8f, 24.8f, 73.6f, 26.7f, 67.6f, 33.3f, 63.8f, 33.6f, 59f, 38.6f, 48.6f, 47.4f, 42.6f, 48.6f, 39.5f, 51f, 37.6f, 51.7f, 35f, 49f, 34f, 50.7f, 31.9f, 48.8f, 31.7f, 49.8f, 30f, 49f, 28.8f, 50.2f, 29.5f, 51.4f, 27.6f, 58.3f, 27.4f, 58.1f, 25.5f, 50.5f, 26.7f, 51.2f, 26.2f, 50.7f, 19f, 52.6f, 12.1f, 56.9f, 14.5f, 60.2f, 18.6f, 65.2f, 18.6f, 68.3f, 14.8f, 69f, 15f]),
        Facet(FoxTone.White, [57.1f, 30.5f, 59.3f, 30.7f, 61.4f, 32.1f, 65.2f, 31.9f, 72.4f, 33.3f, 72.9f, 35f, 73.6f, 35f, 73.3f, 35.7f, 71.9f, 35.2f, 71.7f, 36.2f, 67.1f, 35.7f, 65.5f, 34.5f, 64.3f, 35f, 66f, 36.7f, 73.6f, 36.7f, 71.9f, 38.1f, 65f, 37.4f, 60.2f, 38.1f, 66.2f, 43.1f, 69f, 40.7f, 70.7f, 46.9f, 70.5f, 48.1f, 68.8f, 47.6f, 69.5f, 50.2f, 67.9f, 55.2f, 67.1f, 54.3f, 65.5f, 55.2f, 65.7f, 56f, 65f, 56.4f, 65f, 55.7f, 65f, 56.7f, 61.9f, 59.8f, 61.2f, 59.5f, 61.2f, 51.7f, 59f, 45.7f, 58.3f, 44.5f, 56.7f, 45.7f, 57.9f, 37.4f, 54f, 36f, 55.7f, 33.6f, 53.1f, 33.1f]),
        Facet(FoxTone.White, [60f, 86.4f, 53.3f, 81.4f, 46.7f, 80.5f, 48.1f, 79f, 45.5f, 76.4f, 50.2f, 75.7f, 48.6f, 73.1f, 54f, 72.9f, 59f, 78.8f]),
        Facet(FoxTone.LightGray, [69f, 40.5f, 66.2f, 43.1f, 60.7f, 38.1f, 68.8f, 37.9f]),
        Facet(FoxTone.LightGray, [61.2f, 52.9f, 61.2f, 60.7f, 59.8f, 61.7f, 59.3f, 58.1f]),
        Facet(FoxTone.LightGray, [59.5f, 86.4f, 52.6f, 84.3f, 47.9f, 84.5f, 44.5f, 81.2f, 46f, 80.7f, 45f, 80.2f, 46.2f, 80.2f, 53.1f, 81.4f]),
        Facet(FoxTone.Steel, [53.3f, 14.5f, 56f, 16.2f, 58.1f, 20.5f, 58.1f, 21.2f, 55.2f, 20.5f, 56f, 22.6f, 53.8f, 24.3f, 52.4f, 20.2f]),
        Facet(FoxTone.Steel, [72.1f, 14.5f, 72.1f, 19.5f, 71.2f, 22.6f, 68.6f, 19.5f, 70.7f, 15.5f]),
        Facet(FoxTone.Steel, [74.5f, 25.7f, 71.9f, 30.5f, 71f, 29.5f, 73.3f, 25.7f]),
        Facet(FoxTone.Steel, [65f, 26f, 61.4f, 31.2f, 60.5f, 30.2f, 62.4f, 27.4f, 63.6f, 26f]),
        Facet(FoxTone.Steel, [74.3f, 36.4f, 69.5f, 36.9f, 66.2f, 36.2f, 64.5f, 35f, 70.2f, 36.4f, 74.3f, 35.2f]),
        Facet(FoxTone.Steel, [57.4f, 37.6f, 51.2f, 37.6f, 51.2f, 36.9f, 51.7f, 35.5f, 52.6f, 35.2f]),
        Facet(FoxTone.Steel, [52.4f, 53.8f, 52.4f, 58.8f, 55.5f, 67.4f, 53.3f, 70.2f, 56.2f, 70.5f, 57.4f, 74.3f, 45.7f, 70.2f, 35.2f, 71.2f, 32.6f, 69.5f, 33.8f, 66f, 34.8f, 69f, 36.9f, 70.2f, 45.5f, 69f, 48.6f, 70f, 50.7f, 64.8f, 49.3f, 60f, 46f, 56.9f, 41f, 57.4f, 45.5f, 55.7f, 50.5f, 58.6f]),
        Facet(FoxTone.Steel, [67.1f, 54.5f, 66.2f, 58.6f, 66f, 71.2f, 68.3f, 71.9f, 69f, 73.8f, 66.2f, 73.8f, 66.2f, 74.5f, 65.2f, 74.5f, 62.4f, 72.1f, 60.7f, 60.7f]),
        Facet(FoxTone.Steel, [26.9f, 68.3f, 26.9f, 73.8f, 25f, 73.8f]),
        Facet(FoxTone.Steel, [47.9f, 84.5f, 37.4f, 85.5f, 28.6f, 81.9f, 25.5f, 76.4f, 26f, 75.2f, 27.1f, 75.2f, 27.9f, 76.4f, 30.2f, 76.7f, 33.6f, 79.8f, 46f, 80.5f, 44.5f, 81.4f]),
        Facet(FoxTone.DarkInk, [76.9f, 25.2f, 76f, 30.2f, 75.2f, 30.7f, 75.2f, 31.2f, 73.8f, 31.7f, 72.6f, 31f, 72.1f, 30f, 74.3f, 27.1f, 74.8f, 26.2f, 74.5f, 25.7f, 73.3f, 25.7f, 71.2f, 29.5f, 70f, 29f, 69.5f, 27.4f, 67.9f, 27.6f, 66.9f, 30.5f, 64.8f, 31.9f, 61.2f, 31.9f, 60.2f, 31.4f, 59.5f, 30.5f, 59f, 27.9f, 58.3f, 27.4f, 58.1f, 26f, 58.3f, 25.5f, 60.2f, 25.2f, 65.5f, 25.2f, 67.6f, 26f, 69.8f, 26f, 71.2f, 25.2f, 72.9f, 25.2f, 72.9f, 24.8f]),
        Facet(FoxTone.DarkInk, [50.5f, 26.7f, 49.3f, 28.6f, 48.8f, 28.6f, 49.5f, 27.1f]),
        Facet(FoxTone.DarkInk, [49f, 28.8f, 50f, 29.3f, 50f, 29.8f, 49.5f, 29.8f]),
        Facet(FoxTone.DarkInk, [76f, 33.1f, 75.7f, 34.3f, 75.2f, 34.3f, 75.2f, 34.8f, 74.5f, 35.2f, 73.8f, 35.2f, 72.6f, 34.3f, 72.9f, 32.9f, 75.5f, 32.6f]),
        Facet(FoxTone.DarkInk, [60.7f, 61f, 61.2f, 61f, 62.6f, 71.9f, 60.7f, 71.4f, 59.8f, 63.6f, 59.8f, 61.7f]),
        Facet(FoxTone.DarkInk, [55.2f, 67.6f, 56.4f, 70.7f, 53.3f, 70.2f]),
        Facet(FoxTone.Accent, [58.3f, 26f, 58.3f, 27.4f, 57.6f, 27.6f, 51.4f, 27.6f, 50.2f, 29.5f, 49f, 28.8f, 50.2f, 26.9f, 51.7f, 26.2f, 55.2f, 26f, 56.2f, 25.5f, 58.1f, 25.5f]),
    ];

    public static readonly FoxFacet[] Crashed =
    [
        Facet(FoxTone.OffWhite, [76.2f, 26.7f, 76.4f, 27.4f, 74.5f, 29.3f, 71f, 30.5f, 72.9f, 34.8f, 71.7f, 36f, 72.6f, 37.1f, 68.8f, 40.7f, 69.3f, 43.3f, 68.6f, 44.5f, 67.4f, 45.5f, 64.5f, 45.5f, 65.5f, 53.3f, 63.6f, 52.9f, 61.2f, 60.2f, 61.7f, 70.7f, 64f, 71.7f, 64.5f, 74.5f, 52.4f, 73.8f, 52.6f, 74.8f, 51.7f, 74.8f, 51.4f, 73.8f, 43.1f, 73.8f, 45.2f, 74.8f, 49.3f, 80.7f, 49.3f, 88.1f, 42.6f, 85.5f, 30.7f, 85.5f, 22.1f, 80.7f, 20.7f, 76.7f, 21.4f, 75.7f, 19.5f, 72.9f, 22.6f, 66.7f, 29f, 63.3f, 29.5f, 58.1f, 34.8f, 47.6f, 43.1f, 43.3f, 44f, 42.6f, 44.5f, 40.5f, 47.1f, 38.3f, 45.5f, 36.9f, 47.4f, 35.5f, 45.5f, 35.2f, 45.5f, 34.5f, 47.9f, 30.7f, 44.3f, 29.3f, 41.2f, 26f, 51f, 22.1f, 54.3f, 22.1f, 58.8f, 20.7f, 65.2f, 21.9f, 65.2f, 25f, 73.1f, 25f]),
        Facet(FoxTone.White, [61f, 30f, 59.8f, 31.7f, 56.9f, 31.9f]),
        Facet(FoxTone.White, [69f, 31.7f, 66.9f, 31.4f, 66.4f, 30.2f]),
        Facet(FoxTone.White, [71.9f, 35f, 71.2f, 36.2f, 72.4f, 37.1f, 70.5f, 39f, 69.5f, 38.6f, 68.8f, 39.3f, 69.3f, 40f, 67.9f, 41f, 67.6f, 37.9f, 69.8f, 35.5f]),
        Facet(FoxTone.White, [53.3f, 35.2f, 56.7f, 37.1f, 61.2f, 38.3f, 65f, 42.4f, 64.5f, 43.3f, 66.7f, 44.3f, 66.4f, 44.8f, 69f, 42.1f, 68.8f, 43.6f, 67.1f, 45.2f, 63.3f, 45.2f, 59.5f, 42.6f, 54f, 41.9f, 60.7f, 49.8f, 64.3f, 47.6f, 64.8f, 48.3f, 65.2f, 52.9f, 63.1f, 51.9f, 63.6f, 53.1f, 61f, 58.3f, 60.2f, 56.9f, 56.4f, 60.7f, 55.7f, 60.2f, 56f, 54.5f, 54.3f, 48.3f, 53.8f, 47.4f, 52.1f, 47.9f, 53.3f, 41.7f, 50.2f, 39.3f, 51.9f, 37.9f, 49.5f, 36.9f]),
        Facet(FoxTone.White, [49f, 87.6f, 44f, 82.4f, 37.9f, 81.2f, 36.2f, 78.3f, 41.4f, 77.6f, 40f, 74.8f, 45f, 74.8f, 46.9f, 77.4f, 46.4f, 78.1f, 47.1f, 77.9f, 48.1f, 80.2f, 49f, 80.7f]),
        Facet(FoxTone.LightGray, [54.5f, 41.9f, 64.5f, 46.4f, 64.5f, 47.4f, 60.7f, 49.5f]),
        Facet(FoxTone.LightGray, [48.6f, 87.6f, 42.6f, 85.2f, 37.9f, 85.2f, 35f, 82.4f, 38.1f, 81.2f, 44f, 82.9f]),
        Facet(FoxTone.Steel, [67.9f, 25f, 72.6f, 25f, 76.4f, 27.1f, 74.5f, 29f, 70.7f, 30.2f, 69.8f, 26.9f]),
        Facet(FoxTone.Steel, [43.8f, 26.9f, 48.6f, 27.6f, 53.3f, 27.1f, 49.3f, 30f, 45f, 28.3f]),
        Facet(FoxTone.Steel, [51.9f, 41.2f, 45.7f, 39.8f, 47.6f, 38.1f]),
        Facet(FoxTone.Steel, [55.2f, 42.1f, 59f, 42.6f, 64.5f, 45.5f, 64.5f, 46.4f]),
        Facet(FoxTone.Steel, [52.4f, 74.3f, 50.2f, 73.8f, 48.3f, 71.2f, 43.1f, 71.2f, 46.2f, 65.2f, 44.8f, 60f, 41.2f, 56.7f, 36.7f, 57.1f, 41f, 55.5f, 46f, 58.8f, 47.6f, 55f, 47.4f, 60f, 50.7f, 67.6f, 48.8f, 70f, 51.9f, 70.7f, 53.1f, 73.6f]),
        Facet(FoxTone.Steel, [55.7f, 55.2f, 55.7f, 61.4f, 54.3f, 62.9f, 54f, 59.8f]),
        Facet(FoxTone.Steel, [61.9f, 56.4f, 61f, 60.7f, 61.4f, 70.7f, 64f, 71.9f, 64.3f, 74.3f, 59.3f, 73.8f, 56f, 61.4f, 60.2f, 57.1f, 61f, 58.8f]),
        Facet(FoxTone.Steel, [29.3f, 65.2f, 31.9f, 70.2f, 39f, 71.2f, 44.8f, 73.8f, 42.4f, 73.8f, 37.9f, 71.9f, 31f, 71.7f, 28.3f, 68.8f]),
        Facet(FoxTone.Steel, [22.6f, 66.9f, 22.6f, 75.5f, 25f, 76.4f, 27.6f, 79.5f, 37.9f, 81.2f, 35f, 82.4f, 37.9f, 85.2f, 30.5f, 85.2f, 22.4f, 80.7f, 21f, 76.9f, 21.4f, 75.7f, 19.8f, 72.9f]),
        Facet(FoxTone.DarkInk, [60.5f, 36.2f, 57.4f, 35.7f, 56.4f, 34f, 59.8f, 33.3f]),
        Facet(FoxTone.DarkInk, [69f, 33.6f, 68.8f, 34.8f, 66.7f, 36.2f, 66.9f, 33.6f]),
        Facet(FoxTone.DarkInk, [68.6f, 42.6f, 67.1f, 44.3f, 66.4f, 44.3f, 65f, 43.3f, 65.2f, 42.1f, 68.1f, 41.9f]),
        Facet(FoxTone.DarkInk, [55.7f, 61.2f, 56.2f, 61.4f, 58.3f, 71.9f, 56.2f, 71.4f, 56f, 71f, 54.5f, 63.6f, 54.5f, 62.1f]),
        Facet(FoxTone.DarkInk, [50.2f, 67.9f, 50.7f, 67.9f, 51.7f, 70.5f, 48.8f, 70f]),
        Facet(FoxTone.DarkInk, [22.6f, 74f, 24.8f, 76.4f, 24f, 76.4f, 22.6f, 75.5f]),
    ];

    public static readonly FoxFacet[] WinterPaw =
    [
        Facet(FoxTone.OffWhite, [56.8f, 14.3f, 58.5f, 18.5f, 60f, 19f, 61.7f, 21.1f, 61.5f, 22.4f, 64.8f, 25.2f, 71.8f, 25.5f, 69.7f, 30.8f, 63.8f, 33.8f, 63f, 36.5f, 65.9f, 41.4f, 64.5f, 42.1f, 67.7f, 43f, 72.7f, 37f, 78.9f, 37.3f, 76.2f, 38.5f, 69.7f, 50f, 63.6f, 51.4f, 62.9f, 54.4f, 62f, 53.6f, 57.3f, 58.9f, 59.8f, 70.6f, 60.8f, 72.1f, 63.3f, 72.7f, 63.9f, 73.9f, 63f, 73.9f, 63f, 75f, 58.2f, 74.7f, 52.1f, 62.3f, 52.3f, 67.3f, 48.6f, 71.8f, 53.5f, 72.3f, 54.5f, 73.8f, 53.6f, 75f, 49.8f, 74.4f, 48.5f, 75.3f, 48.5f, 73.9f, 48.2f, 75f, 33.5f, 75f, 33.8f, 73.9f, 32.3f, 73.9f, 30.5f, 72.3f, 29.2f, 73.9f, 30f, 75.9f, 28.5f, 75.2f, 30.9f, 77.6f, 43.8f, 80.3f, 48.5f, 86.1f, 49.4f, 95.6f, 42f, 92f, 29.6f, 92.3f, 20.8f, 86.8f, 18f, 76.7f, 21.1f, 76.2f, 21.1f, 73.9f, 19.4f, 73.8f, 21.4f, 69.7f, 28.6f, 66.5f, 29.4f, 59.6f, 34.6f, 49.9f, 43.8f, 43.6f, 44.2f, 41.1f, 47.3f, 38f, 46.1f, 37.1f, 47.3f, 33.3f, 44.2f, 30.2f, 44.9f, 29f, 43.6f, 25.9f, 40f, 29.6f, 37.6f, 29.1f, 38.8f, 28.2f, 40f, 20.5f, 46.2f, 15.6f, 52.6f, 15.9f, 54.8f, 17.1f]),
        Facet(FoxTone.White, [55.9f, 17.9f, 55.5f, 19f, 54.2f, 18.2f, 54.8f, 18.8f, 53.3f, 20f, 49.8f, 18f, 48.2f, 17.9f, 48.2f, 18.8f, 47.6f, 18f, 47.6f, 24.1f, 46.4f, 25.6f, 44.5f, 24f, 45.2f, 20f, 44.2f, 19.7f, 44.2f, 21.7f, 39.1f, 29.1f, 40.2f, 20.6f, 43.9f, 18.8f, 43.2f, 18.4f, 46.4f, 15.8f, 50.3f, 15.9f, 50.8f, 16.8f, 52.6f, 16.1f]),
        Facet(FoxTone.White, [60.9f, 20.3f, 60.5f, 21.5f, 56.5f, 22.7f, 53.9f, 20.8f, 58.8f, 18.8f]),
        Facet(FoxTone.White, [69.7f, 25.5f, 63.9f, 28.7f, 62f, 28.3f, 55.5f, 30.6f, 56.2f, 30.9f, 52f, 34.4f, 51.2f, 34.4f, 50.9f, 31.2f, 50f, 35.3f, 50f, 36.1f, 52.1f, 35.3f, 52.1f, 37.7f, 56.7f, 36.7f, 55f, 44.6f, 56.2f, 44.6f, 58.9f, 49.9f, 56.5f, 58.6f, 59.2f, 70.8f, 60.5f, 72.3f, 63.2f, 72.7f, 63f, 74.7f, 58.5f, 75f, 57.7f, 73.8f, 58.5f, 73.3f, 56.7f, 72.3f, 50.9f, 58.9f, 50.6f, 53.5f, 49.2f, 52.3f, 49.5f, 57.1f, 48f, 57.4f, 47.1f, 59.4f, 45.5f, 59.4f, 41.7f, 56.2f, 35.6f, 58.5f, 42f, 57.7f, 42.7f, 60.2f, 43.2f, 59.4f, 45.9f, 62.9f, 44.2f, 69.2f, 40.9f, 70.6f, 39.4f, 72.7f, 46.4f, 72.3f, 47.7f, 74.2f, 34.1f, 74.8f, 35f, 72.1f, 31.1f, 72.6f, 29.7f, 69.5f, 28.9f, 66.2f, 29.6f, 59.7f, 30f, 58.8f, 30.6f, 59.6f, 31.1f, 56.7f, 31.1f, 58.3f, 31.7f, 57.7f, 31.2f, 56.4f, 32.9f, 53.3f, 34.1f, 53.5f, 34.7f, 49.9f, 38.5f, 48.2f, 40.6f, 45.8f, 42.3f, 46.1f, 42f, 44.9f, 44.2f, 43.8f, 44.4f, 41.2f, 45.9f, 40.9f, 45.9f, 39.6f, 47.6f, 38.6f, 46.4f, 37.1f, 47.4f, 33.2f, 49.2f, 30.2f, 50.9f, 30.6f, 48.5f, 26.1f, 49.2f, 20f, 49.4f, 24.9f, 51.2f, 28f, 52.7f, 25.5f, 54.4f, 25.3f, 52.3f, 23f, 52.3f, 21.7f, 51.4f, 22f, 49.2f, 19.3f, 55.5f, 23.7f, 61.2f, 22.4f, 60.9f, 23.2f, 61.5f, 22.6f, 63.8f, 24.1f, 63.2f, 25.8f, 64.2f, 25f, 64.8f, 25.8f]),
        Facet(FoxTone.White, [47.3f, 26.1f, 48.3f, 29.3f, 46.1f, 32.7f, 44.5f, 29.7f]),
        Facet(FoxTone.White, [68.3f, 27.4f, 70.1f, 28.8f, 63.6f, 30.5f, 66.8f, 31.7f, 63f, 33.7f, 62.9f, 32.9f, 59.4f, 36.4f, 61.1f, 39.3f, 61.5f, 38.6f, 62.6f, 40f, 63f, 38.5f, 63.9f, 39.6f, 63.2f, 40.2f, 64.7f, 40f, 65.6f, 41.2f, 64.2f, 41.4f, 65.4f, 45.8f, 64.1f, 48.2f, 63.5f, 47.4f, 62.9f, 53.6f, 61.5f, 51.8f, 60.6f, 52.9f, 59.8f, 52.4f, 59.5f, 53.9f, 59.7f, 48.5f, 57.9f, 46.4f, 58.5f, 45.5f, 57.3f, 45.5f, 56.1f, 43.2f, 57.6f, 42.4f, 55.8f, 42.3f, 57.4f, 35.8f, 53.2f, 35.9f, 53.3f, 34.3f, 54.1f, 33.5f, 54.8f, 34.1f, 54.8f, 32.9f, 56.4f, 31.4f, 57.4f, 31.7f, 57.6f, 30.3f, 64.4f, 29.7f, 64.5f, 28.8f]),
        Facet(FoxTone.White, [38.3f, 87f, 35f, 87.7f, 26.4f, 86.1f, 26.8f, 85f, 25.8f, 85.5f, 25.8f, 83.9f, 25f, 84.7f, 18.3f, 78f, 18.6f, 76.2f, 21.1f, 76.2f, 21.1f, 73.9f, 19.6f, 73.8f, 21.7f, 69.7f, 27.7f, 67f, 28.3f, 67.6f, 28.6f, 66.7f, 27.1f, 71.1f, 26.2f, 71.7f, 26.1f, 70.9f, 25.8f, 73.5f, 30f, 77.7f, 39.2f, 79.4f, 40f, 80.6f, 39.2f, 81.2f, 40.3f, 81.2f, 40.8f, 82.6f, 35.6f, 82.9f]),
        Facet(FoxTone.White, [41.8f, 79.8f, 43.2f, 80f, 42.7f, 81.2f, 43.6f, 80.5f, 44.7f, 81.8f, 44.1f, 82.4f, 45f, 82.1f, 47.3f, 84.8f, 46.8f, 85.5f, 46.4f, 84.2f, 46.5f, 85.5f, 48.3f, 86.1f, 49.2f, 95.3f, 44.1f, 89.8f, 45.2f, 90f, 38.6f, 87.7f, 40f, 87.9f, 40.3f, 86.2f, 39.5f, 86.7f, 37.4f, 83.9f, 43f, 83.8f, 41.2f, 81.2f]),
        Facet(FoxTone.LightGray, [44.9f, 92.9f, 42.4f, 91.7f, 43.9f, 91.4f]),
        Facet(FoxTone.Steel, [61.5f, 21.4f, 61.5f, 22.6f, 55.9f, 23.7f, 48.8f, 19f, 48.3f, 26.1f, 50.8f, 30.5f, 49.1f, 30f, 47.4f, 33.5f, 46.4f, 32.7f, 48.6f, 29.7f, 47.6f, 25.8f, 45f, 29f, 43.5f, 25.8f, 39.7f, 29.3f, 44.9f, 20.6f, 44.4f, 24f, 46.2f, 25.8f, 47.6f, 24.6f, 48.3f, 18.2f, 52.4f, 20.3f, 57.3f, 18.7f, 54.7f, 17.3f, 56.5f, 14.4f, 58.5f, 18.8f, 53.5f, 21.1f, 56.1f, 22.9f]),
        Facet(FoxTone.Steel, [49.5f, 20.2f, 54.1f, 25f, 52.4f, 25.6f, 52f, 27.9f, 49.8f, 24.6f]),
        Facet(FoxTone.Steel, [69.7f, 26.2f, 63.5f, 29.3f, 57.6f, 30.2f, 53.2f, 34.3f, 53f, 36.1f, 57.3f, 36.1f, 55.6f, 42.4f, 57.4f, 42.9f, 55.8f, 43f, 59.4f, 48.9f, 59.5f, 54.2f, 61.4f, 52.1f, 62.3f, 53.3f, 57.3f, 58.8f, 59.1f, 49.3f, 55.1f, 42.7f, 56.8f, 36.5f, 52.1f, 37.4f, 52.3f, 35.3f, 50f, 35.9f, 50.9f, 31.7f, 51.5f, 34.7f, 57.6f, 29.9f, 63.5f, 29f]),
        Facet(FoxTone.Steel, [64.7f, 39.7f, 63f, 38.3f, 62.4f, 39.6f, 59.7f, 36.7f, 63.6f, 33.3f, 62.9f, 36.4f]),
        Facet(FoxTone.Steel, [78.8f, 37.1f, 76.2f, 38.3f, 69.4f, 50f, 63.5f, 51.4f, 64.4f, 46.8f, 65.9f, 47.3f, 64.7f, 42.4f, 67.7f, 43.2f, 72.9f, 37.1f]),
        Facet(FoxTone.Steel, [53.6f, 74.8f, 48.6f, 75f, 46.5f, 72.3f, 40f, 72.6f, 41.8f, 70.9f, 42.6f, 71.5f, 42f, 70.8f, 44.4f, 69.2f, 45.9f, 62.7f, 41.8f, 57.6f, 36.5f, 58.2f, 41.4f, 56.5f, 46.5f, 60.2f, 49.7f, 57.1f, 49.8f, 53f, 52.3f, 62.1f, 51.5f, 62.6f, 52.1f, 67.3f, 48.3f, 71.8f, 53.3f, 72.4f, 54.2f, 73.5f]),
        Facet(FoxTone.Steel, [28.9f, 67.4f, 30.5f, 71.8f, 29.2f, 73.9f, 30f, 75.9f, 26.2f, 73.2f]),
        Facet(FoxTone.Steel, [34.6f, 72.3f, 33.8f, 73.9f, 31.5f, 73f]),
        Facet(FoxTone.Steel, [18f, 77.9f, 26.2f, 86.1f, 35.3f, 87.9f, 38.6f, 87f, 36.1f, 83.3f, 41.5f, 83.2f, 39.2f, 79.2f, 40.2f, 79.4f, 42.7f, 83.8f, 37.4f, 83.9f, 39.9f, 87.3f, 37f, 88.2f, 43.5f, 89.4f, 44.2f, 91.4f, 46.4f, 92.6f, 45.6f, 93f, 46.7f, 92.7f, 48.8f, 95.3f, 45.8f, 93.9f, 46.1f, 93.3f, 45.2f, 93.6f, 43.9f, 91.4f, 29.1f, 92f, 20.8f, 86.7f]),
        Facet(FoxTone.DarkInk, [70.1f, 25f, 70.1f, 25.5f, 71.8f, 25.5f, 71.5f, 27.6f, 69.7f, 26.5f]),
        Facet(FoxTone.DarkInk, [62.9f, 26.7f, 61.4f, 27.3f, 58.9f, 27.1f, 60.9f, 25.5f], true),
        Facet(FoxTone.DarkInk, [40.5f, 32.3f, 39.2f, 33.5f, 38.5f, 33.5f]),
        Facet(FoxTone.DarkInk, [36.5f, 32.4f, 38.3f, 33.5f, 36.8f, 33f]),
        Facet(FoxTone.DarkInk, [27.3f, 73.9f, 28f, 74.1f, 28.3f, 75f]),
        Facet(FoxTone.IceCyan, [38.8f, 28.7f, 40.5f, 30f, 40.5f, 32.1f, 38.3f, 33.5f, 36.4f, 32.3f, 36.4f, 29.9f]),
    ];

    public static readonly FoxFacet[] WinterHat =
    [
        Facet(FoxTone.White, [-17.1f, 8f, -15.3f, -0.5f, -9.1f, -5.4f, -2.9f, -5f, 2.5f, -2.2f, -3f, -0.4f, -7.3f, 3.5f, -10.7f, 7.5f, -12.1f, 4.4f, -15.9f, 8.4f]),
        Facet(FoxTone.Steel, [-15.9f, 8.4f, -10.3f, -0.6f, -11f, 3.4f, -8.5f, 5f, -10.7f, 7.5f, -12.1f, 4.4f]),
        Facet(FoxTone.White, [-3.5f, -0.6f, -0.1f, -2f, 4f, -2.6f, 6.1f, -0.1f, 0.5f, 2.1f]),
        Facet(FoxTone.Steel, [-3.7f, -0.8f, 0.5f, 1.7f, 6.1f, -0.1f, 5.9f, 1f, 0.4f, 2.8f, -3.9f, -0.1f]),
        Facet(FoxTone.IceCyan, [-15.03f, 11.05f, -17.2f, 12.3f, -19.37f, 11.05f, -19.37f, 8.55f, -17.2f, 7.3f, -15.03f, 8.55f]),
    ];

    public static readonly FoxFacet[] CurledNearEar =
    [
        Facet(FoxTone.White, [54.4f, 52.2f, 57.4f, 43.2f, 63.4f, 50.8f, 57.2f, 54f]),
        Facet(FoxTone.Steel, [56.2f, 51.4f, 57.9f, 46f, 61.4f, 50.5f, 57.8f, 52f]),
    ];

    public static readonly FoxFacet[] AlertNearEar =
    [
        Facet(FoxTone.White, [51.2f, 24.8f, 53.2f, 12.2f, 62.8f, 22f, 57.8f, 26.5f]),
        Facet(FoxTone.Steel, [53.5f, 23.5f, 54.4f, 15.8f, 59.6f, 21.8f, 56.8f, 24.5f]),
    ];

    public static readonly FoxFacet[] RunningNearEar =
    [
        Facet(FoxTone.White, [49.8f, 24.2f, 50.8f, 12.4f, 59.8f, 20.8f, 54.5f, 25.8f]),
        Facet(FoxTone.Steel, [51.8f, 22.8f, 52f, 15.8f, 57.2f, 21f, 54.2f, 23.8f]),
    ];

    public static readonly FoxFacet[] CrashedAlertBadge =
    [
        Facet(FoxTone.Accent, [73.5f, 11.2f, 79.2f, 20.8f, 67.8f, 20.8f]),
    ];

    public static readonly FoxHatPlacement CurledHat = new(67.6, 48.6, 0.68, -10.0, true);
    public static readonly FoxHatPlacement AlertHat = new(59.8, 21.8, 0.88, 2.0, false);
    public static readonly FoxHatPlacement RunningHat = new(57.8, 21.4, 0.86, 2.0, false);
    public static readonly FoxHatPlacement CrashedHat = new(58.2, 22.8, 0.86, 8.0, false);

    private static FoxFacet Facet(FoxTone tone, ReadOnlySpan<float> coords, bool isEye = false)
    {
        var geom = new StreamGeometry();
        using (var ctx = geom.Open())
        {
            ctx.BeginFigure(new Point(coords[0], coords[1]), isFilled: true);
            for (var i = 2; i < coords.Length; i += 2)
                ctx.LineTo(new Point(coords[i], coords[i + 1]));
            ctx.EndFigure(isClosed: true);
        }
        return new FoxFacet(tone, geom, isEye);
    }
}
