namespace FFXITextureLab.Core;

public static class BuildVariants
{
    public const string Standard2X = "palette";
    public const string Enhanced2X = "color-pop";
    public const string Standard3X = "palette-3x";
    public const string Enhanced3X = "color-pop-3x";
    public const string Standard4X = "palette-4x";
    public const string Enhanced4X = "color-pop-4x";
    public const string Standard4XSinglePass = "palette-4x-single";
    public const string Enhanced4XSinglePass = "color-pop-4x-single";
    public const string Mixed = "mixed";

    public const int DefaultScale = 4;
    public const string ScaleLabel2X = "2x — lower footprint";
    public const string ScaleLabel3X = "3x — balanced";
    public const string ScaleLabel4X = "Refined up to 4x — maximum detail; uses a lower scale where required";

    private static readonly HashSet<string> Known =
    [
        Standard2X,
        Enhanced2X,
        Standard3X,
        Enhanced3X,
        Standard4X,
        Enhanced4X,
        Standard4XSinglePass,
        Enhanced4XSinglePass,
    ];

    public static IReadOnlySet<string> All => Known;

    public static bool IsKnown(string value) => Known.Contains(value);

    public static string FromAppearance(bool enhancedColor, int scale, bool doublePassFourX = true) =>
        (enhancedColor, RequireScale(scale), doublePassFourX) switch
        {
            (false, 2, _) => Standard2X,
            (true, 2, _) => Enhanced2X,
            (false, 3, _) => Standard3X,
            (true, 3, _) => Enhanced3X,
            (false, 4, false) => Standard4XSinglePass,
            (true, 4, false) => Enhanced4XSinglePass,
            (false, 4, true) => Standard4X,
            _ => Enhanced4X,
        };

    public static int RequestedScale(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new ArgumentException("Build variant is missing.", nameof(value));
        }

        return value.ToLowerInvariant() switch
        {
            Standard2X or Enhanced2X => 2,
            Standard3X or Enhanced3X => 3,
            Standard4X or Enhanced4X or Standard4XSinglePass or Enhanced4XSinglePass => 4,
            _ => throw new ArgumentException($"Unknown build variant: {value}", nameof(value)),
        };
    }

    public static bool TryRequestedScale(string? value, out int scale)
    {
        if (!string.IsNullOrWhiteSpace(value) && IsKnown(value))
        {
            scale = RequestedScale(value);
            return true;
        }

        scale = DefaultScale;
        return false;
    }

    public static int RequireScale(int scale)
    {
        if (scale is not (2 or 3 or 4))
        {
            throw new ArgumentOutOfRangeException(nameof(scale), scale, "Appearance scale must be 2, 3, or 4.");
        }

        return scale;
    }

    public static int ParseScaleTag(object? tag)
    {
        if (tag is int value)
        {
            return RequireScale(value);
        }

        if (tag is string text && int.TryParse(text, out var parsed))
        {
            return RequireScale(parsed);
        }

        throw new ArgumentException("Appearance scale tag must be 2, 3, or 4.");
    }

    public static bool TryParseScaleTag(object? tag, out int scale)
    {
        try
        {
            scale = ParseScaleTag(tag);
            return true;
        }
        catch (Exception error) when (error is ArgumentException or ArgumentOutOfRangeException or FormatException)
        {
            scale = DefaultScale;
            return false;
        }
    }

    public static string ScaleLabel(int scale) => RequireScale(scale) switch
    {
        2 => ScaleLabel2X,
        3 => ScaleLabel3X,
        _ => ScaleLabel4X,
    };

    public static bool IsFourX(string value) =>
        IsKnown(value) && RequestedScale(value) == 4;

    public static bool IsDoublePassFourX(string value) =>
        value.Equals(Standard4X, StringComparison.OrdinalIgnoreCase) ||
        value.Equals(Enhanced4X, StringComparison.OrdinalIgnoreCase);

    public static bool IsSinglePassFourX(string value) =>
        value.Equals(Standard4XSinglePass, StringComparison.OrdinalIgnoreCase) ||
        value.Equals(Enhanced4XSinglePass, StringComparison.OrdinalIgnoreCase);

    public static bool IsThreeX(string value) =>
        IsKnown(value) && RequestedScale(value) == 3;

    public static bool IsEnhancedColor(string value) =>
        value.StartsWith(Enhanced2X, StringComparison.OrdinalIgnoreCase);

    public static string FriendlyName(string value) => value.ToLowerInvariant() switch
    {
        Enhanced2X => "2x / Enhanced Color",
        Enhanced3X => "3x / Enhanced Color",
        Enhanced4X => "4x Double / Enhanced Color",
        Enhanced4XSinglePass => "4x / Enhanced Color",
        Standard2X => "2x / Standard Color",
        Standard3X => "3x / Standard Color",
        Standard4X => "4x Double / Standard Color",
        Standard4XSinglePass => "4x / Standard Color",
        Mixed => "Mixed scale and color",
        _ => value,
    };
}
