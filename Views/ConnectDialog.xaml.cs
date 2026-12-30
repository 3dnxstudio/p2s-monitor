using System.Windows;
using P2SMonitor.Connection;
using P2SMonitor.Localization;

namespace P2SMonitor.Views;

public partial class ConnectDialog : Window
{
    private readonly PrinterSettings? previousSettings;
    private readonly PrinterPreferences? savedSettings;

    internal ConnectDialog(PrinterSettings? previous)
    {
        InitializeComponent();
        previousSettings = previous;
        savedSettings = PrinterPreferences.Load();
        PrinterAddress.Text = previous?.Address.ToString() ?? savedSettings?.Address ?? "";
        PrinterSerial.Text = previous?.Serial ?? savedSettings?.Serial ?? StudioProfile.SelectedSerial() ?? "";
        RememberCode.IsChecked = previous?.RememberCode == true || savedSettings?.GetRememberedCode() is not null;
        AllowControl.IsChecked = previous?.AllowControl ?? true;
        Loaded += (_, _) => PrinterAddress.Focus();
    }

    internal PrinterSettings? Settings { get; private set; }

    private void Connect_Click(object sender, RoutedEventArgs e)
    {
        string serial = PrinterSerial.Text.Trim().ToUpperInvariant();
        if (!PrinterSettings.TryParseAddress(PrinterAddress.Text, out var address))
        {
            InputError.Text = Localizer.Current["InvalidAddress"];
            PrinterAddress.Focus();
            return;
        }
        if (!PrinterSettings.IsSerial(serial))
        {
            InputError.Text = Localizer.Current["InvalidSerial"];
            PrinterSerial.Focus();
            return;
        }
        string code = AccessCode.Password;
        if (code.Length == 0)
        {
            code = (previousSettings?.Serial == serial ? previousSettings.AccessCode : null)
                ?? (savedSettings?.Serial == serial ? savedSettings.GetRememberedCode() : null)
                ?? StudioProfile.AccessCodeFor(serial) ?? "";
        }
        if (!PrinterSettings.IsAccessCode(code))
        {
            InputError.Text = Localizer.Current["InvalidAccessCode"];
            AccessCode.Focus();
            return;
        }

        Settings = new PrinterSettings(address!, serial, code, RememberCode.IsChecked == true, AllowControl.IsChecked == true);
        AccessCode.Clear();
        DialogResult = true;
    }
}
