using Samples;

namespace UniversalCommandStack.Tests;

public sealed class UsageTests
{
    [Fact]
    public async Task Documented_samples_produce_their_expected_values()
    {
        Assert.Equal(1, GettingStarted.SyncUndoRedo());
        Assert.Equal(1, await GettingStarted.AsyncUndoRedo());
        Assert.Equal(111, await GettingStarted.MixedBatch());
        Assert.Equal(111, await GettingStarted.NestedBatch());
        await GettingStarted.BusyRejection();
        GettingStarted.FailedExecuteIsNotRecorded();
        await GettingStarted.CancelledExecuteIsNotRecorded();
        GettingStarted.HistoryLimitDropsTheOldestUndo();
        await GettingStarted.QueueWaitsForTheBusyCommand();
        GettingStarted.NewExecuteDropsRedo();
    }
}
