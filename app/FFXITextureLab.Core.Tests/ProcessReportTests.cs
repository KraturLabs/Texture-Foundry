using System.Text.Json;
using FFXITextureLab.Core;
using Xunit;

namespace FFXITextureLab.Core.Tests;

public sealed class ProcessReportTests
{
    [Fact]
    public void ReadsNewGpuWorkCountsFromWorkerReport()
    {
        var report = JsonSerializer.Deserialize<ProcessReport>("""
            {
              "new_clean_count": 2,
              "new_refine_count": 3,
              "cache_hit_count": 5
            }
            """);

        Assert.NotNull(report);
        Assert.Equal(2, report.NewCleanCount);
        Assert.Equal(3, report.NewRefineCount);
        Assert.Equal(5, report.CacheHitCount);
        Assert.True(report.PerformedNewGpuWork);

        var cached = JsonSerializer.Deserialize<ProcessReport>("""
            {
              "new_clean_count": 0,
              "new_refine_count": 0,
              "cache_hit_count": 5
            }
            """);

        Assert.NotNull(cached);
        Assert.False(cached.PerformedNewGpuWork);
    }
}
