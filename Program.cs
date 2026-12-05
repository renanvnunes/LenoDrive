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
