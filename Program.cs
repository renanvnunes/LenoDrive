using Avalonia;
using Avalonia.Media;
using System;

namespace LenoDrive;

sealed class Program
{
    // Initialization code. Don't use any Avalonia, third-party APIs or any
    // SynchronizationContext-reliant code before AppMain is called: things aren't initialized
    // yet and stuff might break.
    [STAThread]
    public static int Main(string[] args)
    {
        // Gera o ícone em PNG e sai: lenodrive --export-icon arquivo.png [tamanho]
        if (args is ["--export-icon", var file, ..])
        {
            BuildAvaloniaApp().SetupWithoutStarting();
            LenoDrive.Services.AppIcon.Export(file, args.Length > 2 ? int.Parse(args[2]) : 256,
                args.Length > 3 ? Enum.Parse<LenoDrive.ViewModels.SyncStatus>(args[3], true) : default);
            return 0;
        }

        // Usado pelo empacotamento: gera os ícones do tema hicolor e sai.
        // lenodrive --export-icons /usr/share/icons/hicolor
        if (args is ["--export-icons", var hicolor])
        {
            BuildAvaloniaApp().SetupWithoutStarting();
            foreach (var size in new[] { 16, 22, 24, 32, 48, 64, 128, 256, 512 })
            {
                var dir = Path.Combine(hicolor, $"{size}x{size}", "apps");
                Directory.CreateDirectory(dir);
                LenoDrive.Services.AppIcon.Export(Path.Combine(dir, "lenodrive.png"), size);
            }
            return 0;
        }

        // Usado pelo instalador do Windows para fechar o app antes de trocar os arquivos.
        if (args is ["quit"])
        {
            LenoDrive.Services.SingleInstance.Signal(quit: true);
            return 0;
        }

        using var instance = LenoDrive.Services.SingleInstance.Acquire();
        if (instance is null)
        {
            LenoDrive.Services.SingleInstance.Signal();
            return 0;
        }

        return BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    // Avalonia configuration, don't remove; also used by visual designer.
    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<App>()
            .UsePlatformDetect()
#if DEBUG
            .WithDeveloperTools()
#endif
            .WithInterFont()
            // Torna a Inter a fonte padrão do app (sem isso usa a do sistema, sem os pesos finos)
            .With(new FontManagerOptions { DefaultFamilyName = "fonts:Inter#Inter" })
            .LogToTrace();
}
