using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using Brush = System.Windows.Media.Brush;
using Button = System.Windows.Controls.Button;
using CheckBox = System.Windows.Controls.CheckBox;
using Color = System.Windows.Media.Color;
using HorizontalAlignment = System.Windows.HorizontalAlignment;
using Orientation = System.Windows.Controls.Orientation;

namespace LiquidDock;

/// <summary>The settings. Every change shows on the dock at once. Runs on its own thread.</summary>
public partial class SettingsWindow : Window
{
    private static SettingsWindow? _open;
    private static readonly Lock OpenLock = new();

    private readonly DockApp _app;
    private bool _loading;
    private readonly List<Action> _refresh = [];

    /// <summary>Shows the window, or brings the open one to the front.</summary>
    internal static void Open(DockApp app)
    {
        lock (OpenLock)
        {
            if (_open is { } w)
            {
                w.Dispatcher.BeginInvoke(() => { if (w.WindowState == WindowState.Minimized) w.WindowState = WindowState.Normal; w.Activate(); });
                return;
            }
            var ready = new ManualResetEventSlim();
            var thread = new Thread(() =>
            {
                try
                {
                    var window = new SettingsWindow(app);
                    _open = window;
                    ready.Set();
                    window.Closed += (_, _) => { lock (OpenLock) _open = null; Dispatcher.CurrentDispatcher.BeginInvokeShutdown(DispatcherPriority.Background); };
                    window.Show();
                    window.Activate();
                    Dispatcher.Run();
                }
                catch (Exception e) { _open = null; ready.Set(); Program.LogError(e); }
            }) { IsBackground = true, Name = "Settings" };
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            ready.Wait(5000);
        }
    }

    private SettingsWindow(DockApp app)
    {
        _app = app;
        ApplyTheme();
        InitializeComponent();
        MaxHeight = SystemParameters.WorkArea.Height;

        var s = app.Settings;
        Group("Size",
            Slide("Icon size", GlassStyle.MinIcon, GlassStyle.MaxIcon, 2, () => s.IconSize, v => app.Change(x => x.IconSize = v), v => $"{v:0} px"),
            Slide("Magnification", 1, 2, 0.05f, () => s.Magnify, v => app.Change(x => x.Magnify = v), v => v <= 1.01f ? "Off" : $"{v:0.00}×"));
        Group("Windows",
            Toggle("Genie effect", "Windows pour into their icon when minimized", () => s.Genie, v => app.Change(x => x.Genie = v)),
            Slide("Gap when maximized", 0, WindowGaps.Max, 2, () => s.Gap, v => app.Change(x => x.Gap = v), v => v < 1 ? "None" : $"{v:0} px"),
            Toggle("Round corners of maximized windows", null, () => s.RoundCorners, v => app.Change(x => x.RoundCorners = v)),
            Toggle("Glass behind the window in use", "Prototype: an edge that stands out from the app and its background", () => s.Plate, v => app.Change(x => x.Plate = v)));
        var behavior = new List<FrameworkElement>
        {
            Toggle("Hide automatically", "Slides away until the pointer rests on the bottom edge", () => s.AutoHide, v => app.Change(x => x.AutoHide = v)),
        };
        if (Native.Screens().Count > 1)
            behavior.Add(Toggle("Show on every screen", null, () => s.AllScreens, v => app.Change(x => x.AllScreens = v)));
        behavior.Add(Toggle("Replace the Windows taskbar", "The taskbar comes back when the dock quits", () => s.ReplaceTaskbar, v => app.Change(x => x.ReplaceTaskbar = v)));
        behavior.Add(Toggle("Start when I sign in", null, () => Autostart.On, v => Autostart.On = v));
        Group("Behavior", [.. behavior]);
        Group("Glass",
            Toggle("Show live windows through the glass", "When off, only the wallpaper shows through", () => s.Live, v => app.Change(x => x.Live = v)),
            Slide("Frost", 0, 12, 0.5f, () => s.Frost, v => app.Change(x => x.Frost = v), v => v < 1.5f ? "Clear" : v < 5 ? "Light" : v < 9 ? "Medium" : "Heavy"));

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 4, 0, 0) };
        buttons.Children.Add(Action("Restore defaults", RestoreDefaults));
        var quit = Action("Quit dock", () => { app.Quit(); Close(); });
        quit.Margin = new Thickness(10, 0, 0, 0);
        buttons.Children.Add(quit);
        Body.Children.Add(buttons);

        Refresh();
        Activated += (_, _) => Refresh(); // the dock's own menu can change things too
    }

    private void RestoreDefaults()
    {
        var d = new Settings();
        _app.Change(x =>
        {
            (x.IconSize, x.Magnify, x.Frost, x.Gap) = (d.IconSize, d.Magnify, d.Frost, d.Gap);
            (x.Genie, x.RoundCorners, x.AutoHide, x.Live, x.Plate) = (d.Genie, d.RoundCorners, d.AutoHide, d.Live, d.Plate);
            (x.AllScreens, x.ReplaceTaskbar) = (d.AllScreens, d.ReplaceTaskbar);
        });
        Dispatcher.BeginInvoke(Refresh, DispatcherPriority.Background);
        var later = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        later.Tick += (_, _) => { later.Stop(); Refresh(); };
        later.Start();
    }

    private void Refresh()
    {
        _loading = true;
        foreach (var r in _refresh) r();
        _loading = false;
    }

    // ---- Building blocks ----

    private void Group(string title, params FrameworkElement[] rows)
    {
        var heading = new TextBlock { Text = title, FontWeight = FontWeights.SemiBold, FontSize = 13, Margin = new Thickness(4, 0, 0, 8) };
        heading.SetResourceReference(TextBlock.ForegroundProperty, "Quiet");
        AutomationProperties.SetHeadingLevel(heading, AutomationHeadingLevel.Level1);
        Body.Children.Add(heading);

        var stack = new StackPanel();
        for (int i = 0; i < rows.Length; i++)
        {
            if (i > 0)
            {
                var line = new Border { Height = 1, Margin = new Thickness(16, 0, 0, 0) };
                line.SetResourceReference(Border.BackgroundProperty, "Line");
                stack.Children.Add(line);
            }
            stack.Children.Add(rows[i]);
        }
        var card = new Border { CornerRadius = new CornerRadius(12), Child = stack, Margin = new Thickness(0, 0, 0, 22), BorderThickness = new Thickness(1) };
        card.SetResourceReference(Border.BackgroundProperty, "Card");
        card.SetResourceReference(Border.BorderBrushProperty, "Line");
        Body.Children.Add(card);
    }

    private static Grid Row(string title, string? note, FrameworkElement control, GridLength width)
    {
        var grid = new Grid { Margin = new Thickness(16, 0, 16, 0), MinHeight = 52 };
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = width });
        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 9, 16, 9) };
        text.Children.Add(new TextBlock { Text = title });
        if (note is not null)
        {
            var small = new TextBlock { Text = note, FontSize = 12, Margin = new Thickness(0, 2, 0, 0), TextWrapping = TextWrapping.Wrap };
            small.SetResourceReference(TextBlock.ForegroundProperty, "Quiet");
            text.Children.Add(small);
        }
        Grid.SetColumn(control, 1);
        grid.Children.Add(text);
        grid.Children.Add(control);
        AutomationProperties.SetName(control, title);
        if (note is not null) AutomationProperties.SetHelpText(control, note);
        return grid;
    }

    private Grid Toggle(string title, string? note, Func<bool> get, Action<bool> set)
    {
        var box = new CheckBox { Style = (Style)FindResource("Switch") };
        void Changed(object o, RoutedEventArgs e) { if (!_loading) set(box.IsChecked == true); }
        box.Checked += Changed;
        box.Unchecked += Changed;
        _refresh.Add(() => box.IsChecked = get());
        var row = Row(title, note, box, GridLength.Auto);
        // The whole row is the target.
        row.Background = System.Windows.Media.Brushes.Transparent;
        row.MouseLeftButtonUp += (_, e) => { if (e.OriginalSource is DependencyObject d && !box.IsAncestorOf(d)) box.IsChecked = box.IsChecked != true; };
        return row;
    }

    private Grid Slide(string title, float min, float max, float step, Func<float> get, Action<float> set, Func<float, string> show)
    {
        var slider = new Slider
        {
            Style = (Style)FindResource("Range"), Minimum = min, Maximum = max, SmallChange = step, LargeChange = step * 4,
            TickFrequency = step, IsSnapToTickEnabled = true,
        };
        var value = new TextBlock { Width = 62, TextAlignment = TextAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
        value.SetResourceReference(TextBlock.ForegroundProperty, "Quiet");
        var panel = new DockPanel();
        DockPanel.SetDock(value, Dock.Right);
        panel.Children.Add(value);
        panel.Children.Add(slider);
        slider.ValueChanged += (_, e) =>
        {
            value.Text = show((float)e.NewValue);
            if (!_loading) set((float)e.NewValue);
        };
        _refresh.Add(() => { slider.Value = get(); value.Text = show((float)slider.Value); });
        var row = Row(title, null, panel, new GridLength(260));
        AutomationProperties.SetName(slider, title);
        return row;
    }

    private Button Action(string text, Action act)
    {
        var b = new Button { Content = text, Style = (Style)FindResource("Plain") };
        b.Click += (_, _) => act();
        return b;
    }

    // ---- Light and dark ----

    private void ApplyTheme()
    {
        using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
        bool dark = key?.GetValue("AppsUseLightTheme") is 0;
        void Set(string name, byte r, byte g, byte b, byte a = 255) => Resources[name] = Frozen(Color.FromArgb(a, r, g, b));
        if (dark)
        {
            Set("Page", 24, 24, 27); Set("Card", 37, 37, 41); Set("Hover", 50, 50, 55); Set("Line", 255, 255, 255, 20);
            Set("Ink", 245, 245, 247); Set("Quiet", 160, 160, 168); Set("Track", 84, 84, 92); Set("Accent", 62, 124, 255);
        }
        else
        {
            Set("Page", 243, 243, 246); Set("Card", 255, 255, 255); Set("Hover", 246, 246, 249); Set("Line", 0, 0, 0, 22);
            Set("Ink", 28, 28, 32); Set("Quiet", 98, 98, 106); Set("Track", 209, 209, 216); Set("Accent", 36, 98, 235);
        }
        SourceInitialized += (_, _) =>
        {
            nint hwnd = new WindowInteropHelper(this).Handle;
            int on = dark ? 1 : 0, caption = dark ? 0x1B1818 : 0xF6F3F3, text = dark ? 0xF7F5F5 : 0x201C1C; // 0xBBGGRR
            DwmSetWindowAttribute(hwnd, 20 /* USE_IMMERSIVE_DARK_MODE */, ref on, 4);
            DwmSetWindowAttribute(hwnd, 35 /* CAPTION_COLOR */, ref caption, 4); // one piece with the window
            DwmSetWindowAttribute(hwnd, 36 /* TEXT_COLOR */, ref text, 4);
        };
    }

    private static Brush Frozen(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }

    [DllImport("dwmapi")] private static extern int DwmSetWindowAttribute(nint hwnd, int attr, ref int value, int size);
}
