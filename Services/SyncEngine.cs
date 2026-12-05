namespace LenoDrive.Services;

/// <param name="BlockedDeletes">Exclusões que a trava de segurança impediu (vazio se nenhuma).</param>
public sealed record SyncSummary(int Uploaded, int Downloaded, int Deleted, int Conflicts, int Errors,
    IReadOnlyList<string> BlockedDeletes);

/// <summary>Andamento da transferência atual.</summary>
public sealed record SyncProgress(string Path, bool Upload, long Done, long Total, int Index, int Count);

/// <summary>
/// Sincronização bidirecional por comparação em três vias:
/// estado local atual × estado remoto atual × estado da última sincronização (base).
///
/// - Mudou só de um lado → replica para o outro.
/// - Mudou dos dois lados → se o conteúdo for igual, nada a fazer; senão o arquivo local
///   é renomeado para "nome (conflito).ext" e as duas versões são mantidas.
/// - Apagado de um lado e modificado do outro → a modificação vence.
/// - Apagar localmente manda para a lixeira do sistema; apagar na nuvem manda para a lixeira do OneDrive.
/// </summary>
public sealed class SyncEngine(GraphClient graph)
{
    private sealed record LocalItem(bool IsFolder, long Size, long MtimeTicks);

    private const int MassDeleteThreshold = 100;

    public event Action<string>? Log;
    public event Action<SyncProgress>? Progress;

    /// <summary>
    /// Esquece o estado salvo dos caminhos indicados. Na próxima sincronização eles são tratados
    /// como novos, ou seja, restaurados do lado onde ainda existem em vez de apagados.
    /// </summary>
    public static void Forget(string localRoot, IEnumerable<string> paths)
    {
        var state = SyncState.Load(Path.GetFullPath(localRoot));
        foreach (var path in paths)
            state.Entries.Remove(path);
        state.Save();
    }

    /// <param name="allowMassDelete">Confirmação do usuário para passar pela trava de exclusões em massa.</param>
    public async Task<SyncSummary> RunAsync(AppSettings settings, bool allowMassDelete, CancellationToken ct)
    {
        var root = Path.GetFullPath(settings.LocalRoot);
        var folders = AppSettings.Normalize(settings.SelectedFolders);
        var state = SyncState.Load(root);

        if (state.Entries.Count > 0 && !Directory.Exists(root))
            throw new InvalidOperationException($"Pasta local {root} não encontrada (disco desmontado?). Sincronização cancelada para não apagar nada na nuvem.");
        Directory.CreateDirectory(root);

        // Esquece o estado do que deixou de ser sincronizado (os arquivos locais ficam).
        foreach (var (key, entry) in state.Entries.Where(e => !InScope(e.Key, e.Value.IsFolder, folders)).ToList())
            state.Entries.Remove(key);

        Write("Lendo a nuvem…");
        var remote = new Dictionary<string, DriveItem>(StringComparer.Ordinal);

        // Arquivos soltos na raiz sempre sincronizam; pastas da raiz só se estiverem marcadas.
        foreach (var item in await graph.ListChildrenAsync("", ct))
            if (item.IsFile && !IsIgnored(item.Name))
                remote[item.Name] = item;

        foreach (var folder in folders)
        {
            var item = await graph.GetItemAsync(folder, ct);
            if (item is null) continue;
            if (!item.IsFolder)
            {
                Write($"\"{folder}\" na nuvem não é uma pasta; ignorada.");
                continue;
            }
            remote[folder] = item;
            await graph.ListRecursiveAsync(folder, (path, i) => { if (!IsIgnored(path)) remote[path] = i; }, ct);
        }

        Write("Lendo a pasta local…");
        var local = new Dictionary<string, LocalItem>(StringComparer.Ordinal);
        foreach (var file in new DirectoryInfo(root).EnumerateFiles())
            if (file.LinkTarget is null && !IsIgnored(file.Name))
                local[file.Name] = new LocalItem(false, file.Length, file.LastWriteTimeUtc.Ticks);
        foreach (var folder in folders)
            ScanLocal(root, folder, local);

        var paths = new SortedSet<string>(StringComparer.Ordinal);
        paths.UnionWith(local.Keys);
        paths.UnionWith(remote.Keys);
        paths.UnionWith(state.Entries.Keys);

        var ctx = new RunContext(root, state, remote);
        var pendingDeletes = new List<(string Path, bool Local)>();

        // Quantos itens têm algo a fazer (para mostrar "3 de 12").
        foreach (var path in paths)
        {
            local.TryGetValue(path, out var l);
            remote.TryGetValue(path, out var r);
            state.Entries.TryGetValue(path, out var b);
            if (IsActionable(l, r, b)) ctx.Count++;
        }
        if (ctx.Count > 0) Write($"{ctx.Count} item(ns) para sincronizar.");

        // Fase 1: criações e atualizações, de pais para filhos.
        foreach (var path in paths)
        {
            ct.ThrowIfCancellationRequested();
            local.TryGetValue(path, out var l);
            remote.TryGetValue(path, out var r);
            state.Entries.TryGetValue(path, out var b);
            if (IsActionable(l, r, b)) ctx.Index++;
            try
            {
                await ReconcileAsync(ctx, path, l, r, b, pendingDeletes, ct);
            }
            catch (Exception e) when (e is not OperationCanceledException and not AuthRequiredException)
            {
                ctx.Errors++;
                Write($"Erro em {path}: {e.Message}");
            }
            ctx.SaveEvery(20);
        }

        // Proteção: muitas exclusões de uma vez costumam indicar algo errado. Só passa com confirmação.
        List<string> blocked = [];
        if (!allowMassDelete && pendingDeletes.Count > MassDeleteThreshold && pendingDeletes.Count > state.Entries.Count / 2)
        {
            blocked = pendingDeletes.Select(d => d.Path).ToList();
            Write($"⚠ {pendingDeletes.Count} exclusões aguardando confirmação. Nenhuma foi feita.");
            pendingDeletes.Clear();
        }

        // Fase 2: exclusões, de filhos para pais.
        foreach (var (path, isLocal) in pendingDeletes.OrderByDescending(d => d.Path, StringComparer.Ordinal))
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                await DeleteAsync(ctx, path, isLocal, ct);
            }
            catch (Exception e) when (e is not OperationCanceledException and not AuthRequiredException)
            {
                ctx.Errors++;
                Write($"Erro ao apagar {path}: {e.Message}");
            }
            ctx.SaveEvery(20);
        }

        state.Save();
        return new SyncSummary(ctx.Uploaded, ctx.Downloaded, ctx.Deleted, ctx.Conflicts, ctx.Errors, blocked);
    }

    private static (bool Local, bool Remote) Changes(LocalItem? l, DriveItem? r, SyncEntry? b)
    {
        var localChanged = l is null
            ? b is not null
            : b is null || l.IsFolder != b.IsFolder || (!l.IsFolder && (l.Size != b.LocalSize || l.MtimeTicks != b.LocalMtimeTicks));
        var remoteChanged = r is null
            ? b is not null
            : b is null || r.IsFolder != b.IsFolder || (!r.IsFolder && r.Version != b.RemoteVersion);
        return (localChanged, remoteChanged);
    }

    private static bool IsActionable(LocalItem? l, DriveItem? r, SyncEntry? b)
    {
        if (l is null && r is null) return false;
        if (l is { IsFolder: true } && r is { IsFolder: true }) return false;
        var (local, remote) = Changes(l, r, b);
        return local || remote;
    }

    private async Task ReconcileAsync(RunContext ctx, string path, LocalItem? l, DriveItem? r, SyncEntry? b,
        List<(string, bool)> pendingDeletes, CancellationToken ct)
    {
        var (localChanged, remoteChanged) = Changes(l, r, b);

        if (l is null && r is null)
        {
            ctx.State.Entries.Remove(path);
            return;
        }

        if (l is not null && r is not null)
        {
            if (l.IsFolder && r.IsFolder)
            {
                Record(ctx, path, l, r);
                return;
            }

            if (l.IsFolder != r.IsFolder)
            {
                // Pasta de um lado, arquivo do outro: guarda a versão local com outro nome.
                await RenameLocalToConflictAsync(ctx, path, ct);
                await PullAsync(ctx, path, r, ct);
                return;
            }

            if (!localChanged && !remoteChanged) return;
            if (localChanged && !remoteChanged) { await PushAsync(ctx, path, l, ct); return; }
            if (!localChanged && remoteChanged) { await PullAsync(ctx, path, r, ct); return; }

            // Os dois mudaram (ou é a primeira sincronização): compara o conteúdo.
            if (await SameContentAsync(ctx, path, l, r, ct))
            {
                Record(ctx, path, l, r);
                return;
            }
            await RenameLocalToConflictAsync(ctx, path, ct);
            await PullAsync(ctx, path, r, ct);
            return;
        }

        if (l is not null) // existe só localmente
        {
            if (b is null || localChanged)
                await PushAsync(ctx, path, l, ct); // novo, ou modificado depois de apagado na nuvem
            else
                pendingDeletes.Add((path, true)); // apagado na nuvem
            return;
        }

        // existe só na nuvem
        if (b is null || remoteChanged)
            await PullAsync(ctx, path, r!, ct); // novo, ou modificado depois de apagado localmente
        else
            pendingDeletes.Add((path, false)); // apagado localmente
    }

    // ------------------------------------------------------------------ ações

    private async Task PushAsync(RunContext ctx, string path, LocalItem l, CancellationToken ct)
    {
        await EnsureRemoteParentAsync(ctx, path, ct);
        DriveItem item;
        if (l.IsFolder)
        {
            item = await graph.CreateFolderAsync(path, ct);
        }
        else
        {
            Write($"↑ {path}");
            Report(ctx, path, true, 0, l.Size);
            item = await graph.UploadAsync(path, ctx.LocalPath(path), new DateTime(l.MtimeTicks, DateTimeKind.Utc),
                done => Report(ctx, path, true, done, l.Size), ct);
            ctx.Uploaded++;
        }
        ctx.Remote[path] = item;
        Record(ctx, path, l, item);
    }

    private async Task PullAsync(RunContext ctx, string path, DriveItem r, CancellationToken ct)
    {
        var target = ctx.LocalPath(path);
        if (r.IsFolder)
        {
            Directory.CreateDirectory(target);
            Record(ctx, path, Stat(target)!, r);
            return;
        }

        Write($"↓ {path}");
        var dir = Path.GetDirectoryName(target)!;
        Directory.CreateDirectory(dir);
        var tmp = Path.Combine(dir, "." + Path.GetFileName(target) + ".odpart");
        try
        {
            Report(ctx, path, false, 0, r.Size);
            await using (var file = File.Create(tmp))
                await graph.DownloadAsync(r.Id, file, done => Report(ctx, path, false, done, r.Size), ct);

            var mtime = r.FileSystemInfo?.LastModified ?? r.LastModified;
            if (mtime is not null)
                File.SetLastWriteTimeUtc(tmp, mtime.Value.UtcDateTime);
            File.Move(tmp, target, overwrite: true);
        }
        finally
        {
            if (File.Exists(tmp)) File.Delete(tmp);
        }
        ctx.Downloaded++;
        Record(ctx, path, Stat(target)!, r);
    }

    private async Task DeleteAsync(RunContext ctx, string path, bool isLocal, CancellationToken ct)
    {
        // Não apaga uma pasta se algo dentro dela foi mantido nesta rodada.
        var prefix = path + "/";
        var hasLiveChildren = ctx.State.Entries.Keys.Any(k => k.StartsWith(prefix, StringComparison.Ordinal));

        if (isLocal)
        {
            var target = ctx.LocalPath(path);
            if (Directory.Exists(target))
            {
                if (hasLiveChildren)
                {
                    // A pasta sumiu da nuvem mas tem conteúdo mantido: recria lá.
                    var item = await graph.CreateFolderAsync(path, ct);
                    Record(ctx, path, Stat(target)!, item);
                    return;
                }
                if (Directory.EnumerateFileSystemEntries(target).Any()) Trash.Move(target);
                else Directory.Delete(target);
            }
            else if (File.Exists(target))
            {
                Write($"🗑 {path} (local → lixeira)");
                Trash.Move(target);
                ctx.Deleted++;
            }
        }
        else
        {
            if (hasLiveChildren)
            {
                // A pasta foi apagada localmente mas algo dentro foi mantido: recria localmente.
                var dir = ctx.LocalPath(path);
                Directory.CreateDirectory(dir);
                Record(ctx, path, Stat(dir)!, ctx.Remote[path]);
                return;
            }
            var entry = ctx.State.Entries[path];
            if (!entry.IsFolder) { Write($"🗑 {path} (nuvem → lixeira do OneDrive)"); ctx.Deleted++; }
            await graph.DeleteAsync(entry.RemoteId, ct);
        }
        ctx.State.Entries.Remove(path);
    }

    private async Task RenameLocalToConflictAsync(RunContext ctx, string path, CancellationToken ct)
    {
        var source = ctx.LocalPath(path);
        var dir = Path.GetDirectoryName(source)!;
        var isDir = Directory.Exists(source);
        var name = Path.GetFileName(source);
        var stem = isDir ? name : Path.GetFileNameWithoutExtension(name);
        var ext = isDir ? "" : Path.GetExtension(name);

        string conflictName;
        var n = 1;
        do
        {
            conflictName = n == 1 ? $"{stem} (conflito){ext}" : $"{stem} (conflito {n}){ext}";
            n++;
        } while (File.Exists(Path.Combine(dir, conflictName)) || Directory.Exists(Path.Combine(dir, conflictName)));

        var dest = Path.Combine(dir, conflictName);
        if (isDir) Directory.Move(source, dest);
        else File.Move(source, dest);

        ctx.Conflicts++;
        var parent = path.Contains('/') ? path[..path.LastIndexOf('/')] : "";
        var conflictPath = parent.Length == 0 ? conflictName : $"{parent}/{conflictName}";
        Write($"⚠ Conflito em {path}: versão local salva como \"{conflictName}\"");

        // Envia a cópia em conflito já nesta rodada (pastas são enviadas na próxima).
        if (!isDir)
            await PushAsync(ctx, conflictPath, Stat(dest)!, ct);
    }

    private async Task EnsureRemoteParentAsync(RunContext ctx, string path, CancellationToken ct)
    {
        var slash = path.LastIndexOf('/');
        if (slash < 0) return;
        var parent = path[..slash];
        if (ctx.Remote.TryGetValue(parent, out var existing) && existing.IsFolder) return;
        await EnsureRemoteParentAsync(ctx, parent, ct);
        ctx.Remote[parent] = await graph.CreateFolderAsync(parent, ct);
    }

    private static async Task<bool> SameContentAsync(RunContext ctx, string path, LocalItem l, DriveItem r, CancellationToken ct)
    {
        if (l.Size != r.Size) return false;
        var remoteHash = r.File?.Hashes?.QuickXorHash;
        if (remoteHash is null) return false;
        return await QuickXorHash.ComputeFileAsync(ctx.LocalPath(path), ct) == remoteHash;
    }

    private static void Record(RunContext ctx, string path, LocalItem l, DriveItem r) =>
        ctx.State.Entries[path] = new SyncEntry
        {
            IsFolder = l.IsFolder,
            RemoteId = r.Id,
            RemoteVersion = r.Version,
            LocalSize = l.Size,
            LocalMtimeTicks = l.MtimeTicks,
        };

    // ------------------------------------------------------------------ leitura local

    private static void ScanLocal(string root, string folder, Dictionary<string, LocalItem> result)
    {
        var dir = new DirectoryInfo(Path.Combine(root, folder));
        if (!dir.Exists) return;
        result[folder] = new LocalItem(true, 0, 0);
        var stack = new Stack<(DirectoryInfo Dir, string Rel)>();
        stack.Push((dir, folder));
        while (stack.Count > 0)
        {
            var (current, rel) = stack.Pop();
            IEnumerable<FileSystemInfo> entries;
            try { entries = current.EnumerateFileSystemInfos().ToList(); }
            catch (UnauthorizedAccessException) { continue; }

            foreach (var entry in entries)
            {
                if (entry.LinkTarget is not null) continue; // ignora links simbólicos
                var path = $"{rel}/{entry.Name}";
                if (IsIgnored(path)) continue;
                if (entry is DirectoryInfo sub)
                {
                    result[path] = new LocalItem(true, 0, 0);
                    stack.Push((sub, path));
                }
                else if (entry is FileInfo file)
                {
                    result[path] = new LocalItem(false, file.Length, file.LastWriteTimeUtc.Ticks);
                }
            }
        }
    }

    private static LocalItem? Stat(string fullPath)
    {
        if (Directory.Exists(fullPath)) return new LocalItem(true, 0, 0);
        var f = new FileInfo(fullPath);
        return f.Exists ? new LocalItem(false, f.Length, f.LastWriteTimeUtc.Ticks) : null;
    }

    /// <summary>Arquivos temporários e nomes que o OneDrive não aceita.</summary>
    private static bool IsIgnored(string path)
    {
        var name = path[(path.LastIndexOf('/') + 1)..];
        return name.EndsWith(".odpart", StringComparison.Ordinal)
               || name.EndsWith('~')
               || name.StartsWith(".~lock.", StringComparison.Ordinal)
               || name.StartsWith(".goutputstream-", StringComparison.Ordinal)
               || name.EndsWith(".partial", StringComparison.Ordinal)
               || name.EndsWith(' ') || name.EndsWith('.')
               || name.AsSpan().IndexOfAny("\\:*?\"<>|") >= 0;
    }

    /// <summary>Dentro do que sincroniza: pastas marcadas (e o conteúdo) ou arquivos soltos na raiz.</summary>
    private static bool InScope(string path, bool isFolder, List<string> folders) =>
        (!isFolder && !path.Contains('/'))
        || folders.Any(f => path == f || path.StartsWith(f + "/", StringComparison.Ordinal));

    private void Write(string message) => Log?.Invoke(message);

    /// <summary>Avisa o andamento, no máximo a cada 150 ms (sempre no início e no fim).</summary>
    private void Report(RunContext ctx, string path, bool upload, long done, long total)
    {
        if (done != 0 && done < total && ctx.SinceReport.ElapsedMilliseconds < 150) return;
        ctx.SinceReport.Restart();
        Progress?.Invoke(new SyncProgress(path, upload, done, total, ctx.Index, ctx.Count));
    }

    private sealed class RunContext(string root, SyncState state, Dictionary<string, DriveItem> remote)
    {
        private int _sinceSave;
        public SyncState State { get; } = state;
        public Dictionary<string, DriveItem> Remote { get; } = remote;
        public System.Diagnostics.Stopwatch SinceReport { get; } = System.Diagnostics.Stopwatch.StartNew();
        public int Uploaded, Downloaded, Deleted, Conflicts, Errors, Index, Count;

        public string LocalPath(string rel) => Path.Combine(root, rel);

        public void SaveEvery(int n)
        {
            if (++_sinceSave < n) return;
            _sinceSave = 0;
            State.Save();
        }
    }
}
