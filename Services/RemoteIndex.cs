using System.Net;
using System.Text.Json;

namespace LenoDrive.Services;

public sealed class RemoteNode
{
    public string ParentId { get; set; } = "";
    public string Name { get; set; } = "";
    public bool IsFolder { get; set; }
    public long Size { get; set; }
    public string Version { get; set; } = "";
    public string? Hash { get; set; }
    public DateTimeOffset? Modified { get; set; }
}

/// <summary>
/// Cópia local da árvore da nuvem, atualizada pela consulta "delta" da Graph: depois da primeira vez,
/// só o que mudou é pedido. Só é gravada junto com o link da próxima consulta.
/// </summary>
public sealed class RemoteIndex
{
    public string RootId { get; set; } = "";
    public string? DeltaLink { get; set; }
    public Dictionary<string, RemoteNode> Nodes { get; set; } = new(StringComparer.Ordinal);

    private ILookup<string, string>? _children;

    public static RemoteIndex Load()
    {
        try
        {
            if (File.Exists(AppPaths.RemoteIndexFile))
                return JsonSerializer.Deserialize(File.ReadAllText(AppPaths.RemoteIndexFile), AppJsonContext.Default.RemoteIndex)
                       ?? new RemoteIndex();
        }
        catch (JsonException) { }
        return new RemoteIndex();
    }

    public void Save() =>
        AppPaths.WriteAtomic(AppPaths.RemoteIndexFile, JsonSerializer.Serialize(this, AppJsonContext.Default.RemoteIndex));

    /// <summary>Descarta o índice: a próxima consulta lê a nuvem inteira.</summary>
    public static void Reset() => File.Delete(AppPaths.RemoteIndexFile);

    /// <summary>Aplica o que mudou na nuvem. Se a consulta falhar no meio, nada é alterado.</summary>
    public async Task RefreshAsync(GraphClient graph, Action<int> onCount, CancellationToken ct)
    {
        try
        {
            await ApplyAsync(graph, DeltaLink, onCount, ct);
        }
        catch (GraphException e) when (e.Status == HttpStatusCode.Gone && DeltaLink is not null)
        {
            await ApplyAsync(graph, null, onCount, ct); // link expirado: lê tudo de novo
        }
        Save();
    }

    private async Task ApplyAsync(GraphClient graph, string? link, Action<int> onCount, CancellationToken ct)
    {
        var nodes = link is null
            ? new Dictionary<string, RemoteNode>(StringComparer.Ordinal)
            : new Dictionary<string, RemoteNode>(Nodes, StringComparer.Ordinal);
        var rootId = link is null ? "" : RootId;
        string? delta = null;
        var url = link;
        do
        {
            var page = await graph.DeltaAsync(url, ct);
            foreach (var item in page.Value)
            {
                if (item.Root is not null) rootId = item.Id;
                else if (item.Deleted is not null || (!item.IsFile && !item.IsFolder)) nodes.Remove(item.Id);
                else if (item.ParentReference?.Id is { } parent) nodes[item.Id] = ToNode(item, parent);
            }
            onCount(nodes.Count);
            url = page.NextLink;
            delta = page.DeltaLink ?? delta;
        } while (url is not null);

        if (delta is null || rootId.Length == 0)
            throw new GraphException(HttpStatusCode.OK, "A nuvem devolveu uma lista incompleta.");
        (Nodes, RootId, DeltaLink, _children) = (nodes, rootId, delta, null);
    }

    private static RemoteNode ToNode(DriveItem item, string parent) => new()
    {
        ParentId = parent,
        Name = item.Name,
        IsFolder = item.IsFolder,
        Size = item.Size,
        Version = item.Version,
        Hash = item.File?.Hashes?.QuickXorHash,
        Modified = item.FileSystemInfo?.LastModified ?? item.LastModified,
    };

    /// <summary>Registra algo que o próprio app acabou de criar ou enviar (o delta pode demorar a mostrar).</summary>
    public void Put(DriveItem item)
    {
        if (item.ParentReference?.Id is not { } parent) return;
        Nodes[item.Id] = ToNode(item, parent);
        _children = null;
    }

    public void Remove(string id)
    {
        if (Nodes.Remove(id)) _children = null;
    }

    /// <summary>Conteúdo direto de uma pasta (use <see cref="RootId"/> para a raiz).</summary>
    public IEnumerable<DriveItem> Children(string id)
    {
        _children ??= Nodes.ToLookup(n => n.Value.ParentId, n => n.Key, StringComparer.Ordinal);
        return _children[id].Select(Item);
    }

    /// <summary>A pasta no caminho indicado, ou nulo.</summary>
    public DriveItem? Find(string path)
    {
        var id = RootId;
        DriveItem? item = null;
        foreach (var name in path.Split('/'))
        {
            item = Children(id).FirstOrDefault(c => c.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (item is null) return null;
            id = item.Id;
        }
        return item;
    }

    private DriveItem Item(string id)
    {
        var n = Nodes[id];
        return new DriveItem
        {
            Id = id,
            Name = n.Name,
            Size = n.Size,
            CTag = n.Version,
            Folder = n.IsFolder ? new FolderFacet() : null,
            File = n.IsFolder ? null : new FileFacet { Hashes = new Hashes { QuickXorHash = n.Hash } },
            ParentReference = new ParentReference { Id = n.ParentId },
            FileSystemInfo = new FileSystemInfoFacet { LastModified = n.Modified },
        };
    }

    /// <summary>
    /// Itens que estão na nuvem, dentro do que sincroniza, mas casam com as regras de ignorados
    /// (só o de nível mais alto), com o tamanho total e a quantidade de arquivos.
    /// </summary>
    public List<(string Id, string Path, long Size, int Files)> FindIgnored(IReadOnlyList<string> folders, IgnoreRules rules)
    {
        var found = new List<(string, string, long, int)>();
        var queue = new Queue<(string Id, string Path)>();
        foreach (var file in Children(RootId).Where(c => c.IsFile && rules.Matches(c.Name)))
            found.Add((file.Id, file.Name, file.Size, 1));
        foreach (var folder in folders)
            if (Find(folder) is { IsFolder: true } item)
                queue.Enqueue((item.Id, folder));
        while (queue.Count > 0)
        {
            var (id, path) = queue.Dequeue();
            foreach (var child in Children(id))
            {
                var childPath = $"{path}/{child.Name}";
                if (rules.Matches(childPath))
                {
                    var (size, files) = Measure(child);
                    found.Add((child.Id, childPath, size, files));
                }
                else if (child.IsFolder) queue.Enqueue((child.Id, childPath));
            }
        }
        return found;
    }

    private (long Size, int Files) Measure(DriveItem item)
    {
        if (!item.IsFolder) return (item.Size, 1);
        long size = 0;
        var files = 0;
        foreach (var child in Children(item.Id))
        {
            var (s, f) = Measure(child);
            size += s;
            files += f;
        }
        return (size, files);
    }
}
