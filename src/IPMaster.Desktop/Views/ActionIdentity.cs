using Avalonia;
using Avalonia.Controls;

namespace IPMaster.Desktop.Views;

/// <summary>
/// The stable action id of a menu item or toolbar button (D-128, IPM-UI-020), set in markup as
/// <c>v:ActionIdentity.Id="file.save-results"</c>. Shortcuts and toolbar visibility are stored by this id, so a label can be
/// reworded, translated or moved without losing the user's settings. Ids live in <see cref="IPMaster.Core.Configuration.ActionIds"/>.
/// </summary>
public static class ActionIdentity
{
    public static readonly AttachedProperty<string?> IdProperty = AvaloniaProperty.RegisterAttached<Control, string?>("Id", typeof(ActionIdentity));

    public static string? GetId(Control control) => control.GetValue(IdProperty);

    public static void SetId(Control control, string? value) => control.SetValue(IdProperty, value);
}
