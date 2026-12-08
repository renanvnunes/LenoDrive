namespace LenoDrive.Services;

/// <summary>Locais dos arquivos do app, seguindo o padrão XDG.</summary>
public static class AppPaths
{
    public static string ConfigDir { get; } = Resolve("XDG_CONFIG_HOME", ".config");
    public static string StateDir { get; } = Resolve("XDG_STATE_HOME", ".local/state");

    public static string SettingsFile => Path.Combine(ConfigDir, "settings.json");
    public static string TokenFile => Path.Combine(ConfigDir, "token.json");
    public static string RemoteIndexFile => Path.Combine(StateDir, "remote-index.json");
    public static string SyncStateFile => Path.Combine(StateDir, "sync-state.json");

    /// <summary>O que a rodada em andamento ainda tem a fazer (lido pelos selos do Nautilus).</summary>
    public static string SyncingFile => Path.Combine(StateDir, "syncing.txt");

    private static string Resolve(string envVar, string fallback)
    {
        if (OperatingSystem.IsWindows())
        {
            var windows = envVar == "XDG_CONFIG_HOME"
                ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "LenoDrive")
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LenoDrive", "state");
            Directory.CreateDirectory(windows);
            return windows;
        }

        var baseDir = Environment.GetEnvironmentVariable(envVar);
        if (string.IsNullOrWhiteSpace(baseDir))
            baseDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), fallback);
        var dir = Path.Combine(baseDir, "lenodrive");

        // Migra a pasta do nome antigo do projeto (mantém login e estado de sincronização).
        var legacy = Path.Combine(baseDir, "onedrive-client");
        if (!Directory.Exists(dir) && Directory.Exists(legacy))
        {
            try { Directory.Move(legacy, dir); }
            catch (IOException) { /* segue com uma pasta nova */ }
        }

        Directory.CreateDirectory(dir);
        return dir;
    }

    /// <summary>Grava o arquivo de forma atômica e, se pedido, com permissão 600.</summary>
    public static void WriteAtomic(string path, string content, bool privateFile = false)
    {
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, content);
        if (privateFile && !OperatingSystem.IsWindows())
            File.SetUnixFileMode(tmp, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        File.Move(tmp, path, overwrite: true);
    }
}
