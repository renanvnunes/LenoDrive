using System.Diagnostics;

namespace LenoDrive.Services;

/// <summary>Integrações com o ambiente de trabalho.</summary>
public static class Desktop
{
    private static string AutostartFile
    {
        get
        {
            var config = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
            if (string.IsNullOrWhiteSpace(config))
                config = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config");
            return Path.Combine(config, "autostart", "lenodrive.desktop");
        }
    }

    public static bool StartsWithSystem => File.Exists(AutostartFile);

    public static void SetStartWithSystem(bool enabled)
    {
        if (!enabled)
        {
            File.Delete(AutostartFile);
            return;
        }
        Directory.CreateDirectory(Path.GetDirectoryName(AutostartFile)!);
        File.WriteAllText(AutostartFile, $"""
            [Desktop Entry]
            Type=Application
            Name=LenoDrive
            Exec="{Environment.ProcessPath}" --background
            Icon=lenodrive
            Terminal=false
            X-GNOME-Autostart-Delay=10

            """);
    }

    /// <summary>Abre uma pasta ou endereço no programa padrão.</summary>
    public static void Open(string target) => Start("xdg-open", target);

    /// <summary>Notificação do sistema. Sem notify-send, não faz nada.</summary>
    public static void Notify(string title, string body)
    {
        // O corpo aceita marcação: escapa para nomes de arquivo com < ou &.
        var safe = body.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;");
        try { Start("notify-send", "--app-name=LenoDrive", "--icon=lenodrive", "--", title, safe); }
        catch (System.ComponentModel.Win32Exception) { }
    }

    private static void Start(string program, params string[] args)
    {
        var info = new ProcessStartInfo(program);
        foreach (var arg in args) info.ArgumentList.Add(arg);
        Process.Start(info)?.Dispose();
    }
}
