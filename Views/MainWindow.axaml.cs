using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using LenoDrive.Controls;
using LenoDrive.Services;
using LenoDrive.ViewModels;

namespace LenoDrive.Views;

public partial class MainWindow : ChromeWindow
{
    public MainWindow()
    {
        InitializeComponent();
        Icon = AppIcon.Create();
        AppIconImage.Source = AppIcon.CreateBitmap(88);
        WelcomeIconImage.Source = AppIcon.CreateBitmap(192);
    }

    /// <summary>Reflete o estado no ícone da janela e no do cabeçalho.</summary>
    public void ShowStatus(SyncStatus status, WindowIcon icon)
    {
        Icon = icon;
        AppIconImage.Source = _headerIcons.TryGetValue(status, out var bitmap)
            ? bitmap
            : _headerIcons[status] = AppIcon.CreateBitmap(88, status);
    }

    private readonly Dictionary<SyncStatus, Avalonia.Media.Imaging.Bitmap> _headerIcons = [];

    /// <summary>Fechar a janela só a esconde; o app continua rodando na bandeja.</summary>
    protected override void OnClosing(WindowClosingEventArgs e)
    {
        if (!App.IsQuitting)
        {
            e.Cancel = true;
            Hide();
        }
        base.OnClosing(e);
    }

    private async void ChooseLocalFolder_Click(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel vm) return;

        var start = Directory.Exists(vm.LocalRoot)
            ? await StorageProvider.TryGetFolderFromPathAsync(vm.LocalRoot)
            : null;
        var result = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "Escolha a pasta local do OneDrive",
            AllowMultiple = false,
            SuggestedStartLocation = start,
        });

        var path = result.Count > 0 ? result[0].TryGetLocalPath() : null;
        if (path is not null)
            vm.SetLocalRoot(path);
    }
}
