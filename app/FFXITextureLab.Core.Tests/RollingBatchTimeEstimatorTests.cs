using FFXITextureLab.Core;
using Xunit;

namespace FFXITextureLab.Core.Tests;

public sealed class RollingBatchTimeEstimatorTests
{
    [Fact]
    public void HidesNumericEstimateUntilWarmupCompletes()
    {
        var estimator = new RollingBatchTimeEstimator(500, 250, TimeSpan.FromSeconds(10));

        Assert.Null(estimator.Estimate(TimeSpan.Zero, 0, 36_088));
        Assert.Null(estimator.Estimate(TimeSpan.FromMinutes(10), 499, 35_589));
    }

    [Fact]
    public void RecentWindowExcludesAPathologicallySlowStartup()
    {
        var estimator = new RollingBatchTimeEstimator(500, 250, TimeSpan.FromSeconds(10));
        estimator.Estimate(TimeSpan.Zero, 0, 36_088);
        estimator.Estimate(TimeSpan.FromMinutes(10), 250, 35_838);

        var estimate = estimator.Estimate(TimeSpan.FromSeconds(612.5), 500, 35_588);

        Assert.NotNull(estimate);
        Assert.InRange(estimate.Value.TotalMinutes, 29.5, 30.0);
    }

    [Fact]
    public void DuplicateProgressEventsDoNotDistortTheRate()
    {
        var estimator = new RollingBatchTimeEstimator(4, 2, TimeSpan.Zero);
        estimator.Estimate(TimeSpan.Zero, 0, 10);
        estimator.Estimate(TimeSpan.FromSeconds(1), 2, 8);
        estimator.Estimate(TimeSpan.FromSeconds(8), 2, 8);

        var estimate = estimator.Estimate(TimeSpan.FromSeconds(2), 4, 6);

        Assert.Equal(TimeSpan.FromSeconds(3), estimate);
    }

    [Fact]
    public void CompletedBatchTimingProjectsObservedDurableRate()
    {
        var estimator = new RollingBatchTimeEstimator(16, 16, TimeSpan.Zero);
        estimator.Estimate(TimeSpan.Zero, 0, 26_249);

        var estimate = estimator.Estimate(TimeSpan.FromMinutes(14), 16, 26_233);

        Assert.NotNull(estimate);
        Assert.InRange(estimate.Value.TotalDays, 15.9, 16.0);
    }

    [Fact]
    public void FinishedBatchReturnsZero()
    {
        var estimator = new RollingBatchTimeEstimator(10, 5, TimeSpan.FromSeconds(2));

        Assert.Equal(TimeSpan.Zero, estimator.Estimate(TimeSpan.FromSeconds(1), 1, 0));
    }
}
