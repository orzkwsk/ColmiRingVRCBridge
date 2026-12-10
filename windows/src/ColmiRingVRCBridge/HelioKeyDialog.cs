using System.IO;
using System.Security.Cryptography;
using System.Windows;
using System.Windows.Controls;
using ColmiRingVRCBridge.Models;
using ColmiRingVRCBridge.Services;

namespace ColmiRingVRCBridge;

internal static class HelioKeyDialog
{
    internal static bool Prompt(Window owner, RingDeviceCandidate device)
    {
        bool saved = HelioKeys.Has(device.BluetoothAddress);
        var panel = new StackPanel { Margin = new Thickness(16) };
        var dialog = new Window
        {
            Title = "Amazfit Helio Ring", Owner = owner, Width = 420, Content = panel,
            SizeToContent = SizeToContent.Height, ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.CenterOwner
        };
        panel.Children.Add(new TextBlock { Text = $"{device.Name}  [{device.AddressText}]" });
        panel.Children.Add(new TextBlock { Text = saved ? "AuthKey は保存済みです。変更する場合のみ入力してください。"
            : "このリングの AuthKey を入力してください（16進32桁）。", Margin = new Thickness(0, 8, 0, 4) });
        var input = new PasswordBox();
        panel.Children.Add(input);
        var error = new TextBlock { TextWrapping = TextWrapping.Wrap };
        panel.Children.Add(error);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 12, 0, 0) };
        var cancel = new Button { Content = "キャンセル", IsCancel = true, MinWidth = 76 };
        var connect = new Button { Content = "接続", IsDefault = true, MinWidth = 60, Margin = new Thickness(8, 0, 0, 0) };
        buttons.Children.Add(cancel);
        buttons.Children.Add(connect);
        panel.Children.Add(buttons);
        connect.Click += (_, _) =>
        {
            try
            {
                if (!saved || input.Password.Length > 0)
                    HelioKeys.Save(device.BluetoothAddress, HelioProtocol.ParseKey(input.Password));
                dialog.DialogResult = true;
            }
            catch (FormatException ex) { error.Text = ex.Message; }
            catch (Exception ex) when (ex is IOException or CryptographicException or UnauthorizedAccessException)
            { error.Text = "AuthKey を保存できませんでした。"; }
        };
        dialog.Loaded += (_, _) => input.Focus();
        return dialog.ShowDialog() == true;
    }
}
