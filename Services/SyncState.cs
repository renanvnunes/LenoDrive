using System.Text.Json;

namespace LenoDrive.Services;

/// <summary>Como um item estava no fim da última sincronização bem-sucedida, nos dois lados.</summary>
public sealed class SyncEntry
{
    public bool IsFolder { get; set; }
    public string RemoteId { get; set; } = "";
    public string RemoteVersion { get; set; } = "";
    public long LocalSize { get; set; }
    public long LocalMtimeTicks { get; set; }
}

public sealed class SyncState
{
    /// <summary>Pasta local à qual este estado se refere. Se mudar, o estado é descartado.</summary>
    public string LocalRoot { get; set; } = "";

    /// <summary>Caminho relativo (com '/') → entrada.</summary>
    public Dictionary<string, SyncEntry> Entries { get; set; } = new(StringComparer.Ordinal);

    public static SyncState Load(string localRoot)
    {
        try
        {
            if (File.Exists(AppPaths.SyncStateFile))
            {
                var s = JsonSerializer.Deserialize(File.ReadAllText(AppPaths.SyncStateFile), AppJsonContext.Default.SyncState);
                if (s is not null && s.LocalRoot == localRoot)
                {
                    s.Entries = new Dictionary<string, SyncEntry>(s.Entries, StringComparer.Ordinal);
                    return s;
                }
            }
        }
        catch (JsonException) { }
        return new SyncState { LocalRoot = localRoot };
    }

    public void Save() =>
        AppPaths.WriteAtomic(AppPaths.SyncStateFile, JsonSerializer.Serialize(this, AppJsonContext.Default.SyncState));
}
