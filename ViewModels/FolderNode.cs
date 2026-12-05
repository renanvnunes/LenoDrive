using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using LenoDrive.Services;

namespace LenoDrive.ViewModels;

/// <summary>Uma pasta da nuvem na árvore de seleção. Os filhos são carregados ao expandir.</summary>
public partial class FolderNode : ViewModelBase
{
    private readonly IFolderTreeHost _host;
    private bool _loaded;
    private bool _suppress;

    public FolderNode(IFolderTreeHost host, string name, string path, bool mayHaveChildren, bool isPlaceholder = false)
    {
        _host = host;
        Name = name;
        Path = path;
        IsPlaceholder = isPlaceholder;
        if (mayHaveChildren)
            Children.Add(new FolderNode(host, "Carregando…", "", false, isPlaceholder: true));
    }

    public string Name { get; }
    public string Path { get; }
    public bool IsPlaceholder { get; }
    public bool ShowCheckBox => !IsPlaceholder;
    public ObservableCollection<FolderNode> Children { get; } = [];

    [ObservableProperty] public partial bool IsChecked { get; set; }

    /// <summary>Marcada porque uma pasta acima está marcada (não pode ser desmarcada isoladamente).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanToggle))]
    public partial bool IsInherited { get; set; }

    public bool CanToggle => !IsInherited && !IsPlaceholder;

    [ObservableProperty] public partial bool IsExpanded { get; set; }

    partial void OnIsCheckedChanged(bool value)
    {
        if (_suppress || IsInherited) return;
        _host.OnFolderToggled(this, value);
        foreach (var child in Children)
            child.SetInherited(value);
    }

    internal void SetInherited(bool inherited)
    {
        if (IsPlaceholder) return;
        _suppress = true;
        IsInherited = inherited;
        IsChecked = inherited || _host.IsSelected(Path);
        _suppress = false;
        foreach (var child in Children)
            child.SetInherited(inherited || IsChecked);
    }

    internal void SetCheckedSilently(bool value)
    {
        _suppress = true;
        IsChecked = value;
        _suppress = false;
    }

    partial void OnIsExpandedChanged(bool value)
    {
        if (value && !_loaded)
            _ = LoadChildrenAsync();
    }

    private async Task LoadChildrenAsync()
    {
        _loaded = true;
        try
        {
            var items = await _host.LoadFoldersAsync(Path);
            Children.Clear();
            foreach (var item in items)
            {
                var child = _host.CreateNode(item, $"{Path}/{item.Name}");
                if (IsChecked) child.SetInherited(true);
                Children.Add(child);
            }
        }
        catch (Exception e)
        {
            _loaded = false;
            Children.Clear();
            Children.Add(new FolderNode(_host, $"Erro: {e.Message}", "", false, isPlaceholder: true));
        }
    }
}

public interface IFolderTreeHost
{
    Task<List<DriveItem>> LoadFoldersAsync(string path);
    FolderNode CreateNode(DriveItem item, string path);
    bool IsSelected(string path);
    void OnFolderToggled(FolderNode node, bool isChecked);
}
