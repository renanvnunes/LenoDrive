using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using LenoDrive.Services;
using LenoDrive.ViewModels;
using LenoDrive.Views;

namespace LenoDrive;

public partial class App : Application
{
    private MainWindow? _window;
    private MainViewModel? _vm;

    /// <summary>Quando falso, fechar a janela só a esconde (o app continua na bandeja).</summary>
    public static bool IsQuitting { get; private set; }

    /// <summary>Encerra o app de verdade (fechar a janela só a esconde).</summary>
    public static void Quit()
    {
        IsQuitting = true;
        (Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.Shutdown();
    }

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;
            _vm = new MainViewModel();
            _window = new MainWindow { DataContext = _vm };
            // Iniciado com o sistema: fica só na bandeja.
            if (desktop.Args?.Contains("--background") != true)
                desktop.MainWindow = _window;
            SingleInstance.QuitRequested += () => Dispatcher.UIThread.Post(Quit);
            SingleInstance.ShowRequested += () => Dispatcher.UIThread.Post(ShowWindow);
            CreateTrayIcon(desktop);
        }

        base.OnFrameworkInitializationCompleted();
    }

    private void CreateTrayIcon(IClassicDesktopStyleApplicationLifetime desktop)
    {
        var open = new NativeMenuItem("Abrir");
        open.Click += (_, _) => ShowWindow();

        var sync = new NativeMenuItem("Sincronizar agora");
        sync.Click += (_, _) => _vm?.SyncNowCommand.Execute(null);

        var quit = new NativeMenuItem("Sair");
        quit.Click += (_, _) =>
        {
            IsQuitting = true;
            _vm?.CancelSyncCommand.Execute(null);
            desktop.Shutdown();
        };

        var pause = new NativeMenuItem("Pausar");
        pause.Click += (_, _) =>
        {
            if (_vm is null) return;
            if (_vm.IsPaused) _vm.ResumeCommand.Execute(null);
            else _vm.PauseCommand.Execute(null);
        };

        var folder = new NativeMenuItem("Abrir pasta");
        folder.Click += (_, _) => _vm?.OpenFolderCommand.Execute(null);

        // Linha de status no topo do menu (só informativa)
        var status = new NativeMenuItem("LenoDrive") { IsEnabled = false };

        var menu = new NativeMenu();
        menu.Items.Add(status);
        menu.Items.Add(new NativeMenuItemSeparator());
        menu.Items.Add(open);
        menu.Items.Add(folder);
        menu.Items.Add(sync);
        menu.Items.Add(pause);
        menu.Items.Add(new NativeMenuItemSeparator());
        menu.Items.Add(quit);

        // Ícones pré-gerados para cada estado (trocar o ícone não redesenha nada).
        var icons = Enum.GetValues<SyncStatus>().ToDictionary(s => s, s => AppIcon.Create(64, s));

        var tray = new TrayIcon
        {
            Icon = icons[SyncStatus.Idle],
            ToolTipText = "LenoDrive",
            Menu = menu,
        };
        tray.Clicked += (_, _) => ShowWindow();

        // Ícone, tooltip e menu acompanham o status da sincronização.
        var vm = _vm!;
        void Update()
        {
            tray.Icon = icons[vm.IconStatus];
            _window!.ShowStatus(vm.IconStatus, icons[vm.IconStatus]);
            var text = string.IsNullOrEmpty(vm.StatusText) ? "LenoDrive" : vm.StatusText;
            tray.ToolTipText = $"LenoDrive — {text}";
            status.Header = text;
            sync.IsEnabled = vm.IsSignedIn && vm.CanSync;
            pause.Header = vm.IsPaused ? "Retomar" : "Pausar";
            pause.IsEnabled = vm.IsSignedIn;
        }
        vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(MainViewModel.StatusText) or nameof(MainViewModel.IsSyncing)
                or nameof(MainViewModel.IsPaused)
                or nameof(MainViewModel.IconStatus) or nameof(MainViewModel.IsSignedIn))
                Update();
        };
        Update();

        TrayIcon.SetIcons(this, [tray]);
    }

    private void ShowWindow()
    {
        if (_window is null) return;
        _window.Show();
        _window.WindowState = WindowState.Normal;
        _window.Activate();
    }
}
