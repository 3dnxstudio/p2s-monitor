using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using P2SMonitor.Camera;
using P2SMonitor.Localization;
using P2SMonitor.Telemetry;
using Screen = System.Windows.Forms.Screen;

namespace P2SMonitor;

public partial class MainWindow : Window
{
    private static Localizer Text => Localizer.Current;
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private readonly DemoPlayback demo = new();
    private readonly ImageSource[] demoFrames;
    private Rectangle? windowedBounds;
    private bool incompleteProfile;

    public MainWindow()
    {
        InitializeComponent();
        demoFrames =
        [
            (ImageSource)FindResource("CameraRight"),
            (ImageSource)FindResource("CameraLeft")
        ];
        PrintPanel.ActionRequested += async action => await SendActionAsync(action, ConfirmAction);
        timer.Tick += (_, _) => Tick();
        Loaded += Window_Loaded;
        Closed += (_, _) =>
        {
            timer.Stop();
            telemetryStop?.Cancel();
            cameraStop?.Cancel();
            SetNotifications(false);
        };
        ShowDemo();
        timer.Start();
    }

    private IntPtr Handle => new WindowInteropHelper(this).Handle;

    private async void Window_Loaded(object sender, RoutedEventArgs e)
    {
        Loaded -= Window_Loaded;
        UpdateDisplayButton();
        var arguments = Environment.GetCommandLineArgs().Skip(1).ToArray();
        if (arguments.Contains("--xeneon") && FindXeneon() is { } display)
            EnterFullscreen(display);
        if (!arguments.Contains("--demo"))
            await ResumeMonitoringAsync(arguments);
    }

    private void Window_SizeChanged(object sender, SizeChangedEventArgs e) => UpdateDashboardLayout(e.NewSize);

    private void UpdateDashboardLayout(System.Windows.Size size)
    {
        if (Dashboard is null || PrintPanel is null || size.Height <= 0 || size.Width <= 0)
            return;

        double aspect = size.Width / size.Height;
        bool wide = aspect >= 2.45;
        double height = Math.Max(535, 1000 / aspect);
        Dashboard.Width = height * aspect;
        Dashboard.Height = height;
        PrintPanel.IsWide = wide;
        if (wide)
            SetWideCameraWidth(CameraPanel.ActualHeight);
        else
            CameraColumn.Width = new GridLength(1.05, GridUnitType.Star);
    }

    private void CameraPanel_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (e.HeightChanged && PrintPanel is { IsWide: true })
            SetWideCameraWidth(e.NewSize.Height);
    }

    private void SetWideCameraWidth(double panelHeight)
    {
        var padding = CameraPanel.Padding;
        var border = CameraPanel.BorderThickness;
        double videoHeight = panelHeight - padding.Top - padding.Bottom - border.Top - border.Bottom;
        if (videoHeight <= 0) return;

        double videoWidth = videoHeight * LiveCamera.Width / LiveCamera.Height;
        CameraColumn.Width = new GridLength(videoWidth + padding.Left + padding.Right + border.Left + border.Right);
    }

    private static Screen? FindXeneon() => Screen.AllScreens.FirstOrDefault(display =>
        !display.Primary && display.Bounds.Width == 2560 && display.Bounds.Height == 720);

    private void UpdateDisplayButton() => XeneonButton.Visibility =
        windowedBounds is null && FindXeneon() is not null ? Visibility.Visible : Visibility.Collapsed;

    private void Xeneon_Click(object sender, RoutedEventArgs e)
    {
        if (FindXeneon() is { } display) EnterFullscreen(display);
    }

    private void ShowDemo()
    {
        demo.Restart();
        CameraButton.Visibility = Visibility.Collapsed;
        CameraNotice.Visibility = Visibility.Collapsed;
        CameraLiveDot.Visibility = Visibility.Collapsed;
        CameraClock.Visibility = Visibility.Visible;
        CameraView.Stretch = Stretch.UniformToFill;
        RefreshLanguage();
    }

    private void RefreshLanguage()
    {
        bool live = telemetryStop is not null;
        ModeLabel.Text = Text[live ? "LocalMode" : "DemoMode"];
        Title = $"P2S Monitor — {ModeLabel.Text}";
        ConnectButton.Content = Text[live ? "Connection" : "ConnectPrinter"];
        LanguageButton.Content = Text.LanguageCode.ToUpperInvariant();
        EnglishMenu.IsChecked = Text.LanguageCode == "en";
        FrenchMenu.IsChecked = Text.LanguageCode == "fr";
        RefreshFullscreenText();

        if (live)
        {
            PrintPanel.Render(lastSnapshot, stale: telemetryStale && lastSnapshot is not null);
            RefreshActivity();
            RefreshCameraText();
            RefreshActionButtons();
        }
        else
        {
            CameraBadge.Text = Text["DemoCamera"];
            SetActivity(incompleteProfile ? Text["IncompleteProfile"] : Text.Format("DemoActivity", DemoPlayback.Speed));
            RenderDemo();
        }
    }

    private void Language_Click(object sender, RoutedEventArgs e)
    {
        var menu = LanguageButton.ContextMenu;
        menu.PlacementTarget = LanguageButton;
        menu.IsOpen = true;
    }

    private void SelectLanguage_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { Tag: string language })
        {
            Text.Select(language, remember: true);
            RefreshLanguage();
        }
    }

    private void Tick()
    {
        if (telemetryStop is not null)
        {
            if (lastSnapshot is { } snapshot && !telemetryStale &&
                DateTimeOffset.Now - snapshot.ReceivedAt > TimeSpan.FromSeconds(20))
            {
                telemetryStale = true;
                PrintPanel.Render(snapshot, stale: true);
                RefreshActivity();
                RefreshActionButtons();
            }
            return;
        }
        RenderDemo();
    }

    private void RenderDemo()
    {
        var (snapshot, remaining, frame) = demo.Sample();
        snapshot = snapshot with { Job = Text["DemoJob"] };
        PrintPanel.Render(snapshot, simulatedRemaining: snapshot.State == PrintState.Canceled ? null : remaining);
        demoJournal.Observe(snapshot);
        RefreshActionButtons(snapshot);
        var source = demoFrames[frame];
        if (!ReferenceEquals(CameraView.ImageSource, source)) CameraView.ImageSource = source;
        CameraView.Opacity = snapshot.LightOn == false ? 0.35 : 1;
        CameraTime.Text = snapshot.ReceivedAt.ToLocalTime().ToString("HH:mm:ss", Text.Culture);
        if (snapshot.State == PrintState.Finished) demo.Stop();
    }

    private void EnterFullscreen(Screen screen)
    {
        if (!GetWindowRect(Handle, out var rectangle))
            return;

        windowedBounds = Rectangle.FromLTRB(rectangle.Left, rectangle.Top, rectangle.Right, rectangle.Bottom);
        ResizeMode = ResizeMode.NoResize;
        Topmost = true;
        SetBounds(screen.Bounds);
        RefreshFullscreenText();
    }

    private void LeaveFullscreen()
    {
        if (windowedBounds is not { } bounds)
            return;

        Topmost = false;
        ResizeMode = ResizeMode.CanResize;
        SetBounds(bounds);
        windowedBounds = null;
        RefreshFullscreenText();
    }

    private void RefreshFullscreenText()
    {
        string label = Text[windowedBounds.HasValue ? "ExitFullscreen" : "Fullscreen"];
        FullscreenButton.ToolTip = label + " (F11)";
        UpdateDisplayButton();
        System.Windows.Automation.AutomationProperties.SetName(FullscreenButton, label);
    }

    private void SetBounds(Rectangle bounds)
    {
        const uint noZOrderOrActivation = 0x0014;
        SetWindowPos(Handle, IntPtr.Zero, bounds.X, bounds.Y,
                     bounds.Width, bounds.Height, noZOrderOrActivation);
    }

    private void ToggleFullscreen()
    {
        if (windowedBounds is null)
            EnterFullscreen(Screen.FromHandle(Handle));
        else
            LeaveFullscreen();
    }

    private void Window_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.F11)
        {
            if (!e.IsRepeat)
                ToggleFullscreen();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape && windowedBounds.HasValue)
        {
            LeaveFullscreen();
            e.Handled = true;
        }
    }

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (windowedBounds is null && e.LeftButton == MouseButtonState.Pressed)
            DragMove();
    }

    private void Fullscreen_Click(object sender, RoutedEventArgs e) => ToggleFullscreen();

    private void Minimize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(IntPtr window, out NativeRect rectangle);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(IntPtr window, IntPtr insertAfter, int x, int y,
                                            int width, int height, uint flags);
}
