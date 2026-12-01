namespace FFXITextureLab.Core;

public static class GpuWorkloadModes
{
    public const string FullSpeed = "full-speed";
    public const string Gaming = "gaming";

    public static bool IsKnown(string? value) => value is FullSpeed or Gaming;

    public static string RequireKnown(string? value) => IsKnown(value)
        ? value!
        : throw new ArgumentException("Choose either Full speed or Gaming mode.", nameof(value));
}
