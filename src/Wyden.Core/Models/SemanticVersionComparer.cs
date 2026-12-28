namespace Wyden.Core.Models;

public static class SemanticVersionComparer
{
    public static bool IsNewer(string? candidate, string? current) =>
        Compare(candidate, current) > 0;

    public static int Compare(string? a, string? b)
    {
        var va = Parse(a);
        var vb = Parse(b);

        var cmp = va.Major.CompareTo(vb.Major);
        if (cmp != 0) return cmp;

        cmp = va.Minor.CompareTo(vb.Minor);
        if (cmp != 0) return cmp;

        cmp = va.Patch.CompareTo(vb.Patch);
        if (cmp != 0) return cmp;

        cmp = va.Revision.CompareTo(vb.Revision);
        if (cmp != 0) return cmp;

        // Release version has higher precedence than any pre-release of the same major.minor.patch
        if (va.PreRelease.Length == 0 && vb.PreRelease.Length == 0) return 0;
        if (va.PreRelease.Length == 0) return 1;
        if (vb.PreRelease.Length == 0) return -1;

        var len = Math.Min(va.PreRelease.Length, vb.PreRelease.Length);
        for (var i = 0; i < len; i++)
        {
            var pa = va.PreRelease[i];
            var pb = vb.PreRelease[i];
            var aNum = int.TryParse(pa, out var ai);
            var bNum = int.TryParse(pb, out var bi);

            if (aNum && bNum)
                cmp = ai.CompareTo(bi);
            else if (aNum)
                cmp = -1;
            else if (bNum)
                cmp = 1;
            else
                cmp = StringComparer.OrdinalIgnoreCase.Compare(pa, pb);

            if (cmp != 0) return cmp;
        }

        return va.PreRelease.Length.CompareTo(vb.PreRelease.Length);
    }

    private readonly record struct ParsedSemVer(int Major, int Minor, int Patch, int Revision, string[] PreRelease);

    private static ParsedSemVer Parse(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return new ParsedSemVer(0, 0, 0, 0, []);

        var s = raw.Trim();
        if (s.StartsWith('v') || s.StartsWith('V'))
            s = s[1..];

        var plus = s.IndexOf('+');
        if (plus >= 0)
            s = s[..plus];

        string[] pre = [];
        var dash = s.IndexOf('-');
        if (dash >= 0)
        {
            var prePart = s[(dash + 1)..];
            s = s[..dash];
            if (!string.IsNullOrWhiteSpace(prePart))
                pre = prePart.Split('.', StringSplitOptions.RemoveEmptyEntries);
        }

        var nums = s.Split('.', StringSplitOptions.RemoveEmptyEntries);
        var major = nums.Length > 0 && int.TryParse(nums[0], out var m0) ? m0 : 0;
        var minor = nums.Length > 1 && int.TryParse(nums[1], out var m1) ? m1 : 0;
        var patch = nums.Length > 2 && int.TryParse(nums[2], out var m2) ? m2 : 0;
        var revision = nums.Length > 3 && int.TryParse(nums[3], out var m3) ? m3 : 0;

        return new ParsedSemVer(major, minor, patch, revision, pre);
    }
}
