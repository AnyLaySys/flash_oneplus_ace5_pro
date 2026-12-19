using Microsoft.UI.Xaml;
using System.Runtime.InteropServices;

namespace Flash.App;

public partial class App : Application
{
    private Window? window;
    private Mutex? instance;

    public App() => InitializeComponent();

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        instance = new Mutex(true, @"Global\PKR110_Flash", out var created);
        if (!created)
        {
            MessageBoxW(0, "已有刷机程序正在运行。", "易刷", 64);
            Exit();
            return;
        }
        window = new MainWindow();
        window.Closed += (_, _) => instance.Dispose();
        window.Activate();
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int MessageBoxW(nint owner, string text, string title, uint flags);
}
