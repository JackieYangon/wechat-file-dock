using Microsoft.UI.Xaml;
using WeChatFileDock.App.Native;
using WeChatFileDock.App.Services;

namespace WeChatFileDock.App.Views;

public sealed partial class DockWindow : Window
{
    private readonly AppServices _services;
    private readonly AcrylicService _acrylic;
    private readonly IDisposable _displayWatcher;
    public bool AllowClose { get; set; }
    public bool IsVisible => AppWindow.IsVisible;
    public DockWindow(AppServices services)
    {
        InitializeComponent();
        _services = services;
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(DragTitleBar);
        Library.Configure(services);
        _acrylic = new AcrylicService(this, Root, services.Settings.Transparency);
        var s = services.Settings;
        WindowPlacementHelper.Restore(this, s.X, s.Y, s.Width, s.Height);
        _displayWatcher = WindowPlacementHelper.WatchDisplayChanges(this);
        ApplyAppearance();
        AppWindow.Closing += (_, e) => { SavePosition(); if (!AllowClose) { e.Cancel = true; HideDock(); } };
        // Window.Close() raises Closed without AppWindow.Closing. Capture while
        // the HWND still exists so a tray exit retains the latest placement too.
        Closed += (_, _) => { SavePosition(); _acrylic.Dispose(); _displayWatcher.Dispose(); };
    }
    public void PreviewTransparency(double value) => _acrylic.SetTransparency(value);
    public void ApplyAppearance()
    {
        _acrylic.SetTransparency(_services.Settings.Transparency);
        WindowPlacementHelper.SetAlwaysOnTop(this, _services.Settings.AlwaysOnTop);
        PinButton.IsChecked = _services.Settings.AlwaysOnTop;
    }
    public void ShowDock() { WindowPlacementHelper.ConstrainToVisibleWorkArea(this); Activate(); AppWindow.Show(); _ = Library.RefreshAsync(); }
    public void HideDock() { if (Library.IsDragging) return; SavePosition(); AppWindow.Hide(); }
    private void SavePosition()
    {
        try
        {
            var b = WindowPlacementHelper.Capture(this);
            _services.Settings.X = b.X; _services.Settings.Y = b.Y; _services.Settings.Width = b.WidthDip; _services.Settings.Height = b.HeightDip;
            SettingsStore.Save(_services.Settings);
        }
        catch (Exception ex) { Diagnostics.Write("Save placement failed", ex); }
    }
    private void PinClicked(object sender, RoutedEventArgs e) { _services.Settings.AlwaysOnTop = PinButton.IsChecked == true; ApplyAppearance(); SavePosition(); }
    private void HideClicked(object sender, RoutedEventArgs e) => HideDock();
    private void ManageClicked(object sender, RoutedEventArgs e) => ((App)Application.Current).ShowManager();
    private void SettingsClicked(object sender, RoutedEventArgs e) => ((App)Application.Current).ShowSettings();
}
