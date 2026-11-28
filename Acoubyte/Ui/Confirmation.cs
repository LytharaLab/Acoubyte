using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;

namespace Acoubyte.Ui;

internal static class Confirmation
{
    public static Task<bool> AskAsync(Window owner, string title, string description, string action)
    {
        var dialog = new Window
        {
            Title = title,
            Width = 390,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
        };
        var cancel = new Button { Content = "取消", IsCancel = true };
        var confirm = new Button { Content = action, Classes = { "danger" } };
        cancel.Click += (_, _) => dialog.Close(false);
        confirm.Click += (_, _) => dialog.Close(true);
        dialog.Content = new StackPanel
        {
            Margin = new Thickness(19),
            Spacing = 16,
            Children =
            {
                new TextBlock { Text = description, TextWrapping = Avalonia.Media.TextWrapping.Wrap },
                new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    HorizontalAlignment = HorizontalAlignment.Right,
                    Spacing = 8,
                    Children = { cancel, confirm },
                },
            },
        };
        return dialog.ShowDialog<bool>(owner);
    }
}
