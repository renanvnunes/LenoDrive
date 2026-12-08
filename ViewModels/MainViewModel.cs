using System.Collections.ObjectModel;
using System.Diagnostics;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LenoDrive.Services;

namespace LenoDrive.ViewModels;

public partial class MainViewModel : ViewModelBase, IFolderTreeHost
{
    private const int MaxLogLines = 500;
    private static readonly TimeSpan SpeedWindow = TimeSpan.FromSeconds(8);

    private readonly AppSettings _settings = AppSettings.Load();
    private readonly AuthService _auth;
    private readonly GraphClient _graph;
    private readonly SyncEngine _engine;
    private readonly HashSet<string> _selected;
    private readonly DispatcherTimer _timer = new();
    private readonly DispatcherTimer _debounce = new() { Interval = TimeSpan.FromSeconds(10) };
    private FileSystemWatcher? _watcher;
    private CancellationTokenSource? _syncCts;
    private bool _rerunRequested;
    private CancellationTokenSource? _signInCts;
    private List<string> _blockedDeletes = [];
    private bool _restartRequested;
    private readonly DispatcherTimer _clock = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly Stopwatch _elapsed = new();
    private readonly Queue<(TimeSpan At, long Bytes)> _samples = new();
    private SyncProgress? _last;

    public MainViewModel()
    {
        var http = new HttpClient(new SocketsHttpHandler { ConnectTimeout = TimeSpan.FromSeconds(30) })
        {
            Timeout = Timeout.InfiniteTimeSpan,
        };
        _auth = new AuthService(http)
        {
            ClientId = string.IsNullOrWhiteSpace(_settings.ClientId) ? AppSettings.DefaultClientId : _settings.ClientId,
        };
        _graph = new GraphClient(http, _auth);
        _engine = new SyncEngine(_graph);
        _engine.Log += entry => Dispatcher.UIThread.Post(() => AddLog(entry));
        _engine.Progress += p => Dispatcher.UIThread.Post(() => OnProgress(p));
        _selected = new HashSet<string>(_settings.SelectedFolders, StringComparer.Ordinal);

        LocalRoot = _settings.LocalRoot;
        AutoSync = _settings.AutoSync;
        IsSignedIn = _auth.IsSignedIn;
        IsPaused = _settings.Paused;
        if (IsPaused) ShowPaused();

        IgnoredPatterns = new ObservableCollection<string>(_settings.IgnoredPatterns);
        _clock.Tick += (_, _) => UpdateTiming();

        var updates = new DispatcherTimer { Interval = TimeSpan.FromHours(6) };
        updates.Tick += (_, _) => _ = CheckUpdateAsync(http);
        updates.Start();
        _ = CheckUpdateAsync(http);

        _timer.Interval = TimeSpan.FromMinutes(Math.Max(1, _settings.IntervalMinutes));
        _timer.Tick += (_, _) => _ = SyncNowAsync();
        _debounce.Tick += (_, _) => { _debounce.Stop(); _ = SyncNowAsync(); };

        if (IsSignedIn)
            Dispatcher.UIThread.Post(async () =>
            {
                await LoadAccountAsync();
                ApplyAutoSync();
                if (AutoSync) await SyncNowAsync();
            });
    }

    // ------------------------------------------------------------------ propriedades

    [ObservableProperty] public partial string LocalRoot { get; set; } = "";
    [ObservableProperty] public partial bool AutoSync { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSignedOut))]
    public partial bool IsSignedIn { get; set; }

    public bool IsSignedOut => !IsSignedIn;

    [ObservableProperty] public partial string AccountText { get; set; } = "Não conectado";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsIdle), nameof(CanSync))]
    public partial bool IsSyncing { get; set; }

    public bool IsIdle => !IsSyncing;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsNotPaused), nameof(CanSync))]
    public partial bool IsPaused { get; set; }

    public bool IsNotPaused => !IsPaused;
    public bool CanSync => !IsSyncing && !IsPaused;

    [ObservableProperty] public partial bool IsBusy { get; set; }
    [ObservableProperty] public partial string SignInError { get; set; } = "";
    [ObservableProperty] public partial string StatusText { get; set; } = "";
    [ObservableProperty] public partial string SelectionText { get; set; } = "";

    [ObservableProperty] public partial SyncStatus Status { get; set; }
    [ObservableProperty] public partial bool HasTransfer { get; set; }
    [ObservableProperty] public partial double ProgressPercent { get; set; }

    // Painel de sincronização
    [ObservableProperty] public partial string HeadlineText { get; set; } = "Aguardando sincronização";
    [ObservableProperty] public partial string DetailText { get; set; } = "";
    [ObservableProperty] public partial string TimingText { get; set; } = "";
    [ObservableProperty] public partial string FileText { get; set; } = "";
    [ObservableProperty] public partial string FileFolderText { get; set; } = "";
    [ObservableProperty] public partial string FileSizeText { get; set; } = "";
    [ObservableProperty] public partial double OverallPercent { get; set; }
    [ObservableProperty] public partial bool IsOverallUnknown { get; set; }
    [ObservableProperty] public partial int UploadedCount { get; set; }
    [ObservableProperty] public partial int DownloadedCount { get; set; }
    [ObservableProperty] public partial int DeletedCount { get; set; }
    [ObservableProperty] public partial int ConflictCount { get; set; }
    [ObservableProperty] public partial int ErrorCount { get; set; }
    [ObservableProperty] public partial int IgnoredCount { get; set; }

    // Atividade
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(VisibleLog))]
    public partial bool OnlyProblems { get; set; }

    // Nova versão
    [ObservableProperty] public partial bool HasUpdate { get; set; }
    [ObservableProperty] public partial string UpdateText { get; set; } = "";

    // Itens ignorados
    [ObservableProperty] public partial bool IsIgnoreOpen { get; set; }
    [ObservableProperty] public partial string NewPattern { get; set; } = "";
    [ObservableProperty] public partial string PatternError { get; set; } = "";
    public ObservableCollection<string> IgnoredPatterns { get; }
    [ObservableProperty] public partial bool HasBlockedDeletes { get; set; }
    [ObservableProperty] public partial string BlockedText { get; set; } = "";

    public ObservableCollection<FolderNode> Folders { get; } = [];
    private readonly ObservableCollection<LogItem> _log = [];
    private readonly ObservableCollection<LogItem> _problems = [];
    public ObservableCollection<LogItem> VisibleLog => OnlyProblems ? _problems : _log;

    partial void OnAutoSyncChanged(bool value)
    {
        _settings.AutoSync = value;
        _settings.Save();
        ApplyAutoSync();
    }

    // ------------------------------------------------------------------ nova versão

    private async Task CheckUpdateAsync(HttpClient http)
    {
        if (await UpdateChecker.FindNewerAsync(http) is not { } version) return;
        UpdateText = $"Baixar versão {version}";
        HasUpdate = true;
    }

    [RelayCommand]
    private void OpenUpdate()
    {
        try
        {
            Process.Start(new ProcessStartInfo("xdg-open", UpdateChecker.DownloadPage))?.Dispose();
        }
        catch (Exception e)
        {
            AddLog($"Não foi possível abrir o navegador ({e.Message}). Acesse {UpdateChecker.DownloadPage}");
        }
    }

    // ------------------------------------------------------------------ conta

    [RelayCommand]
    private async Task SignInAsync()
    {
        IsBusy = true;
        SignInError = "";
        _signInCts = new CancellationTokenSource();
        try
        {
            await _auth.SignInAsync(_signInCts.Token);
            IsSignedIn = true;
            AddLog("Conectado.");
            await LoadAccountAsync();
            ApplyAutoSync();
        }
        catch (OperationCanceledException)
        {
            // cancelado pelo usuário ou tempo esgotado: volta para a tela de boas-vindas
        }
        catch (Exception e)
        {
            SignInError = $"Não foi possível entrar: {e.Message}";
            AddLog(SignInError);
        }
        finally
        {
            _signInCts.Dispose();
            _signInCts = null;
            IsBusy = false;
        }
    }

    [RelayCommand]
    private void CancelSignIn() => _signInCts?.Cancel();

    [RelayCommand]
    private void SignOut()
    {
        _syncCts?.Cancel();
        _auth.SignOut();
        IsSignedIn = false;
        AccountText = "Não conectado";
        Folders.Clear();
        ApplyAutoSync();
        AddLog("Desconectado.");
    }

    private async Task LoadAccountAsync()
    {
        try
        {
            var drive = await _graph.GetDriveAsync(CancellationToken.None);
            var name = drive.Owner?.User?.DisplayName ?? "conta Microsoft";
            AccountText = drive.Quota is { Total: > 0 } q
                ? $"{name} — {FormatSize.Of(q.Used)} de {FormatSize.Of(q.Total)} usados"
                : name;
            await RefreshFoldersAsync();
        }
        catch (AuthRequiredException e)
        {
            HandleAuthLost(e);
        }
        catch (Exception e)
        {
            AddLog($"Erro ao ler a conta: {e.Message}");
        }
    }

    // ------------------------------------------------------------------ pastas

    public void SetLocalRoot(string path)
    {
        if (path == LocalRoot) return;
        LocalRoot = path;
        _settings.LocalRoot = path;
        _settings.Save();
        AddLog($"Pasta local: {path}");
        ApplyAutoSync();
    }

    [RelayCommand]
    private async Task RefreshFoldersAsync()
    {
        try
        {
            var items = await LoadFoldersAsync("");
            Folders.Clear();
            foreach (var item in items)
                Folders.Add(CreateNode(item, item.Name));
            UpdateSelectionText();
        }
        catch (AuthRequiredException e)
        {
            HandleAuthLost(e);
        }
        catch (Exception e)
        {
            AddLog($"Erro ao listar pastas: {e.Message}");
        }
    }

    public async Task<List<DriveItem>> LoadFoldersAsync(string path) =>
        (await _graph.ListChildrenAsync(path, CancellationToken.None))
        .Where(i => i.IsFolder)
        .OrderBy(i => i.Name, StringComparer.CurrentCultureIgnoreCase)
        .ToList();

    public FolderNode CreateNode(DriveItem item, string path)
    {
        var node = new FolderNode(this, item.Name, path, item.Folder?.ChildCount > 0);
        node.SetCheckedSilently(_selected.Contains(path));
        // Expande automaticamente até as pastas selecionadas que estão mais fundo.
        if (_selected.Any(s => s.StartsWith(path + "/", StringComparison.Ordinal)))
            node.IsExpanded = true;
        return node;
    }

    public bool IsSelected(string path) => _selected.Contains(path);

    public void OnFolderToggled(FolderNode node, bool isChecked)
    {
        if (isChecked)
        {
            _selected.RemoveWhere(s => s.StartsWith(node.Path + "/", StringComparison.Ordinal));
            _selected.Add(node.Path);
        }
        else
        {
            _selected.Remove(node.Path);
        }
        _settings.SelectedFolders = AppSettings.Normalize(_selected);
        _settings.Save();
        UpdateSelectionText();
        if (AutoSync && isChecked) _debounce.Start();
    }

    private void UpdateSelectionText() =>
        SelectionText = _selected.Count == 0
            ? "Nenhuma pasta selecionada"
            : $"{_selected.Count} pasta(s): {string.Join(", ", AppSettings.Normalize(_selected))}";

    // ------------------------------------------------------------------ sincronização

    [RelayCommand]
    private Task SyncNowAsync() => RunSyncAsync(allowMassDelete: false);

    /// <summary>Confirma as exclusões bloqueadas pela trava e sincroniza.</summary>
    [RelayCommand]
    private async Task ConfirmDeletesAsync()
    {
        AddLog($"Exclusões confirmadas ({_blockedDeletes.Count}).");
        await RunSyncAsync(allowMassDelete: true);
    }

    /// <summary>Desfaz as exclusões bloqueadas: os itens voltam do lado onde ainda existem.</summary>
    [RelayCommand]
    private async Task RestoreDeletedAsync()
    {
        SyncEngine.Forget(_settings.LocalRoot, _blockedDeletes);
        AddLog($"Restaurando {_blockedDeletes.Count} item(ns).");
        SetBlockedDeletes([]);
        await RunSyncAsync(allowMassDelete: false);
    }

    private async Task RunSyncAsync(bool allowMassDelete)
    {
        if (!IsSignedIn || IsPaused) return;
        if (IsSyncing)
        {
            _rerunRequested = true;
            return;
        }

        IsSyncing = true;
        Status = SyncStatus.Syncing;
        _clock.Start();
        _syncCts = new CancellationTokenSource();
        StatusText = "Sincronizando…";
        var hadErrors = false;
        try
        {
            do
            {
                _rerunRequested = false;
                ResetPanel();
                var settings = _settings;
                var allow = allowMassDelete;
                allowMassDelete = false; // a confirmação vale só para uma rodada
                var summary = await Task.Run(() => _engine.RunAsync(settings, allow, _syncCts.Token));
                SetBlockedDeletes(summary.BlockedDeletes);
                hadErrors = summary.Errors > 0;
                var parts = new List<string>();
                if (summary.Uploaded > 0) parts.Add($"{summary.Uploaded} enviado(s)");
                if (summary.Downloaded > 0) parts.Add($"{summary.Downloaded} baixado(s)");
                if (summary.Deleted > 0) parts.Add($"{summary.Deleted} apagado(s)");
                if (summary.Conflicts > 0) parts.Add($"{summary.Conflicts} conflito(s)");
                if (summary.Errors > 0) parts.Add($"{summary.Errors} erro(s)");
                var result = parts.Count == 0 ? "Tudo sincronizado." : "Concluído: " + string.Join(", ", parts);
                AddLog(result);
                HeadlineText = summary.Errors > 0 ? "Concluído com erros" : "Tudo sincronizado";
                DetailText = $"{DateTime.Now:HH:mm} · durou {FormatDuration(_elapsed.Elapsed)}" +
                             (_last is { } p ? $" · {p.CloudItems} itens na nuvem, {p.LocalItems} no computador" : "");
            } while (_rerunRequested && !_syncCts.IsCancellationRequested);

            StatusText = hadErrors
                ? $"Concluído com erros às {DateTime.Now:HH:mm}"
                : $"Sincronizado às {DateTime.Now:HH:mm}";
        }
        catch (OperationCanceledException)
        {
            if (IsPaused)
            {
                ShowPaused();
            }
            else
            {
                AddLog("Sincronização cancelada.");
                StatusText = HeadlineText = "Sincronização cancelada";
                DetailText = "";
            }
        }
        catch (AuthRequiredException e)
        {
            HandleAuthLost(e);
            StatusText = "";
        }
        catch (Exception e)
        {
            AddLog(new LogEntry(LogKind.Error, "Sincronização interrompida", e.Message));
            StatusText = HeadlineText = "Erro na última sincronização";
            DetailText = e.Message;
            hadErrors = true;
        }
        finally
        {
            _syncCts.Dispose();
            _syncCts = null;
            IsSyncing = false;
            HasTransfer = false;
            Status = hadErrors ? SyncStatus.Error : SyncStatus.Idle;
            _clock.Stop();
            _elapsed.Stop();
            TimingText = "";
            if (IsPaused) ShowPaused(); // pausa pedida quando a rodada já estava terminando
        }

        // As regras de ignorados mudaram no meio da rodada: recomeça já com as novas.
        if (_restartRequested)
        {
            _restartRequested = false;
            await RunSyncAsync(allowMassDelete: false);
        }
    }

    private void ResetPanel()
    {
        _last = null;
        _samples.Clear();
        _elapsed.Restart();
        HeadlineText = "Sincronizando…";
        DetailText = TimingText = "";
        HasTransfer = false;
        IsOverallUnknown = true;
        OverallPercent = 0;
        UploadedCount = DownloadedCount = DeletedCount = ConflictCount = ErrorCount = IgnoredCount = 0;
    }

    private void OnProgress(SyncProgress p)
    {
        _last = p;
        UploadedCount = p.Uploaded;
        DownloadedCount = p.Downloaded;
        DeletedCount = p.Deleted;
        ConflictCount = p.Conflicts;
        ErrorCount = p.Errors;
        IgnoredCount = p.Ignored;
        // Avisos que chegam depois do fim da rodada só atualizam os contadores.
        if (!IsSyncing) return;

        IsOverallUnknown = p.Phase is SyncPhase.ReadingCloud or SyncPhase.ReadingLocal;
        OverallPercent = Fraction(p) * 100;
        (HeadlineText, DetailText) = p.Phase switch
        {
            SyncPhase.ReadingCloud => ("Lendo a nuvem…", $"{p.CloudItems} itens encontrados"),
            SyncPhase.ReadingLocal => ("Lendo a pasta local…", $"{p.LocalItems} itens no computador · {p.CloudItems} na nuvem"),
            SyncPhase.Deleting => ("Aplicando exclusões…", ""),
            _ => (p.Count == 0 ? "Conferindo…" : $"Sincronizando {Math.Max(1, p.Index)} de {p.Count}",
                p.BytesTotal > 0 ? $"{FormatSize.Of(p.BytesDone)} de {FormatSize.Of(p.BytesTotal)} · {OverallPercent:0}%" : ""),
        };

        HasTransfer = p.Path is not null;
        if (p.Path is not null)
        {
            FileText = $"{(p.Upload ? "↑" : "↓")} {Path.GetFileName(p.Path)}";
            FileFolderText = ParentOf(p.Path);
            FileSizeText = $"{FormatSize.Of(p.FileDone)} de {FormatSize.Of(p.FileTotal)}";
            ProgressPercent = p.FileTotal > 0 ? p.FileDone * 100.0 / p.FileTotal : 100;
        }
        StatusText = p.Phase == SyncPhase.Syncing && p.Count > 0 ? $"{HeadlineText} ({OverallPercent:0}%)" : HeadlineText;

        _samples.Enqueue((_elapsed.Elapsed, p.Transferred));
        UpdateTiming();
    }

    /// <summary>
    /// Fração concluída. Cada item pesa um pouco além dos bytes, porque milhares de arquivos
    /// pequenos demoram mais pelo número de chamadas do que pelo tamanho.
    /// </summary>
    private static double Fraction(SyncProgress p)
    {
        const long perItem = 256 * 1024;
        var total = p.BytesTotal + p.Count * perItem;
        if (total == 0) return 0;
        var done = p.BytesDone + Math.Max(0, p.Index - (p.Path is null ? 0 : 1)) * perItem;
        return Math.Clamp((double)done / total, 0, 1);
    }

    /// <summary>Tempo decorrido, velocidade e estimativa do que falta.</summary>
    private void UpdateTiming()
    {
        if (!IsSyncing) return;
        var now = _elapsed.Elapsed;
        var parts = new List<string> { $"há {FormatDuration(now)}" };

        while (_samples.Count > 1 && now - _samples.Peek().At > SpeedWindow)
            _samples.Dequeue();
        if (_last is { Phase: SyncPhase.Syncing } p)
        {
            var (at, bytes) = _samples.Count > 0 ? _samples.Peek() : (now, p.Transferred);
            if ((now - at).TotalSeconds >= 1 && p.Transferred > bytes)
                parts.Add($"{FormatSize.Of((long)((p.Transferred - bytes) / (now - at).TotalSeconds))}/s");

            var fraction = Fraction(p);
            if (now.TotalSeconds > 15 && fraction > 0.01)
                parts.Add($"faltam ~{FormatDuration(now * ((1 - fraction) / fraction))}");
        }
        TimingText = string.Join(" · ", parts);
    }

    private static string FormatDuration(TimeSpan t) =>
        t.TotalHours >= 1 ? $"{(int)t.TotalHours} h {t.Minutes} min"
        : t.TotalMinutes >= 1 ? $"{t.Minutes} min {t.Seconds} s"
        : $"{t.Seconds} s";

    private static string ParentOf(string path) =>
        path.LastIndexOf('/') is var slash and >= 0 ? path[..slash] : "";

    // ------------------------------------------------------------------ itens ignorados

    [RelayCommand]
    private void OpenIgnore()
    {
        PatternError = "";
        IsIgnoreOpen = true;
    }

    [RelayCommand]
    private void CloseIgnore()
    {
        IsIgnoreOpen = false;
        if (IgnoredPatterns.SequenceEqual(_settings.IgnoredPatterns)) return;

        // Lista nova (em vez de alterar a antiga), que pode estar em uso pela sincronização.
        _settings.IgnoredPatterns = [.. IgnoredPatterns];
        _settings.Save();
        ApplyAutoSync();
        AddLog("Lista de ignorados atualizada.");
        if (IsSyncing)
        {
            _restartRequested = true;
            _syncCts?.Cancel();
        }
        else if (AutoSync)
        {
            _ = SyncNowAsync();
        }
    }

    [RelayCommand]
    private void AddPattern()
    {
        var pattern = IgnoreRules.Clean(NewPattern);
        if (pattern.Length == 0) return;
        if (pattern.All(c => c is '*' or '?' or '/'))
        {
            PatternError = "Esse padrão ignoraria tudo.";
            return;
        }
        if (!IgnoredPatterns.Contains(pattern))
            IgnoredPatterns.Insert(0, pattern);
        NewPattern = PatternError = "";
    }

    [RelayCommand]
    private void RemovePattern(string pattern) => IgnoredPatterns.Remove(pattern);

    /// <summary>Acrescenta os padrões de fábrica que faltarem, sem tirar os do usuário.</summary>
    [RelayCommand]
    private void RestoreDefaultPatterns()
    {
        foreach (var pattern in IgnoreRules.Defaults.Where(p => !IgnoredPatterns.Contains(p)))
            IgnoredPatterns.Add(pattern);
    }

    private void SetBlockedDeletes(IReadOnlyList<string> paths)
    {
        _blockedDeletes = paths.ToList();
        HasBlockedDeletes = _blockedDeletes.Count > 0;
        if (!HasBlockedDeletes) return;

        // Mostra os itens de nível mais alto (ex.: a pasta, não cada arquivo dentro dela).
        var top = _blockedDeletes
            .Where(p => !_blockedDeletes.Any(o => p.StartsWith(o + "/", StringComparison.Ordinal)))
            .Take(4)
            .Select(p => $"“{p}”");
        var more = _blockedDeletes.Count > 4 ? "…" : "";
        BlockedText = $"{_blockedDeletes.Count} item(ns) foram apagados de um lado e seriam apagados do outro: " +
                      string.Join(", ", top) + more;
    }

    [RelayCommand]
    private void Pause()
    {
        SetPaused(true);
        _debounce.Stop();
        _syncCts?.Cancel();
        ApplyAutoSync();
        ShowPaused();
        AddLog("Sincronização pausada.");
    }

    [RelayCommand]
    private async Task ResumeAsync()
    {
        SetPaused(false);
        ApplyAutoSync();
        StatusText = HeadlineText = "Aguardando sincronização";
        DetailText = "";
        AddLog("Sincronização retomada.");
        // A rodada pausada pode ainda estar encerrando: nesse caso, recomeça quando ela sair.
        if (IsSyncing) _restartRequested = true;
        else await SyncNowAsync();
    }

    private void SetPaused(bool paused)
    {
        IsPaused = _settings.Paused = paused;
        _settings.Save();
    }

    private void ShowPaused()
    {
        StatusText = HeadlineText = "Sincronização pausada";
        DetailText = "Clique em Retomar para continuar";
    }

    [RelayCommand]
    private void CancelSync() => _syncCts?.Cancel();

    private void ApplyAutoSync()
    {
        _watcher?.Dispose();
        _watcher = null;
        _timer.Stop();
        if (!AutoSync || !IsSignedIn || IsPaused) return;

        _timer.Start();
        try
        {
            Directory.CreateDirectory(LocalRoot);
            _watcher = new FileSystemWatcher(LocalRoot) { IncludeSubdirectories = true };
            var rules = new IgnoreRules(_settings.IgnoredPatterns);
            FileSystemEventHandler onChange = (_, e) =>
            {
                if (e.Name?.EndsWith(".odpart", StringComparison.Ordinal) == true) return;
                // Mudanças só em itens ignorados (ex.: um build rodando) não disparam sincronização.
                // Em renomeações vale o nome novo e o antigo.
                var folders = _settings.SelectedFolders;
                if (e.Name is not null && rules.Excludes(e.Name, folders)
                    && (e is not RenamedEventArgs { OldName: { } old } || rules.Excludes(old, folders))) return;
                Dispatcher.UIThread.Post(() => { _debounce.Stop(); _debounce.Start(); });
            };
            _watcher.Changed += onChange;
            _watcher.Created += onChange;
            _watcher.Deleted += onChange;
            _watcher.Renamed += (s, e) => onChange(s, e);
            _watcher.EnableRaisingEvents = true;
        }
        catch (Exception e)
        {
            AddLog($"Não foi possível monitorar a pasta local ({e.Message}). Sincronizando só a cada {_timer.Interval.TotalMinutes:0} min.");
        }
    }

    private void HandleAuthLost(Exception e)
    {
        AddLog(e.Message);
        IsSignedIn = false;
        AccountText = "Não conectado";
        ApplyAutoSync();
    }

    private void AddLog(string message) => AddLog(new LogEntry(LogKind.Info, message));

    private void AddLog(LogEntry entry)
    {
        var item = new LogItem(entry, DateTime.Now);
        Prepend(_log, item);
        if (entry.Kind is LogKind.Error or LogKind.Conflict)
            Prepend(_problems, item);
    }

    private static void Prepend(ObservableCollection<LogItem> list, LogItem item)
    {
        list.Insert(0, item);
        while (list.Count > MaxLogLines)
            list.RemoveAt(list.Count - 1);
    }
}

public enum SyncStatus
{
    Idle,
    Syncing,
    Error,
}
