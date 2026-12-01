using Microsoft.UI.Composition;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.UI;
using Windows.UI.ViewManagement;

namespace WeChatFileDock.App.Native;

/// <summary>Controls the desktop material only. Never changes window/content opacity.</summary>
public sealed class AcrylicService : IDisposable
{
    private readonly Window _window;
    private readonly FrameworkElement _root;
    private readonly NeutralAcrylicBackdrop? _backdrop;
    private readonly UISettings _settings = new();
    private readonly AccessibilitySettings _accessibility = new();
    private bool _disposed;

    public AcrylicService(Window window, FrameworkElement root, double transparency)
    {
        _window = window;
        _root = root;
        if (DesktopAcrylicController.IsSupported())
        {
            _backdrop = new NeutralAcrylicBackdrop();
            window.SystemBackdrop = _backdrop;
        }
        root.ActualThemeChanged += ThemeChanged;
        _settings.ColorValuesChanged += ColorsChanged;
        _accessibility.HighContrastChanged += HighContrastChanged;
        SetTransparency(transparency);
    }

    /// <summary>0 = opaque neutral tint; 100 = maximum desktop translucency with blur.</summary>
    public void SetTransparency(double value)
    {
        if (_disposed) return;
        if (_backdrop is not null) _backdrop.Transparency = Math.Clamp(value, 0, 100);
        ApplyTheme();
    }

    private void ApplyTheme()
    {
        if (_disposed) return;
        var dark = _root.ActualTheme == ElementTheme.Dark;
        var fallback = _accessibility.HighContrast
            ? _settings.GetColorValue(UIColorType.Background)
            : dark ? Color.FromArgb(255, 31, 31, 31) : Color.FromArgb(255, 247, 247, 247);
        if (_backdrop is not null)
        {
            _backdrop.SetColors(dark, fallback);
            SetBackground(new SolidColorBrush(Microsoft.UI.Colors.Transparent));
        }
        else SetBackground(new SolidColorBrush(fallback));
    }

    private void SetBackground(Brush brush)
    {
        switch (_root)
        {
            case Panel panel: panel.Background = brush; break;
            case Border border: border.Background = brush; break;
            case Control control: control.Background = brush; break;
        }
    }

    private void ThemeChanged(FrameworkElement sender, object args) => ApplyTheme();
    private void ColorsChanged(UISettings sender, object args) => _root.DispatcherQueue.TryEnqueue(ApplyTheme);
    private void HighContrastChanged(AccessibilitySettings sender, object args) => _root.DispatcherQueue.TryEnqueue(ApplyTheme);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try
        {
            ReleaseAtClose(() => _root.ActualThemeChanged -= ThemeChanged);
            ReleaseAtClose(() => _settings.ColorValuesChanged -= ColorsChanged);
            ReleaseAtClose(() => _accessibility.HighContrastChanged -= HighContrastChanged);
            // Window.Closed can arrive after the native target has gone away.
            ReleaseAtClose(() => _window.SystemBackdrop = null);
        }
        finally
        {
            ReleaseAtClose(() => _backdrop?.DisposeController());
        }
    }

    private static void ReleaseAtClose(Action cleanup)
    {
        try { cleanup(); }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or InvalidOperationException)
        {
            System.Diagnostics.Trace.TraceWarning("Backdrop target already closed: {0}", ex.Message);
        }
    }
}

/// <summary>The base class supplies dynamic activation, theme and system policy configuration.</summary>
internal sealed class NeutralAcrylicBackdrop : SystemBackdrop
{
    private DesktopAcrylicController? _controller;
    private double _transparency = 55;
    private bool _dark;
    private Color _fallback = Color.FromArgb(255, 247, 247, 247);

    public double Transparency
    {
        get => _transparency;
        set { _transparency = value; ApplyColors(); }
    }

    public void SetColors(bool dark, Color fallback)
    {
        _dark = dark;
        _fallback = fallback;
        ApplyColors();
    }

    protected override void OnTargetConnected(ICompositionSupportsSystemBackdrop target, XamlRoot xamlRoot)
    {
        base.OnTargetConnected(target, xamlRoot);
        _controller = new DesktopAcrylicController { Kind = DesktopAcrylicKind.Base };
        _controller.SetSystemBackdropConfiguration(GetDefaultSystemBackdropConfiguration(target, xamlRoot));
        _controller.AddSystemBackdropTarget(target);
        ApplyColors();
    }

    private void ApplyColors()
    {
        if (_controller is null) return;
        _controller.TintColor = _dark ? Color.FromArgb(255, 30, 30, 30) : Color.FromArgb(255, 250, 250, 250);
        _controller.FallbackColor = _fallback;
        _controller.TintOpacity = (float)(1 - _transparency / 100);
        _controller.LuminosityOpacity = (float)(1 - _transparency * .0085);
    }

    protected override void OnTargetDisconnected(ICompositionSupportsSystemBackdrop target)
    {
        _controller?.RemoveSystemBackdropTarget(target);
        DisposeController();
        base.OnTargetDisconnected(target);
    }

    public void DisposeController()
    {
        var controller = _controller;
        _controller = null;
        controller?.Dispose();
    }
}

