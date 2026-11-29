using Avalonia.Controls;
using IPMaster.Desktop.Views;

namespace IPMaster.Tests;

/// <summary>Audit 2026-11-29 (RT-5): does an owned window that cancels its Closing also stop its owner from closing?</summary>
public class OwnedWindowCloseTests
{
    [Fact]
    public Task An_owned_window_veto_and_the_close_reason_it_sees() => HeadlessUi.Run(() =>
    {
        var owner = new Window();
        var child = new Window();
        WindowCloseReason? reason = null;
        child.Closing += (_, e) =>
        {
            reason = e.CloseReason;
            e.Cancel = true;
        };
        owner.Show();
        child.Show(owner);
        UiDesignSystemTests.Dispatch();
        var ownerClosed = false;
        owner.Closed += (_, _) => ownerClosed = true;
        owner.Close();
        UiDesignSystemTests.Dispatch();
        // Record Avalonia's behaviour: the child sees OwnerWindowClosing, and its veto keeps the owner open.
        Assert.Equal(WindowCloseReason.OwnerWindowClosing, reason);
        Assert.False(ownerClosed);
        child.Closing += (_, e) => e.Cancel = false;
        child.Close();
        owner.Close();
    });

    [Fact]
    public Task Owned_windows_are_asked_before_the_owner_runs_its_closing_handler() => HeadlessUi.Run(() =>
    {
        // review of D-120: decides whether a tool window may drop its shutdown hook when the owner closes
        var order = new List<string>();
        var owner = new Window();
        var child = new Window();
        owner.Closing += (_, e) =>
        {
            order.Add("owner");
            e.Cancel = true; // like MainWindow: first close is cancelled while ShutdownAsync runs
        };
        child.Closing += (_, _) => order.Add("child");
        owner.Show();
        child.Show(owner);
        UiDesignSystemTests.Dispatch();
        owner.Close();
        UiDesignSystemTests.Dispatch();
        Assert.Equal(["child", "owner"], order); // children first: the hook must still be there for the owner's shutdown
    });

    [Fact]
    public Task A_window_that_vetoes_only_its_own_close_lets_the_owner_close() => HeadlessUi.Run(() =>
    {
        // the rule WinGetInstallWindow and DeviceDiscoveryWindow now follow (their cleanup runs as a shutdown hook first)
        var owner = new Window();
        var child = new Window();
        child.Closing += (_, e) => e.Cancel = Ui.VetoesOwnClose(e, busy: true);
        owner.Show();
        child.Show(owner);
        UiDesignSystemTests.Dispatch();
        child.Close();
        UiDesignSystemTests.Dispatch();
        Assert.True(child.IsVisible); // closing the busy window itself is still refused
        var ownerClosed = false;
        owner.Closed += (_, _) => ownerClosed = true;
        owner.Close();
        UiDesignSystemTests.Dispatch();
        Assert.True(ownerClosed);
    });
}
