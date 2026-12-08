namespace LenoDrive.Services;

public sealed record LocalItem(bool IsFolder, long Size, long MtimeTicks);

public sealed record Move(string From, string To);

/// <summary>
/// Reconhece arquivos movidos ou renomeados desde a última sincronização, para mover do outro lado
/// em vez de apagar e transferir de novo. Na dúvida não casa nada: vale o apagar e transferir.
/// </summary>
public static class MoveDetector
{
    /// <summary>
    /// Movidos no computador (a repetir na nuvem): um arquivo sumiu daqui, continua igual na nuvem, e há um
    /// arquivo novo com o mesmo tamanho, data e conteúdo.
    /// </summary>
    /// <param name="hash">QuickXorHash do arquivo local no caminho relativo (nulo se não der para ler).</param>
    public static async Task<List<Move>> InComputerAsync(IReadOnlyDictionary<string, SyncEntry> state,
        IReadOnlyDictionary<string, LocalItem> local, IReadOnlyDictionary<string, DriveItem> remote,
        Func<string, Task<string?>> hash)
    {
        var remoteNames = new HashSet<string>(remote.Keys, StringComparer.OrdinalIgnoreCase);
        var added = local
            .Where(p => !p.Value.IsFolder && p.Value.Size > 0 && !state.ContainsKey(p.Key) && !remoteNames.Contains(p.Key))
            .ToLookup(p => (p.Value.Size, p.Value.MtimeTicks), p => p.Key);
        var moves = new List<Move>();
        var used = new HashSet<string>(StringComparer.Ordinal);
        var hashes = new Dictionary<string, string?>(StringComparer.Ordinal);

        foreach (var (from, b) in state.OrderBy(e => e.Key, StringComparer.Ordinal))
        {
            if (b.IsFolder || local.ContainsKey(from)) continue;
            if (!remote.TryGetValue(from, out var r) || r.Id != b.RemoteId || r.Version != b.RemoteVersion) continue;
            if (r.File?.Hashes?.QuickXorHash is not { } expected) continue;

            // Entre cópias iguais, prefere a que manteve o nome.
            var name = Name(from);
            foreach (var to in added[(b.LocalSize, b.LocalMtimeTicks)].OrderBy(p => Name(p) == name ? 0 : 1)
                         .ThenBy(p => p, StringComparer.Ordinal))
            {
                if (used.Contains(to)) continue;
                if (!hashes.TryGetValue(to, out var actual)) hashes[to] = actual = await hash(to);
                if (actual != expected) continue;
                used.Add(to);
                moves.Add(new Move(from, to));
                break;
            }
        }
        return moves;
    }

    /// <summary>
    /// Movidos na nuvem (a repetir no computador): o mesmo item (mesmo Id) aparece em outro caminho,
    /// e o arquivo daqui não foi alterado.
    /// </summary>
    public static List<Move> InCloud(IReadOnlyDictionary<string, SyncEntry> state,
        IReadOnlyDictionary<string, LocalItem> local, IReadOnlyDictionary<string, DriveItem> remote)
    {
        var localNames = new HashSet<string>(local.Keys, StringComparer.OrdinalIgnoreCase);
        var added = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (path, r) in remote)
            if (!r.IsFolder && !state.ContainsKey(path) && !localNames.Contains(path))
                added[r.Id] = path;

        var moves = new List<Move>();
        foreach (var (from, b) in state.OrderBy(e => e.Key, StringComparer.Ordinal))
        {
            if (b.IsFolder || remote.ContainsKey(from) || !added.TryGetValue(b.RemoteId, out var to)) continue;
            if (!local.TryGetValue(from, out var l) || l.IsFolder
                || l.Size != b.LocalSize || l.MtimeTicks != b.LocalMtimeTicks) continue;
            moves.Add(new Move(from, to));
        }
        return moves;
    }

    private static string Name(string path) => path[(path.LastIndexOf('/') + 1)..];
}
