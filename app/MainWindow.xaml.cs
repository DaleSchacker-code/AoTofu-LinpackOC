using System.Runtime.InteropServices;
using LinpackOC.Services;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Graphics;

namespace LinpackOC;

public sealed partial class MainWindow : Window
{
    bool closeConfirmed;

    public MainWindow()
    {
        InitializeComponent();
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);
        AppWindow.SetIcon(Path.Combine(AppContext.BaseDirectory, "Assets", "app.ico"));
        if (!MicaController.IsSupported())
        {
            // Windows 10: no Mica, so paint a plain background instead of leaving the window black
            SystemBackdrop = null;
            RootGrid.Background = (Brush)Application.Current.Resources["SolidBackgroundFillColorBaseBrush"];
        }

        double scale = GetDpiForWindow(WinRT.Interop.WindowNative.GetWindowHandle(this)) / 96.0;
        var area = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary).WorkArea;
        int w = Math.Min((int)(1280 * scale), area.Width - 40), h = Math.Min((int)(1040 * scale), area.Height - 40);
        AppWindow.MoveAndResize(new RectInt32(area.X + (area.Width - w) / 2, area.Y + (area.Height - h) / 2, w, h));
        if (AppWindow.Presenter is OverlappedPresenter p)
        {
            p.PreferredMinimumWidth = Math.Min((int)(640 * scale), area.Width);
            p.PreferredMinimumHeight = Math.Min((int)(480 * scale), area.Height);
        }
        AppWindow.Closing += OnClosing;
        Closed += (_, _) => { Page.Stop(); Prime.Stop(); };

        Page.RunningChanged += LockTabs;
        Prime.RunningChanged += LockTabs;
        RootGrid.Loaded += (_, _) =>
        {
            var args = Environment.GetCommandLineArgs();
            ShowTab(args.Contains("--prime") || (AppState.Settings.Tab == 1 && !args.Contains("--run")));
            RecoverCrash();
        };
    }

    bool Running => Page.IsRunning || Prime.IsRunning;

    void LockTabs() => TestBar.IsEnabled = !Running;

    void ShowTab(bool prime)
    {
        (prime ? PrimeTab : LinpackTab).IsSelected = true;
        TestBar_SelectionChanged(TestBar, null!);
    }

    void TestBar_SelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        bool prime = PrimeTab.IsSelected;
        Page.Visibility = prime ? Visibility.Collapsed : Visibility.Visible;
        Prime.Visibility = prime ? Visibility.Visible : Visibility.Collapsed;
        if (AppState.Settings.Tab != (prime ? 1 : 0))
        {
            AppState.Settings.Tab = prime ? 1 : 0;
            AppState.Settings.Save();
        }
    }

    /// <summary>If the PC went down during a test, show it on the page of that test.</summary>
    void RecoverCrash()
    {
        if (AppState.History.RecoverCrash() is not { } crash) return;
        if (crash.IsPyPrime)
        {
            ShowTab(true);
            Prime.ShowCrash(crash);
        }
        else
        {
            ShowTab(false);
            Page.ShowCrash(crash);
        }
    }

    async void OnClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (!Running || closeConfirmed) return;
        args.Cancel = true;
        var dialog = new ContentDialog
        {
            XamlRoot = Content.XamlRoot, Title = "Test läuft", Content = "Möchten Sie den Test abbrechen und die Anwendung schließen? Dieser Durchlauf wird nicht gespeichert.",
            PrimaryButtonText = "Abbrechen und schließen", CloseButtonText = "Weiter testen", DefaultButton = ContentDialogButton.Close,
            RequestedTheme = ((FrameworkElement)Content).ActualTheme,
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        closeConfirmed = true;
        Page.Stop();
        Prime.Stop();
        Close();
    }

    [LibraryImport("user32.dll")]
    private static partial uint GetDpiForWindow(nint hwnd);
}
