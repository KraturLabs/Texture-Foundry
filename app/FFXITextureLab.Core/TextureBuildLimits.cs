namespace FFXITextureLab.Core;

public static class TextureBuildLimits
{
    public const long MaxDatBlockBytes = 8_388_592;
    private const long ImageBlockHeaderBytes = 85;
    private const long BlockAlignment = 16;

    public static bool SupportsFourX(int sourceWidth, int sourceHeight, string textureFormat) =>
        ReplacementFits(sourceWidth, sourceHeight, textureFormat, 4);

    public static bool SupportsThreeX(int sourceWidth, int sourceHeight, string textureFormat) =>
        ReplacementFits(sourceWidth, sourceHeight, textureFormat, 3);

    public static bool SupportsScale(int sourceWidth, int sourceHeight, string textureFormat, int scale) =>
        ReplacementFits(sourceWidth, sourceHeight, textureFormat, BuildVariants.RequireScale(scale));

    public static bool ReplacementFits(int sourceWidth, int sourceHeight, string textureFormat, int scale)
    {
        if (sourceWidth <= 0 || sourceHeight <= 0 || scale <= 0)
        {
            return false;
        }
        var width = checked((long)sourceWidth * scale);
        var height = checked((long)sourceHeight * scale);
        if (width / 64 > byte.MaxValue)
        {
            return false;
        }
        var blockBytes = textureFormat.ToUpperInvariant() switch
        {
            "DXT1" => 8L,
            "DXT3" => 16L,
            _ => 0L,
        };
        if (blockBytes == 0)
        {
            return false;
        }
        var payloadBytes = ((width + 3) / 4) * ((height + 3) / 4) * blockBytes;
        var unalignedBytes = ImageBlockHeaderBytes + payloadBytes;
        var alignedBytes = ((unalignedBytes + BlockAlignment - 1) / BlockAlignment) * BlockAlignment;
        return alignedBytes <= MaxDatBlockBytes;
    }
}
