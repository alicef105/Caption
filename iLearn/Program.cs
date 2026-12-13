using Avalonia;
using System;

namespace iLearn;

internal static class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        iLearn.Services.AppLog.Write($"Application started; version={typeof(Program).Assembly.GetName().Version}; pid={Environment.ProcessId}");
        try
        {
            BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
        }
        catch (Exception exception)
        {
            iLearn.Services.AppLog.Write("Application startup failed", exception);
            throw;
        }
    }

    public static AppBuilder BuildAvaloniaApp()
    {
        return AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .LogToTrace();
    }
}
