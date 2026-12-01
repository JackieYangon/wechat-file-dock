using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using WeChatFileDock.App.Native;
using WeChatFileDock.App.Services;

namespace WeChatFileDock.App.Views;
public sealed class ManagerWindow : Window
{
    private readonly AcrylicService _acrylic;
    public LibraryControl Library { get; }
    public ManagerWindow(AppServices services)
    {
        Title = "文件管理 · 微信文件坞";
        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition());
        var header = new StackPanel { Margin = new Thickness(24, 22, 24, 12), Spacing = 6 };
        header.Children.Add(new TextBlock { Text = "已经归档，随时取用。", FontSize = 26, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
        header.Children.Add(new TextBlock { Text = "双击打开 · 选择后拖出或 Ctrl+C 复制 · 右键管理副本", Opacity = .65 });
        root.Children.Add(header);
        Library = new LibraryControl(); Library.Configure(services, true); Grid.SetRow(Library, 1); root.Children.Add(Library);
        Content = root;
        _acrylic = new AcrylicService(this, root, services.Settings.Transparency);
        WindowPlacementHelper.Restore(this, null, null, 840, 690);
        AppWindow.Closing += (_, e) => { if (Library.IsDragging) e.Cancel = true; }; Closed += (_, _) => _acrylic.Dispose();
    }
}