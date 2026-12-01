using FFXITextureLab.Core;

namespace FFXITextureLab.Core.Tests;

internal static class SavedVariantTestEvidence
{
    public static string PolicyIdentity
    {
        get
        {
            var fixture = Path.Combine(
                ProjectLocator.FindProjectRoot(), "tests", "fixtures", "policy_identity_default.json");
            using var document = System.Text.Json.JsonDocument.Parse(File.ReadAllText(fixture));
            return document.RootElement.GetProperty("effective_policy_sha256").GetString()!;
        }
    }
}
