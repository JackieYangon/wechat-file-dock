using Microsoft.UI.Composition;
using Microsoft.UI.Composition.SystemBackdrops;
using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using Microsoft.UI.System;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.UI;
using Windows.UI.ViewManagement;
using WeChatFileDock.App.Services;

namespace WeChatFileDock.App.Native;

/// <summary>Controls the desktop material only. Never changes window/content opacity.</summary>
public sealed class AcrylicService : IDisposable
{
    private readonly Window _window;
    private readonly FrameworkElement _root;
    private NeutralAcrylicBackdrop? _backdrop;
    private UISettings? _settings;
    private ThemeSettings? _themeSettings;
    private bool _themeSubscribed;
    private bool _colorsSubscribed;
    private bool _contrastSubscribed;
    private bool _useSolidBackground;
    private bool _disposed;
    private static readonly ConcurrentDictionary<string, byte> LoggedFailures = new();

    public AcrylicService(Window window, FrameworkElement root, double transparency)
    {
        _window = window;
        _root = root;
        // Establish a readable surface before any optional system/material API is used.
        SetBackground(new SolidColorBrush(GetFallbackColor()));
        try { root.ActualThemeChanged += ThemeChanged; _themeSubscribed = true; }
        catch (Exception ex) { UseSolidBackground("Theme change subscription unavailable", ex); }
        try
        {
            _settings = new UISettings();
            _settings.ColorValuesChanged += ColorsChanged;
            _colorsSubscribed = true;
        }
        catch (Exception ex) { UseSolidBackground("System color subscription unavailable", ex); }
        try
        {
            // AccessibilitySettings.HighContrastChanged requires a UWP CoreWindow.
            // ThemeSettings binds to this desktop window and observes WM_THEMECHANGED.
            _themeSettings = ThemeSettings.CreateForWindowId(window.AppWindow.Id);
            _themeSettings.Changed += HighContrastChanged;
            _contrastSubscribed = true;
        }
        catch (Exception ex) { UseSolidBackground("Desktop contrast subscription unavailable", ex); }
        try
        {
            if (!_useSolidBackground && DesktopAcrylicController.IsSupported())
            {
                _backdrop = new NeutralAcrylicBackdrop(ex => UseSolidBackground("Desktop acrylic unavailable", ex));
                window.SystemBackdrop = _backdrop;
            }
        }
        catch (Exception ex) { UseSolidBackground("Desktop acrylic unavailable", ex); }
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
        var fallback = GetFallbackColor();
        if (_backdrop is not null && !_useSolidBackground)
        {
            _backdrop.SetColors(_root.ActualTheme == ElementTheme.Dark, fallback);
            // SetColors can report a controller failure synchronously.
            SetBackground(new SolidColorBrush(_useSolidBackground ? fallback : Microsoft.UI.Colors.Transparent));
        }
        else SetBackground(new SolidColorBrush(fallback));
    }

    private Color GetFallbackColor()
    {
        var fallback = _root.ActualTheme == ElementTheme.Dark ? Color.FromArgb(255, 31, 31, 31) : Color.FromArgb(255, 247, 247, 247);
        try
        {
            // Win32 remains available if an optional WinRT settings object cannot be created.
            var contrast = new HighContrast { Size = (uint)Marshal.SizeOf<HighContrast>() };
            var highContrast = _themeSettings?.HighContrast ??
                (SystemParametersInfoW(0x0042, contrast.Size, ref contrast, 0) && (contrast.Flags & 1) != 0);
            if (highContrast)
            {
                var color = GetSysColor(5); // COLOR_WINDOW, including custom contrast palettes.
                fallback = Color.FromArgb(255, (byte)color, (byte)(color >> 8), (byte)(color >> 16));
            }
        }
        catch (Exception ex) { LogFailureOnce("Contrast color unavailable", ex); }
        return fallback;
    }

    private void UseSolidBackground(string stage, Exception error)
    {
        LogFailureOnce(stage, error);
        _useSolidBackground = true;
        if (_disposed) return;
        try { SetBackground(new SolidColorBrush(GetFallbackColor())); }
        catch (Exception ex) { LogFailureOnce("Fallback surface unavailable", ex); }
        // A controller can fail inside OnTargetConnected; detach on the next dispatcher
        // turn instead of changing SystemBackdrop reentrantly inside that callback.
        try { if (_backdrop is not null) _root.DispatcherQueue.TryEnqueue(DetachBackdrop); }
        catch (Exception ex) { LogFailureOnce("Backdrop cleanup dispatcher unavailable", ex); }
    }

    private void DetachBackdrop()
    {
        var backdrop = _backdrop;
        _backdrop = null;
        if (backdrop is null) return;
        ReleaseAtClose(() => _window.SystemBackdrop = null);
        ReleaseAtClose(backdrop.DisposeController);
    }

    internal static void LogFailureOnce(string stage, Exception error)
    {
        if (LoggedFailures.TryAdd(stage, 0)) StartupFailure.Report(error, stage + "; optional visual feature disabled", showDialog: false);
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
    private void ColorsChanged(UISettings sender, object args) => QueueThemeUpdate();
    private void HighContrastChanged(ThemeSettings sender, object args) => QueueThemeUpdate();

    private void QueueThemeUpdate()
    {
        if (_disposed) return;
        try { _root.DispatcherQueue.TryEnqueue(ApplyTheme); }
        catch (Exception ex) { LogFailureOnce("Theme update dispatcher unavailable", ex); }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_themeSubscribed) { _themeSubscribed = false; ReleaseAtClose(() => _root.ActualThemeChanged -= ThemeChanged); }
        if (_colorsSubscribed) { _colorsSubscribed = false; ReleaseAtClose(() => _settings!.ColorValuesChanged -= ColorsChanged); }
        if (_contrastSubscribed) { _contrastSubscribed = false; ReleaseAtClose(() => _themeSettings!.Changed -= HighContrastChanged); }
        _settings = null;
        _themeSettings = null;
        DetachBackdrop();
    }

    private static void ReleaseAtClose(Action cleanup)
    {
        try { cleanup(); }
        catch (Exception ex) { LogFailureOnce("Backdrop cleanup unavailable", ex); }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct HighContrast { public uint Size; public uint Flags; public nint DefaultScheme; }
    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SystemParametersInfoW(uint action, uint parameter, ref HighContrast value, uint flags);
    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern uint GetSysColor(int index);
}

/// <summary>The base class supplies dynamic activation, theme and system policy configuration.</summary>
internal sealed class NeutralAcrylicBackdrop : SystemBackdrop
{
    private DesktopAcrylicController? _controller;
    private double _transparency = 55;
    private bool _dark;
    private Color _fallback = Color.FromArgb(255, 247, 247, 247);
    private readonly Action<Exception> _onFailure;
    private bool _failed;

    public NeutralAcrylicBackdrop(Action<Exception> onFailure) => _onFailure = onFailure;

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
        if (_failed) return;
        try
        {
            base.OnTargetConnected(target, xamlRoot);
            _controller = new DesktopAcrylicController { Kind = DesktopAcrylicKind.Base };
            _controller.SetSystemBackdropConfiguration(GetDefaultSystemBackdropConfiguration(target, xamlRoot));
            if (!_controller.AddSystemBackdropTarget(target)) throw new InvalidOperationException("Desktop acrylic target was not accepted.");
            ApplyColors();
        }
        catch (Exception ex) { Fail(ex); }
    }

    private void ApplyColors()
    {
        if (_controller is null || _failed) return;
        try
        {
            _controller.TintColor = _dark ? Color.FromArgb(255, 30, 30, 30) : Color.FromArgb(255, 250, 250, 250);
            _controller.FallbackColor = _fallback;
            _controller.TintOpacity = (float)(1 - _transparency / 100);
            _controller.LuminosityOpacity = (float)(1 - _transparency * .0085);
        }
        catch (Exception ex) { Fail(ex); }
    }

    private void Fail(Exception error)
    {
        if (_failed) return;
        _failed = true;
        DisposeController();
        try { _onFailure(error); }
        catch (Exception ex) { AcrylicService.LogFailureOnce("Acrylic fallback callback failed", ex); }
    }

    protected override void OnTargetDisconnected(ICompositionSupportsSystemBackdrop target)
    {
        try { _controller?.RemoveSystemBackdropTarget(target); }
        catch (Exception ex) { AcrylicService.LogFailureOnce("Acrylic target disconnect unavailable", ex); }
        finally
        {
            DisposeController();
            try { base.OnTargetDisconnected(target); }
            catch (Exception ex) { AcrylicService.LogFailureOnce("Backdrop disconnect unavailable", ex); }
        }
    }

    public void DisposeController()
    {
        var controller = _controller;
        _controller = null;
        try { controller?.Dispose(); }
        catch (Exception ex) { AcrylicService.LogFailureOnce("Acrylic controller cleanup unavailable", ex); }
    }
}

