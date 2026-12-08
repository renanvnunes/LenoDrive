using System.Text.Json;

namespace LenoDrive.Services;

public sealed class AppSettings
{
    /// <summary>
    /// Application (client) ID do app registrado no Microsoft Entra ("OneDrivePessoal", contas pessoais).
    /// Não é segredo: só identifica o app para a Microsoft. Pode ser trocado no settings.json.
    /// </summary>
    public const string DefaultClientId = "050f4088-afc9-4c0a-878b-2de269f14a7f";

    public string ClientId { get; set; } = DefaultClientId;

    /// <summary>Pasta local que espelha o OneDrive.</summary>
    public string LocalRoot { get; set; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            // No Windows, "OneDrive" é a pasta do cliente oficial: não misturar.
            OperatingSystem.IsWindows() ? "LenoDrive" : "OneDrive");

    /// <summary>Pastas da nuvem a sincronizar, relativas à raiz (ex.: "Documentos/Projetos").</summary>
    public List<string> SelectedFolders { get; set; } = [];

    /// <summary>Nomes de arquivos e pastas que não sincronizam (ver <see cref="IgnoreRules"/>).</summary>
    public List<string> IgnoredPatterns { get; set; } = [.. IgnoreRules.Defaults];

    /// <summary>Nada sincroniza até o usuário retomar (vale também depois de reiniciar o app).</summary>
    public bool Paused { get; set; }

    public bool AutoSync { get; set; } = true;

    public int IntervalMinutes { get; set; } = 5;

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(AppPaths.SettingsFile))
                return JsonSerializer.Deserialize(File.ReadAllText(AppPaths.SettingsFile), AppJsonContext.Default.AppSettings)
                       ?? new AppSettings();
        }
        catch (JsonException) { }
        return new AppSettings();
    }

    public void Save() =>
        AppPaths.WriteAtomic(AppPaths.SettingsFile, JsonSerializer.Serialize(this, AppJsonContext.Default.AppSettings));

    /// <summary>Remove duplicadas e subpastas de pastas já selecionadas.</summary>
    public static List<string> Normalize(IEnumerable<string> folders)
    {
        var sorted = folders
            .Select(f => f.Trim('/'))
            .Where(f => f.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(f => f, StringComparer.Ordinal)
            .ToList();
        var result = new List<string>();
        foreach (var f in sorted)
            if (!result.Any(p => f.StartsWith(p + "/", StringComparison.Ordinal)))
                result.Add(f);
        return result;
    }
}
