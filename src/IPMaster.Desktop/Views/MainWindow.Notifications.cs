using Avalonia.Interactivity;

namespace IPMaster.Desktop.Views;

/// <summary>Options → Notification Center (D-122): one window at a time.</summary>
public partial class MainWindow
{
    private NotificationCenterWindow? _notificationCenter;

    private void OnNotificationCenter(object? sender, RoutedEventArgs e)
    {
        if (Vm is null) return;
        if (_notificationCenter is { IsVisible: true })
        {
            _notificationCenter.Activate();
            return;
        }

        _notificationCenter = NotificationCenterWindow.Open(this, Vm);
    }
}
