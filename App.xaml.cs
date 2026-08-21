using System.Configuration;
using System.Data;
using System.Windows;

namespace KioskBiz;

/// <summary>
/// Interaction logic for App.xaml
/// </summary>
public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        AppDomain.CurrentDomain.UnhandledException += (s, ev) =>
        {
            System.IO.File.WriteAllText("c:\\KioskBiz\\error.log", ev.ExceptionObject.ToString());
        };
        DispatcherUnhandledException += (s, ev) =>
        {
            System.IO.File.WriteAllText("c:\\KioskBiz\\error.log", ev.Exception.ToString());
        };
        base.OnStartup(e);
    }
}

