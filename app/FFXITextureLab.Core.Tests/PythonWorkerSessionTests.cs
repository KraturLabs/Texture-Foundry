using FFXITextureLab.Core;
using Xunit;

namespace FFXITextureLab.Core.Tests;

public sealed class PythonWorkerSessionTests
{
    [Fact]
    public async Task EnhancementProcessSessionHasOneExplicitOwnerAndCanBeReopened()
    {
        var worker = new PythonWorker(Path.GetTempPath());
        var first = worker.BeginEnhancementProcessSession();

        Assert.Throws<InvalidOperationException>(() => worker.BeginEnhancementProcessSession());

        await first.DisposeAsync();
        await using var second = worker.BeginEnhancementProcessSession();
    }
}
