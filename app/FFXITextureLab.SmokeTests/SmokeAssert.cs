namespace FFXITextureLab.SmokeTests;

internal static class SmokeAssert
{
    public static void That(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }
}
