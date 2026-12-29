using System.Windows;
using P2SMonitor.Localization;

namespace P2SMonitor;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        Localizer.Current.LoadPreference();
        base.OnStartup(e);
    }
}
