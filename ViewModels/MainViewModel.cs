using System.Collections.ObjectModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LenoDrive.Services;

namespace LenoDrive.ViewModels;

public partial class MainViewModel : ViewModelBase, IFolderTreeHost
{
    private const int MaxLogLines = 500;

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
        _engine.Log += message => Dispatcher.UIThread.Post(() => AddLog(message));
        _engine.Progress += p => Dispatcher.UIThread.Post(() => OnProgress(p));
        _selected = new HashSet<string>(_settings.SelectedFolders, StringComparer.Ordinal);

        LocalRoot = _settings.LocalRoot;
        AutoSync = _settings.AutoSync;
        IsSignedIn = _auth.IsSignedIn;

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
    [NotifyPropertyChangedFor(nameof(IsIdle))]
    public partial bool IsSyncing { get; set; }

    public bool IsIdle => !IsSyncing;

    [ObservableProperty] public partial bool IsBusy { get; set; }
    [ObservableProperty] public partial string SignInError { get; set; } = "";
    [ObservableProperty] public partial string StatusText { get; set; } = "";
    [ObservableProperty] public partial string SelectionText { get; set; } = "";

    [ObservableProperty] public partial SyncStatus Status { get; set; }
    [ObservableProperty] public partial bool HasTransfer { get; set; }
    [ObservableProperty] public partial double ProgressPercent { get; set; }
    [ObservableProperty] public partial bool HasBlockedDeletes { get; set; }
    [ObservableProperty] public partial string BlockedText { get; set; } = "";

    public ObservableCollection<FolderNode> Folders { get; } = [];
    public ObservableCollection<string> LogLines { get; } = [];

    partial void OnAutoSyncChanged(bool value)
    {
        _settings.AutoSync = value;
        _settings.Save();
        ApplyAutoSync();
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
                ? $"{name} — {FormatSize(q.Used)} de {FormatSize(q.Total)} usados"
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
        if (!IsSignedIn) return;
        if (IsSyncing)
        {
            _rerunRequested = true;
            return;
        }

        IsSyncing = true;
        Status = SyncStatus.Syncing;
        _syncCts = new CancellationTokenSource();
        StatusText = "Sincronizando…";
        var hadErrors = false;
        try
        {
            do
            {
                _rerunRequested = false;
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
                AddLog(parts.Count == 0 ? "Tudo sincronizado." : "Concluído: " + string.Join(", ", parts));
            } while (_rerunRequested && !_syncCts.IsCancellationRequested);

            StatusText = hadErrors
                ? $"Concluído com erros às {DateTime.Now:HH:mm}"
                : $"Sincronizado às {DateTime.Now:HH:mm}";
        }
        catch (OperationCanceledException)
        {
            AddLog("Sincronização cancelada.");
            StatusText = "Sincronização cancelada";
        }
        catch (AuthRequiredException e)
        {
            HandleAuthLost(e);
            StatusText = "";
        }
        catch (Exception e)
        {
            AddLog($"Erro: {e.Message}");
            StatusText = "Erro na última sincronização";
            hadErrors = true;
        }
        finally
        {
            _syncCts.Dispose();
            _syncCts = null;
            IsSyncing = false;
            HasTransfer = false;
            Status = hadErrors ? SyncStatus.Error : SyncStatus.Idle;
        }
    }

    private void OnProgress(SyncProgress p)
    {
        HasTransfer = p.Total > 0;
        ProgressPercent = p.Total > 0 ? p.Done * 100.0 / p.Total : 0;
        var name = Path.GetFileName(p.Path);
        var arrow = p.Upload ? "↑" : "↓";
        var size = p.Total > 0 ? $" · {FormatSize(p.Done)} de {FormatSize(p.Total)}" : "";
        var count = p.Count > 1 ? $" · {p.Index} de {p.Count}" : "";
        StatusText = $"{arrow} {name}{size}{count}";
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
    private void CancelSync() => _syncCts?.Cancel();

    private void ApplyAutoSync()
    {
        _watcher?.Dispose();
        _watcher = null;
        _timer.Stop();
        if (!AutoSync || !IsSignedIn) return;

        _timer.Start();
        try
        {
            Directory.CreateDirectory(LocalRoot);
            _watcher = new FileSystemWatcher(LocalRoot) { IncludeSubdirectories = true };
            FileSystemEventHandler onChange = (_, e) =>
            {
                if (e.Name?.EndsWith(".odpart", StringComparison.Ordinal) == true) return;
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

    private void AddLog(string message)
    {
        LogLines.Insert(0, $"{DateTime.Now:HH:mm:ss}  {message}");
        while (LogLines.Count > MaxLogLines)
            LogLines.RemoveAt(LogLines.Count - 1);
    }

    private static string FormatSize(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double value = bytes;
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1) { value /= 1024; unit++; }
        return $"{value:0.#} {units[unit]}";
    }
}

public enum SyncStatus
{
    Idle,
    Syncing,
    Error,
}
