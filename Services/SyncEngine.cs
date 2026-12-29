namespace LenoDrive.Services;

/// <param name="BlockedDeletes">Exclusões que a trava de segurança impediu (vazio se nenhuma).</param>
public sealed record SyncSummary(int Uploaded, int Downloaded, int Deleted, int Conflicts, int Errors,
    IReadOnlyList<string> BlockedDeletes);

public enum SyncPhase { ReadingCloud, ReadingLocal, Syncing, CreatingFolders, Transferring, Deleting }

/// <summary>Retrato do andamento da rodada.</summary>
/// <param name="Path">Arquivo sendo transferido (nulo fora de uma transferência).</param>
/// <param name="BytesDone">Quanto do volume previsto já foi resolvido.</param>
/// <param name="Transferred">Bytes que de fato trafegaram (para calcular a velocidade).</param>
public sealed record SyncProgress(SyncPhase Phase, int CloudItems, int LocalItems, int Ignored,
    string? Path, bool Upload, long FileDone, long FileTotal,
    int Index, int Count, long BytesDone, long BytesTotal, long Transferred,
    int Uploaded, int Downloaded, int Deleted, int Conflicts, int Errors, int Active,
    StepCount Folders, StepCount Files, StepCount Deletes);

/// <summary>Quanto de uma etapa já foi feito.</summary>
public readonly record struct StepCount(int Done, int Total)
{
    public int Left => Math.Max(0, Total - Done);
}

public enum LogKind { Info, Upload, Download, Delete, Conflict, Error }

public sealed record LogEntry(LogKind Kind, string Text, string Detail = "");

/// <summary>
/// Sincronização bidirecional por comparação em três vias:
/// estado local atual × estado remoto atual × estado da última sincronização (base).
///
/// - Mudou só de um lado → replica para o outro.
/// - Mudou dos dois lados → se o conteúdo for igual, nada a fazer; senão o arquivo local
///   é renomeado para "nome (conflito).ext" e as duas versões são mantidas.
/// - Apagado de um lado e modificado do outro → a modificação vence.
/// - Arquivo movido ou renomeado de um lado → é movido do outro, sem transferir (ver <see cref="MoveDetector"/>).
/// - Apagar localmente manda para a lixeira do sistema; apagar na nuvem manda para a lixeira do OneDrive.
/// </summary>
public sealed class SyncEngine(GraphClient graph)
{
    private const int MassDeleteThreshold = 100;

    public event Action<LogEntry>? Log;
    public event Action<SyncProgress>? Progress;
    /// <summary>Cada arquivo ou pasta pulado pelas regras, uma vez por rodada.</summary>
    public event Action<string>? Skipped;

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
        void OnThrottled(TimeSpan wait, int limit) => Info(
            $"O OneDrive pediu para reduzir o ritmo: aguardando {Math.Ceiling(wait.TotalSeconds)} s, " +
            $"depois {limit} transferência(s) por vez.");
        graph.Throttle.Paused += OnThrottled;
        try
        {
            PublishSyncing("reading", []);
            return await RunCoreAsync(settings, allowMassDelete, ct);
        }
        finally
        {
            graph.Throttle.Paused -= OnThrottled;
            File.Delete(AppPaths.SyncingFile);
        }
    }

    /// <summary>Primeira linha: PID e fase; depois, um caminho pendente por linha.</summary>
    private static void PublishSyncing(string phase, IEnumerable<string> pending) =>
        AppPaths.WriteAtomic(AppPaths.SyncingFile,
            string.Join('\n', pending.Prepend($"{Environment.ProcessId} {phase}")));

    private async Task<SyncSummary> RunCoreAsync(AppSettings settings, bool allowMassDelete, CancellationToken ct)
    {
        var root = Path.GetFullPath(settings.LocalRoot);
        var folders = AppSettings.Normalize(settings.SelectedFolders);
        var state = SyncState.Load(root);

        if (state.Entries.Count > 0 && !Directory.Exists(root))
            throw new InvalidOperationException($"Pasta local {root} não encontrada (disco desmontado?). Sincronização cancelada para não apagar nada na nuvem.");
        Directory.CreateDirectory(root);

        var rules = new IgnoreRules(settings.IgnoredPatterns);

        var ctx = new RunContext(root, state);
        var ignored = new HashSet<string>(StringComparer.Ordinal);
        bool Skip(string path)
        {
            if (IsIgnored(path)) return true;
            if (!rules.Matches(path)) return false;
            if (ignored.Add(path)) Skipped?.Invoke(path);
            ctx.Ignored = ignored.Count;
            return true;
        }

        Info("Lendo a nuvem…");
        Emit(ctx, force: true);
        var remote = ctx.Remote;
        var index = ctx.Cloud;
        await index.RefreshAsync(graph, count =>
        {
            ctx.CloudItems = count;
            Emit(ctx);
        }, ct);

        rules.MarkFolders(root, folders, index, state);

        // Esquece o estado do que deixou de ser sincronizado ou passou a ser ignorado (os arquivos ficam).
        foreach (var (key, entry) in state.Entries
                     .Where(e => !InScope(e.Key, e.Value.IsFolder, folders) || rules.Excludes(e.Key, folders)).ToList())
            state.Entries.Remove(key);

        // Arquivos soltos na raiz sempre sincronizam; pastas da raiz só se estiverem marcadas.
        foreach (var item in index.Children(index.RootId))
            if (item.IsFile && !Skip(item.Name))
                remote[item.Name] = item;

        foreach (var folder in folders)
        {
            var item = index.Find(folder);
            if (item is null) continue;
            if (!item.IsFolder)
            {
                Info($"\"{folder}\" na nuvem não é uma pasta; ignorada.");
                continue;
            }
            remote[folder] = item;
            var queue = new Queue<(string Id, string Path)>();
            queue.Enqueue((item.Id, folder));
            while (queue.Count > 0)
            {
                ct.ThrowIfCancellationRequested();
                var (id, parent) = queue.Dequeue();
                foreach (var child in index.Children(id))
                {
                    var path = $"{parent}/{child.Name}";
                    if (Skip(path)) continue;
                    remote[path] = child;
                    if (child.IsFolder) queue.Enqueue((child.Id, path));
                }
            }
        }

        ctx.CloudItems = remote.Count;
        ctx.Phase = SyncPhase.ReadingLocal;
        Info("Lendo a pasta local…");
        Emit(ctx, force: true);
        var local = new Dictionary<string, LocalItem>(StringComparer.Ordinal);
        foreach (var file in new DirectoryInfo(root).EnumerateFiles())
            if (file.LinkTarget is null && !Skip(file.Name))
                local[file.Name] = new LocalItem(false, file.Length, file.LastWriteTimeUtc.Ticks);
        foreach (var folder in folders)
            ScanLocal(root, folder, local, Skip, () =>
            {
                ct.ThrowIfCancellationRequested();
                ctx.LocalItems = local.Count;
                Emit(ctx);
            });
        ctx.LocalItems = local.Count;

        await ApplyMovesAsync(ctx, local, ct);

        var paths = new SortedSet<string>(StringComparer.Ordinal);
        paths.UnionWith(local.Keys);
        paths.UnionWith(remote.Keys);
        paths.UnionWith(state.Entries.Keys);

        var pendingDeletes = new List<(string Path, bool Local)>();

        var pending = new HashSet<string>(StringComparer.Ordinal);
        var sincePublish = System.Diagnostics.Stopwatch.StartNew();
        // Salva o estado junto, para o que saiu da lista já aparecer como sincronizado.
        void Publish(bool force = false)
        {
            if (!force && sincePublish.ElapsedMilliseconds < 2000) return;
            sincePublish.Restart();
            state.Save();
            PublishSyncing("syncing", pending);
        }

        // Quantos itens têm algo a fazer (para mostrar "3 de 12").
        foreach (var path in paths)
        {
            local.TryGetValue(path, out var l);
            remote.TryGetValue(path, out var r);
            state.Entries.TryGetValue(path, out var b);
            if (!IsActionable(l, r, b)) continue;
            pending.Add(path);
            ctx.Count++;
            ctx.BytesTotal += PlannedBytes(l, r, b);
            if (IsDeletion(l, r, b)) ctx.DeletesTotal++;
            else if (IsNewCloudFolder(l, r, b)) ctx.FoldersTotal++;
            else if (IsFileTransfer(l, r, b)) ctx.FilesTotal++;
        }
        if (ctx.Count > 0) Info($"{ctx.Count} item(ns) para sincronizar.");
        ctx.Phase = SyncPhase.Syncing;
        Emit(ctx, force: true);
        Publish(force: true);

        List<string> blocked = [];
        try
        {
            // Fase 1: criações e atualizações. Primeiro, um por vez, o que depende de ordem (conflitos e
            // o que é feito só no computador); depois, em paralelo, as pastas novas na nuvem (um nível
            // por vez, para a pasta de cima já existir) e por fim as transferências de arquivos.
            var folderPaths = new List<string>();
            var transfers = new List<string>();

            async Task ProcessAsync(string path, CancellationToken token)
            {
                local.TryGetValue(path, out var l);
                remote.TryGetValue(path, out var r);
                state.Entries.TryGetValue(path, out var b);
                var planned = 0L;
                if (IsActionable(l, r, b))
                {
                    ctx.Index++;
                    planned = PlannedBytes(l, r, b);
                    ctx.Planned[path] = planned;
                    Publish();
                }
                try
                {
                    await ReconcileAsync(ctx, path, l, r, b, pendingDeletes, token);
                }
                catch (Exception e) when (e is not OperationCanceledException and not AuthRequiredException)
                {
                    ctx.Errors++;
                    Fail(path, e.Message);
                }
                // Exclusões continuam pendentes (e só contam como feitas) na fase 2.
                if (pendingDeletes.Count == 0 || pendingDeletes[^1].Path != path) pending.Remove(path);
                else ctx.Index--;
                ctx.BytesBefore += planned;
                ctx.Active.RemoveAll(t => t.Path == path);
                if (planned > 0) Emit(ctx);
                ctx.SaveEvery(20);
            }

            foreach (var path in paths)
            {
                ct.ThrowIfCancellationRequested();
                local.TryGetValue(path, out var l);
                remote.TryGetValue(path, out var r);
                state.Entries.TryGetValue(path, out var b);
                if (IsFileTransfer(l, r, b))
                {
                    transfers.Add(path);
                    continue;
                }
                if (IsNewCloudFolder(l, r, b))
                {
                    folderPaths.Add(path);
                    continue;
                }
                await ProcessAsync(path, ct);
                ctx.Active.Clear(); // a cópia em conflito é enviada com outro caminho
            }

            if (folderPaths.Count > 0)
            {
                StartStep(ctx, SyncPhase.CreatingFolders, $"Criando {folderPaths.Count} pasta(s) na nuvem…");
                foreach (var level in folderPaths.GroupBy(p => p.Count(c => c == '/')).OrderBy(g => g.Key))
                    await RunParallelAsync([.. level], async (path, token) =>
                    {
                        await ProcessAsync(path, token);
                        ctx.FoldersDone++;
                        Emit(ctx);
                    }, ct);
            }

            if (transfers.Count > 0)
            {
                StartStep(ctx, SyncPhase.Transferring, $"Transferindo {transfers.Count} arquivo(s)…");
                await RunParallelAsync(transfers, async (path, token) =>
                {
                    await ProcessAsync(path, token);
                    ctx.FilesDone++;
                    Emit(ctx);
                }, ct);
            }

            // Proteção: muitas exclusões de uma vez costumam indicar algo errado. Só passa com confirmação.
            blocked = [];
            if (!allowMassDelete && pendingDeletes.Count > MassDeleteThreshold && pendingDeletes.Count > state.Entries.Count / 2)
            {
                blocked = pendingDeletes.Select(d => d.Path).ToList();
                Log?.Invoke(new LogEntry(LogKind.Conflict, $"{pendingDeletes.Count} exclusões aguardando confirmação", "Nenhuma foi feita."));
                pendingDeletes.Clear();
                pending.Clear();
            }

            // Fase 2: exclusões, de filhos para pais.
            ctx.DeletesTotal = pendingDeletes.Count;
            if (pendingDeletes.Count > 0) StartStep(ctx, SyncPhase.Deleting, $"Apagando {pendingDeletes.Count} item(ns)…");
            else Emit(ctx, force: true);
            // O OneDrive (e o Windows) não diferencia maiúsculas: renomear só a caixa não pode virar exclusão.
            var localNames = new HashSet<string>(local.Keys, StringComparer.OrdinalIgnoreCase);
            var remoteNames = new HashSet<string>(remote.Keys, StringComparer.OrdinalIgnoreCase);
            foreach (var (path, isLocal) in pendingDeletes.OrderByDescending(d => d.Path, StringComparer.Ordinal))
            {
                ct.ThrowIfCancellationRequested();
                ctx.Index++;
                ctx.DeletesDone++;
                var renamedCase = isLocal
                    ? OperatingSystem.IsWindows() && remoteNames.Contains(path)
                    : localNames.Contains(path);
                if (renamedCase)
                {
                    state.Entries.Remove(path);
                    pending.Remove(path);
                    continue;
                }
                try
                {
                    await DeleteAsync(ctx, rules, path, isLocal, ct);
                }
                catch (Exception e) when (e is not OperationCanceledException and not AuthRequiredException)
                {
                    ctx.Errors++;
                    Fail(path, $"Não foi possível apagar: {e.Message}");
                }
                pending.Remove(path);
                Publish();
                ctx.SaveEvery(20);
            }
        }
        finally
        {
            // Também ao pausar ou cancelar: o que já foi feito não é refeito.
            state.Save();
            index.Save();
        }

        Emit(ctx, force: true);
        return new SyncSummary(ctx.Uploaded, ctx.Downloaded, ctx.Deleted, ctx.Conflicts, ctx.Errors, blocked);
    }

    private void StartStep(RunContext ctx, SyncPhase phase, string message)
    {
        ctx.Phase = phase;
        Info(message);
        Emit(ctx, force: true);
    }

    /// <summary>
    /// Executa as transferências respeitando o limite atual. Tudo roda em um agendador exclusivo: só a
    /// espera pela rede se sobrepõe, então o estado da rodada nunca é alterado por duas threads juntas.
    /// </summary>
    private Task RunParallelAsync(List<string> paths, Func<string, CancellationToken, Task> process,
        CancellationToken ct)
    {
        async Task RunAsync()
        {
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var running = new List<Task>();

            async Task WaitOneAsync()
            {
                var done = await Task.WhenAny(running);
                running.Remove(done);
                await done; // repassa cancelamento e perda de login
            }

            try
            {
                foreach (var path in paths)
                {
                    while (running.Count >= graph.Throttle.Limit) await WaitOneAsync();
                    ct.ThrowIfCancellationRequested();
                    running.Add(process(path, stop.Token));
                }
                while (running.Count > 0) await WaitOneAsync();
            }
            finally
            {
                // Numa falha, ninguém pode continuar mexendo no estado depois que a rodada acabar.
                stop.Cancel();
                await Task.WhenAll(running).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing
                                                           | ConfigureAwaitOptions.ContinueOnCapturedContext);
            }
        }

        return Task.Factory.StartNew(RunAsync, CancellationToken.None, TaskCreationOptions.None,
            new ConcurrentExclusiveSchedulerPair().ExclusiveScheduler).Unwrap();
    }

    /// <summary>Envio ou download simples de um arquivo, que não depende da ordem.</summary>
    private static bool IsFileTransfer(LocalItem? l, DriveItem? r, SyncEntry? b)
    {
        if (l is { IsFolder: true } || r is { IsFolder: true }) return false;
        var (localChanged, remoteChanged) = Changes(l, r, b);
        if (l is not null && r is not null) return localChanged != remoteChanged;
        if (l is not null) return b is null || localChanged;
        return r is not null && (b is null || remoteChanged);
    }

    private static bool IsNewCloudFolder(LocalItem? l, DriveItem? r, SyncEntry? b) =>
        l is { IsFolder: true } && r is null && (b is null || Changes(l, r, b).Local);

    /// <summary>Existia dos dois lados e agora sumiu de um, sem mudar no outro.</summary>
    private static bool IsDeletion(LocalItem? l, DriveItem? r, SyncEntry? b)
    {
        if (b is null || (l is null) == (r is null)) return false;
        var (localChanged, remoteChanged) = Changes(l, r, b);
        return l is null ? !remoteChanged : !localChanged;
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

    /// <summary>Quantos bytes o item deve transferir (estimativa para a barra geral).</summary>
    private static long PlannedBytes(LocalItem? l, DriveItem? r, SyncEntry? b)
    {
        var (localChanged, remoteChanged) = Changes(l, r, b);
        if (l is not null && r is not null)
            return localChanged && !remoteChanged ? l.Size : r.IsFolder ? 0 : r.Size;
        if (l is not null) return b is null || localChanged ? l.Size : 0;
        return r is { IsFolder: false } && (b is null || remoteChanged) ? r.Size : 0;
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

    // ------------------------------------------------------------------ movidos

    /// <summary>
    /// Repete do outro lado o que foi movido e ajusta o retrato da rodada. O que falhar segue o caminho
    /// normal (apagar e transferir).
    /// </summary>
    private async Task ApplyMovesAsync(RunContext ctx, Dictionary<string, LocalItem> local, CancellationToken ct)
    {
        var state = ctx.State.Entries;
        var remote = ctx.Remote;
        try
        {
            foreach (var (from, to) in MoveDetector.InCloud(state, local, remote))
            {
                ct.ThrowIfCancellationRequested();
                var target = ctx.LocalPath(to);
                if (File.Exists(target) || Directory.Exists(target)) continue;
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    File.Move(ctx.LocalPath(from), target);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    Info($"Não foi possível mover \"{from}\": {e.Message}");
                    continue;
                }
                local[to] = local[from];
                local.Remove(from);
                // Mantém a versão antiga: se o conteúdo também mudou na nuvem, ele é baixado em seguida.
                state[to] = state[from];
                state.Remove(from);
                Info($"Movido no computador: {from} → {to}");
            }

            var moves = await MoveDetector.InComputerAsync(state, local, remote, async path =>
            {
                try { return await QuickXorHash.ComputeFileAsync(ctx.LocalPath(path), ct); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
            });
            foreach (var (from, to) in moves)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    await EnsureRemoteParentAsync(ctx, to, ct);
                    var slash = to.LastIndexOf('/');
                    var parentId = slash < 0 ? ctx.Cloud.RootId : remote[to[..slash]].Id;
                    var item = await graph.MoveAsync(remote[from].Id, parentId, to[(slash + 1)..], ct);
                    ctx.Cloud.Put(item);
                    remote.Remove(from);
                    remote[to] = item;
                    state.Remove(from);
                    Record(ctx, to, local[to], item);
                    Info($"Movido na nuvem: {from} → {to}");
                }
                catch (Exception e) when (e is not OperationCanceledException and not AuthRequiredException)
                {
                    Info($"Não foi possível mover \"{from}\" na nuvem ({e.Message}); será reenviado.");
                }
            }
        }
        finally
        {
            ctx.State.Save();
        }
    }

    // ------------------------------------------------------------------ ações

    private async Task PushAsync(RunContext ctx, string path, LocalItem l, CancellationToken ct)
    {
        await EnsureRemoteParentAsync(ctx, path, ct);
        DriveItem item;
        if (l.IsFolder)
        {
            Report(ctx, path, true, 0, 0);
            item = await graph.CreateFolderAsync(path, ct);
        }
        else
        {
            Report(ctx, path, true, 0, l.Size);
            item = await graph.UploadAsync(path, ctx.LocalPath(path), new DateTime(l.MtimeTicks, DateTimeKind.Utc),
                done => Report(ctx, path, true, done, l.Size), ct);
            ctx.Uploaded++;
            Done(LogKind.Upload, path, FormatSize.Of(l.Size));
        }
        ctx.Remote[path] = item;
        ctx.Cloud.Put(item);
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
        Done(LogKind.Download, path, FormatSize.Of(r.Size));
        Record(ctx, path, Stat(target)!, r);
    }

    private async Task DeleteAsync(RunContext ctx, IgnoreRules rules, string path, bool isLocal, CancellationToken ct)
    {
        // Pasta com marcador nunca é apagada daqui por causa da nuvem: o conteúdo ignorado só existe neste
        // computador. Sem estado salvo, ela e o marcador voltam para a nuvem na próxima rodada.
        if (isLocal && rules.Protects(path))
        {
            ctx.State.Entries.Remove(path);
            Info($"\"{path}\" foi mantida: tem um {IgnoreRules.Marker}.");
            return;
        }

        // Não apaga uma pasta se algo dentro dela foi mantido nesta rodada.
        var prefix = path + "/";
        var hasLiveChildren = ctx.State.Entries.Keys.Any(k => k.StartsWith(prefix, StringComparison.Ordinal));

        if (isLocal)
        {
            var target = ctx.LocalPath(path);
            // Antes de mexer no computador, confirma na nuvem que o item sumiu mesmo.
            var still = await graph.GetItemAsync(path, ct);
            if (!hasLiveChildren && still is not null && still.Name == Path.GetFileName(target))
            {
                RemoteIndex.Reset();
                ctx.Cloud.DeltaLink = null;
                Info($"\"{path}\" ainda existe na nuvem; nada foi apagado.");
                return;
            }
            if (Directory.Exists(target))
            {
                if (hasLiveChildren)
                {
                    // A pasta sumiu da nuvem mas tem conteúdo mantido: recria lá.
                    var item = await graph.CreateFolderAsync(path, ct);
                    ctx.Cloud.Put(item);
                    Record(ctx, path, Stat(target)!, item);
                    return;
                }
                if (Directory.EnumerateFileSystemEntries(target).Any()) Trash.Move(target);
                else Directory.Delete(target);
            }
            else if (File.Exists(target))
            {
                Trash.Move(target);
                ctx.Deleted++;
                Done(LogKind.Delete, path, "no computador → lixeira");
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
            await graph.DeleteAsync(entry.RemoteId, ct);
            ctx.Cloud.Remove(entry.RemoteId);
            if (!entry.IsFolder) { ctx.Deleted++; Done(LogKind.Delete, path, "na nuvem → lixeira do OneDrive"); }
        }
        ctx.State.Entries.Remove(path);
        Emit(ctx);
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
        Done(LogKind.Conflict, path, $"versão local salva como \"{conflictName}\"");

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
        var created = await graph.CreateFolderAsync(parent, ct);
        ctx.Cloud.Put(created);
        ctx.Remote[parent] = created;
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

    private static void ScanLocal(string root, string folder, Dictionary<string, LocalItem> result,
        Func<string, bool> skip, Action onDirectory)
    {
        var dir = new DirectoryInfo(Path.Combine(root, folder));
        if (!dir.Exists) return;
        result[folder] = new LocalItem(true, 0, 0);
        var stack = new Stack<(DirectoryInfo Dir, string Rel)>();
        stack.Push((dir, folder));
        while (stack.Count > 0)
        {
            var (current, rel) = stack.Pop();
            onDirectory();
            IEnumerable<FileSystemInfo> entries;
            try { entries = current.EnumerateFileSystemInfos().ToList(); }
            catch (UnauthorizedAccessException) { continue; }

            foreach (var entry in entries)
            {
                if (entry.LinkTarget is not null) continue; // ignora links simbólicos
                var path = $"{rel}/{entry.Name}";
                if (skip(path)) continue;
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
               || name.StartsWith("~$", StringComparison.Ordinal) // temporário do Office
               || name.Equals("desktop.ini", StringComparison.OrdinalIgnoreCase)
               || name.Equals("Thumbs.db", StringComparison.OrdinalIgnoreCase)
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

    private void Info(string message) => Log?.Invoke(new LogEntry(LogKind.Info, message));

    private void Done(LogKind kind, string path, string detail) => Log?.Invoke(new LogEntry(kind, path, detail));

    private void Fail(string path, string message) => Log?.Invoke(new LogEntry(LogKind.Error, path, message));

    /// <summary>Registra o andamento de um arquivo.</summary>
    private void Report(RunContext ctx, string path, bool upload, long done, long total)
    {
        var transfer = ctx.Active.Find(t => t.Path == path);
        if (transfer is null)
            ctx.Active.Add(transfer = new Transfer(path, ctx.Planned.GetValueOrDefault(path)));
        ctx.Transferred += Math.Max(0, done - transfer.Done);
        (transfer.Upload, transfer.Done, transfer.Total) = (upload, done, total);
        Emit(ctx, force: done == 0 || done >= total);
    }

    /// <summary>Avisa a interface, no máximo a cada 150 ms (a não ser que seja forçado).</summary>
    private void Emit(RunContext ctx, bool force = false)
    {
        if (!force && ctx.SinceReport.ElapsedMilliseconds < 150) return;
        ctx.SinceReport.Restart();
        // Mostra a transferência mais antiga, para um arquivo grande não sumir da tela.
        var shown = ctx.Active.FirstOrDefault();
        var current = ctx.Active.Sum(t => Math.Min(t.Done, t.Planned));
        Progress?.Invoke(new SyncProgress(ctx.Phase, ctx.CloudItems, ctx.LocalItems, ctx.Ignored,
            shown?.Path, shown?.Upload ?? false, shown?.Done ?? 0, shown?.Total ?? 0,
            ctx.Index, ctx.Count, Math.Min(ctx.BytesBefore + current, ctx.BytesTotal), ctx.BytesTotal, ctx.Transferred,
            ctx.Uploaded, ctx.Downloaded, ctx.Deleted, ctx.Conflicts, ctx.Errors, ctx.Active.Count,
            new StepCount(ctx.FoldersDone, ctx.FoldersTotal), new StepCount(ctx.FilesDone, ctx.FilesTotal),
            new StepCount(ctx.DeletesDone, ctx.DeletesTotal)));
    }

    private sealed class Transfer(string path, long planned)
    {
        public string Path { get; } = path;
        public long Planned { get; } = planned;
        public long Done, Total;
        public bool Upload;
    }

    private sealed class RunContext(string root, SyncState state)
    {
        private int _sinceSave;
        public SyncState State { get; } = state;
        public RemoteIndex Cloud { get; } = RemoteIndex.Load();
        public Dictionary<string, DriveItem> Remote { get; } = new(StringComparer.Ordinal);
        public System.Diagnostics.Stopwatch SinceReport { get; } = System.Diagnostics.Stopwatch.StartNew();
        public List<Transfer> Active { get; } = [];
        public Dictionary<string, long> Planned { get; } = new(StringComparer.Ordinal);
        public int Uploaded, Downloaded, Deleted, Conflicts, Errors, Index, Count;
        public int CloudItems, LocalItems, Ignored;
        public int FoldersDone, FoldersTotal, FilesDone, FilesTotal, DeletesDone, DeletesTotal;
        public long BytesBefore, BytesTotal, Transferred;
        public SyncPhase Phase;

        public string LocalPath(string rel) => Path.Combine(root, rel);

        public void SaveEvery(int n)
        {
            if (++_sinceSave < n) return;
            _sinceSave = 0;
            State.Save();
        }
    }
}
