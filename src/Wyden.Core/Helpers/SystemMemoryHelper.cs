namespace Wyden.Core.Helpers;

public static class SystemMemoryHelper
{
    public const int MinAllocatableRamMb = 1024;
    public const int AbsoluteMaxRamMb = 131072; // 128 GB sanity cap
    public const int FallbackTotalRamMb = 16384;

    private static readonly Lazy<int> CachedTotalRamMb = new(DetectTotalSystemRamMb);

    public static int TotalSystemRamMb => CachedTotalRamMb.Value;

    public static int MaxAllocatableRamMb => ComputeMaxAllocatableRamMb(TotalSystemRamMb);

    public static int RecommendedDefaultRamMb => Math.Clamp(4096, MinAllocatableRamMb, MaxAllocatableRamMb);

    public static int ClampRamMb(int requestedMb) =>
        Math.Clamp(requestedMb, MinAllocatableRamMb, MaxAllocatableRamMb);

    public static int ComputeMaxAllocatableRamMb(int totalSystemRamMb)
    {
        if (totalSystemRamMb <= 0)
            totalSystemRamMb = FallbackTotalRamMb;

        if (totalSystemRamMb <= 2048)
            return MinAllocatableRamMb;

        var osReserveMb = totalSystemRamMb <= 16384 ? 2048 : 4096;
        var available = Math.Max(2048, totalSystemRamMb - osReserveMb);

        // Round down to clean 512 MB slider tick
        var aligned = (available / 512) * 512;
        return Math.Clamp(aligned, MinAllocatableRamMb, AbsoluteMaxRamMb);
    }

    public static int NormalizeDetectedTotalRamMb(int rawMb)
    {
        if (rawMb < MinAllocatableRamMb)
            return FallbackTotalRamMb;

        var nearestGbMb = ((rawMb + 512) / 1024) * 1024;
        if (nearestGbMb >= rawMb && nearestGbMb - rawMb <= 512)
            return nearestGbMb;

        if (rawMb >= 23552)
        {
            var next4GbMb = ((rawMb + 4095) / 4096) * 4096;
            if (next4GbMb - rawMb <= 1024)
                return next4GbMb;
        }

        return rawMb;
    }

    private static int DetectTotalSystemRamMb()
    {
        try
        {
            var totalBytes = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;
            if (totalBytes <= 0)
                return FallbackTotalRamMb;

            var rawMb = (int)Math.Min(int.MaxValue, totalBytes / (1024L * 1024L));
            return NormalizeDetectedTotalRamMb(rawMb);
        }
        catch
        {
            return FallbackTotalRamMb;
        }
    }
}
