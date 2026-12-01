namespace FFXITextureLab.Core;

// Durable build facts, never a cached compatibility verdict. Version changes require an explicit reader.
public sealed record VariantCompatibilityEvidence(int Version, string ReportSha256,
    string PolicyMode, string? PolicyProfileSha256, CompatibilityBuildFacts Facts)
{
    public static VariantCompatibilityEvidence FromReport(BuildReport report, string reportSha256) =>
        new(1, reportSha256, report.PolicyMode, report.PolicyProfileSha256,
            new(report.Status, report.SourceSha256, report.SourceSha256AfterBuild, report.SourceHashMatches,
                report.SourceRelativePath, report.Variant, report.Scale, report.Treatment,
                report.ValidationPassed, report.Validation, report.OutputSha256, report.OutputBytes));
}

public sealed record CompatibilityBuildFacts(string Status, string SourceSha256,
    string SourceSha256AfterBuild, bool SourceHashMatches, string SourceRelativePath,
    string Variant, int Scale, string Treatment,
    bool ValidationPassed, BuildValidation Validation, string OutputSha256, long OutputBytes);
