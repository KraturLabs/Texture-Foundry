namespace FFXITextureLab.Core;

public enum ReviewPreviewIdentity
{
    Original,
    TwoX,
    ThreeX,
    FourX,
    FourXDoublePass,
}

public readonly record struct ReviewComparisonDescription(
    string LeftLabel,
    string RightLabel,
    ReviewPreviewIdentity LeftPreview,
    ReviewPreviewIdentity RightPreview)
{
    public int LeftScale => ReviewComparison.Scale(LeftPreview);
    public int RightScale => ReviewComparison.Scale(RightPreview);
}

public static class ReviewComparison
{
    public const string OriginalVs2X = "original-2x";
    public const string OriginalVs3X = "original-3x";
    public const string OriginalVs4XSinglePass = "original-4x-single";
    public const string OriginalVs4X = "original-4x";
    public const string TwoXVs3X = "2x-3x";
    public const string ThreeXVs4X = "3x-4x";
    public const string TwoXVs4X = "2x-4x";
    public const string FourXVsFourXDoublePass = "4x-single-4x-double";

    public static string InitialKey(int requestedScale, bool threeXAvailable, bool fourXAvailable) =>
        BuildVariants.RequireScale(requestedScale) switch
        {
            3 when threeXAvailable => OriginalVs3X,
            4 when fourXAvailable => OriginalVs4XSinglePass,
            _ => OriginalVs2X,
        };

    public static bool IsVisible(
        string key,
        bool threeXAvailable,
        bool ordinaryFourXAvailable,
        bool fourXDoublePassAvailable)
    {
        if (key is OriginalVs3X or TwoXVs3X or ThreeXVs4X && !threeXAvailable)
        {
            return false;
        }

        if (key is OriginalVs4XSinglePass or FourXVsFourXDoublePass && !ordinaryFourXAvailable)
        {
            return false;
        }

        if (key is OriginalVs4X or ThreeXVs4X or TwoXVs4X or FourXVsFourXDoublePass &&
            !fourXDoublePassAvailable)
        {
            return false;
        }

        return key is OriginalVs2X or OriginalVs3X or OriginalVs4XSinglePass or OriginalVs4X or
            TwoXVs3X or ThreeXVs4X or TwoXVs4X or FourXVsFourXDoublePass;
    }

    public static ReviewComparisonDescription Describe(
        string key,
        bool enhancedColor)
    {
        var leftName = enhancedColor ? "Enhanced Color" : "Standard Color";
        return key switch
        {
            OriginalVs2X => new("Original", $"{leftName} 2x", ReviewPreviewIdentity.Original, ReviewPreviewIdentity.TwoX),
            OriginalVs3X => new("Original", $"{leftName} 3x", ReviewPreviewIdentity.Original, ReviewPreviewIdentity.ThreeX),
            OriginalVs4XSinglePass => new("Original", $"{leftName} 4x", ReviewPreviewIdentity.Original, ReviewPreviewIdentity.FourX),
            OriginalVs4X => new("Original", $"{leftName} 4x Double", ReviewPreviewIdentity.Original, ReviewPreviewIdentity.FourXDoublePass),
            TwoXVs3X => new($"{leftName} 2x", $"{leftName} 3x", ReviewPreviewIdentity.TwoX, ReviewPreviewIdentity.ThreeX),
            ThreeXVs4X => new($"{leftName} 3x", $"{leftName} 4x Double", ReviewPreviewIdentity.ThreeX, ReviewPreviewIdentity.FourXDoublePass),
            TwoXVs4X => new($"{leftName} 2x", $"{leftName} 4x Double", ReviewPreviewIdentity.TwoX, ReviewPreviewIdentity.FourXDoublePass),
            FourXVsFourXDoublePass => new($"{leftName} 4x", $"{leftName} 4x Double", ReviewPreviewIdentity.FourX, ReviewPreviewIdentity.FourXDoublePass),
            _ => throw new ArgumentException($"Unknown review comparison: {key}", nameof(key)),
        };
    }

    public static int Scale(ReviewPreviewIdentity preview) => preview switch
    {
        ReviewPreviewIdentity.Original => 1,
        ReviewPreviewIdentity.TwoX => 2,
        ReviewPreviewIdentity.ThreeX => 3,
        ReviewPreviewIdentity.FourX or ReviewPreviewIdentity.FourXDoublePass => 4,
        _ => throw new ArgumentOutOfRangeException(nameof(preview), preview, "Unknown review preview identity."),
    };

    public static string PreviewPath(
        ReviewTexture texture,
        bool enhancedColor,
        ReviewPreviewIdentity preview) => preview switch
    {
        ReviewPreviewIdentity.Original => texture.OriginalPreview,
        ReviewPreviewIdentity.TwoX => enhancedColor ? texture.ColorPopPreview : texture.PaletteLockedPreview,
        ReviewPreviewIdentity.ThreeX => enhancedColor ? texture.ColorPop3xPreview : texture.PaletteLocked3xPreview,
        ReviewPreviewIdentity.FourX => enhancedColor ? texture.ColorPop4xSinglePreview : texture.PaletteLocked4xSinglePreview,
        ReviewPreviewIdentity.FourXDoublePass => enhancedColor ? texture.ColorPop4xPreview : texture.PaletteLocked4xPreview,
        _ => throw new ArgumentOutOfRangeException(nameof(preview), preview, "Unknown review preview identity."),
    };
}
