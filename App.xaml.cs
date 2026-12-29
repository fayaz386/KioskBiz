using System;
using System.Threading;
using System.Windows;

namespace KioskBiz;

/// <summary>
/// Interaction logic for App.xaml
/// </summary>
public partial class App : Application
{
    private static Mutex? _singleInstanceMutex;

    protected override void OnStartup(StartupEventArgs e)
    {
        // Prevent duplicate KioskBiz instances in the same Windows user session
        // (avoids WebView2 0x8007139F UserDataFolder lock collisions & duplicate Portal check-ins)
        bool createdNew;
        _singleInstanceMutex = new Mutex(true, @"Local\KioskBiz_SingleInstance_Mutex", out createdNew);
        if (!createdNew)
        {
            Shutdown();
            return;
        }

        AppDomain.CurrentDomain.UnhandledException += (s, ev) =>
        {
            WriteCrashLogSafe(ev.ExceptionObject?.ToString() ?? "Unhandled exception");
        };
        DispatcherUnhandledException += (s, ev) =>
        {
            WriteCrashLogSafe(ev.Exception.ToString());
        };
        base.OnStartup(e);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try
        {
            _singleInstanceMutex?.ReleaseMutex();
            _singleInstanceMutex?.Dispose();
        }
        catch { }
        base.OnExit(e);
    }

    private static void WriteCrashLogSafe(string text)
    {
        try
        {
            string localDir = System.IO.Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "KioskBiz");
            System.IO.Directory.CreateDirectory(localDir);
            System.IO.File.WriteAllText(System.IO.Path.Combine(localDir, "error.log"), text);
        }
        catch { }
        try
        {
            System.IO.File.WriteAllText(@"c:\KioskBiz\error.log", text);
        }
        catch { }
    }
}

