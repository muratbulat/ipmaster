using IPMaster.Desktop.Views;

namespace IPMaster.Tests;

/// <summary>Audit 2026-11-29 (RT-2): a button action that throws must not escape the async-void Click handler.</summary>
public class UiButtonGuardTests
{
    [Fact]
    public async Task A_cancelled_action_is_not_reported()
    {
        Exception? reported = null;
        await Ui.Guarded(() => throw new OperationCanceledException(), ex =>
        {
            reported = ex;
            return Task.CompletedTask;
        });
        Assert.Null(reported);
    }

    [Fact]
    public async Task A_failing_action_is_reported_instead_of_thrown()
    {
        Exception? reported = null;
        await Ui.Guarded(async () =>
        {
            await Task.Yield();
            throw new InvalidOperationException("boom");
        }, ex =>
        {
            reported = ex;
            return Task.CompletedTask;
        });
        Assert.Equal("boom", Assert.IsType<InvalidOperationException>(reported).Message);
    }

    [Fact]
    public async Task A_timeout_is_reported_not_ignored()
    {
        Exception? reported = null;
        await Ui.Guarded(() => throw new TaskCanceledException("timed out", new TimeoutException()), ex =>
        {
            reported = ex;
            return Task.CompletedTask;
        });
        Assert.IsType<TaskCanceledException>(reported);
    }

    [Fact]
    public async Task A_report_that_fails_does_not_escape()
    {
        // e.g. the dialog cannot open because its window closed meanwhile
        await Ui.Guarded(() => throw new InvalidOperationException("boom"), _ => throw new InvalidOperationException("no owner"));
    }
}
