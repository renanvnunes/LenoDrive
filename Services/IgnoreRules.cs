using System.IO.Enumeration;

namespace LenoDrive.Services;

/// <summary>
/// Nomes de arquivos e pastas que o usuário não quer sincronizar. Aceita * e ?.
/// Um padrão sem "/" vale para o nome em qualquer nível; com "/" vale para o caminho a partir da raiz.
/// Ignorar nunca apaga nada: o item só deixa de ser enviado, baixado e acompanhado.
/// </summary>
public sealed class IgnoreRules
{
    public static readonly IReadOnlyList<string> Defaults =
    [
        // Histórico do git: leve entre máquinas com push/pull
        ".git",
        // Ferramentas, caches e perfis locais do projeto
        ".tools",
        // JavaScript / TypeScript
        "node_modules", ".next", ".nuxt", ".angular", ".turbo", ".parcel-cache", "coverage",
        // Saídas de build
        "dist", "out", "*/app/build", "*/android/build", "*/web/build", "*/rotas-react/build",
        // Mapas processados pelo Valhalla
        "valhalla_data",
        // Pacotes gerados e logs
        "*.apk", "*.log",
        // .NET, Java/Kotlin, Rust
        "bin", "obj", ".vs", "target", ".gradle", "*.class",
        // Python
        "__pycache__", "*.pyc", ".venv", "venv", ".pytest_cache", ".mypy_cache", ".ruff_cache", ".tox",
        // PHP, Go, Ruby
        "vendor",
        // Mobile, C/C++, infraestrutura, geral
        ".dart_tool", "Pods", "DerivedData", "*.o", ".terraform", ".cache",
        // Caches e builds de ferramentas
        ".jest-cache", ".output", ".expo", ".cxx", ".pio", ".kotlin", "publish", "*/.vercel/output",
    ];

    /// <summary>Arquivo que, dentro de uma pasta, faz todo o resto dela ser ignorado. Ele mesmo sincroniza.</summary>
    public const string Marker = ".leno-drive-ignore";

    private readonly HashSet<string> _marked = new(StringComparer.Ordinal);
    private readonly HashSet<string> _names = new(StringComparer.Ordinal);
    private readonly List<string> _wildcards = [];
    private readonly List<string> _paths = [];

    public IgnoreRules(IEnumerable<string> patterns)
    {
        foreach (var pattern in patterns.Select(Clean))
        {
            if (pattern.Length == 0) continue;
            if (pattern.Contains('/')) _paths.Add(pattern);
            else if (pattern.AsSpan().IndexOfAny('*', '?') >= 0) _wildcards.Add(pattern);
            else _names.Add(pattern);
        }
    }

    public static string Clean(string pattern) => pattern.Trim().Trim('/');

    /// <summary>O próprio item casa com alguma regra (não olha as pastas acima).</summary>
    public bool Matches(string path)
    {
        var slash = path.LastIndexOf('/');
        var name = path[(slash + 1)..];
        if (slash > 0 && name != Marker && _marked.Contains(path[..slash])) return true;
        if (_names.Contains(name)) return true;
        foreach (var w in _wildcards)
            if (FileSystemName.MatchesSimpleExpression(w, name, ignoreCase: false)) return true;
        foreach (var p in _paths)
            if (FileSystemName.MatchesSimpleExpression(p, path, ignoreCase: false)) return true;
        return false;
    }

    /// <summary>
    /// Procura o marcador nas pastas sincronizadas, na nuvem e no computador. Vale o de qualquer lado; mas se
    /// ele já tinha sincronizado e foi tirado de um lado onde a pasta continua existindo, a marca é desfeita.
    /// </summary>
    public void MarkFolders(string root, IReadOnlyList<string> folders, RemoteIndex cloud, SyncState state)
    {
        var inCloud = new HashSet<string>(StringComparer.Ordinal);
        var inComputer = new HashSet<string>(StringComparer.Ordinal);
        foreach (var folder in folders)
        {
            if (cloud.Find(folder) is { IsFolder: true } item) ScanCloud(cloud, item.Id, folder, inCloud);
            var dir = new DirectoryInfo(Path.Combine(root, folder));
            if (dir.Exists) ScanComputer(dir, folder, inComputer);
        }

        foreach (var folder in inCloud.Union(inComputer))
        {
            var removed = state.Entries.ContainsKey($"{folder}/{Marker}")
                          && (!inCloud.Contains(folder) && cloud.Find(folder) is { IsFolder: true }
                              || !inComputer.Contains(folder) && Directory.Exists(Path.Combine(root, folder)));
            if (!removed) _marked.Add(folder);
        }
    }

    /// <summary>O caminho é uma pasta marcada, o marcador dela ou uma pasta que contém alguma.</summary>
    public bool Protects(string path) =>
        _marked.Any(m => m == path || path == $"{m}/{Marker}" || m.StartsWith(path + "/", StringComparison.Ordinal));

    private void ScanCloud(RemoteIndex cloud, string id, string path, HashSet<string> found)
    {
        foreach (var child in cloud.Children(id))
        {
            if (child.IsFile && child.Name == Marker) found.Add(path);
            else if (child.IsFolder && !Matches($"{path}/{child.Name}"))
                ScanCloud(cloud, child.Id, $"{path}/{child.Name}", found);
        }
    }

    private void ScanComputer(DirectoryInfo dir, string path, HashSet<string> found)
    {
        if (File.Exists(Path.Combine(dir.FullName, Marker))) found.Add(path);
        List<DirectoryInfo> subs;
        try { subs = dir.EnumerateDirectories().ToList(); }
        catch (UnauthorizedAccessException) { return; }
        foreach (var sub in subs)
            if (sub.LinkTarget is null && !Matches($"{path}/{sub.Name}"))
                ScanComputer(sub, $"{path}/{sub.Name}", found);
    }

    /// <summary>
    /// O item ou uma pasta acima dele casa com alguma regra. As pastas marcadas pelo usuário (e as acima
    /// delas) não contam: marcar uma pasta "build" na árvore vale mais que a regra.
    /// </summary>
    public bool Excludes(string path, IReadOnlyList<string> selectedFolders)
    {
        var root = selectedFolders.FirstOrDefault(f => path == f || path.StartsWith(f + "/", StringComparison.Ordinal));
        if (root == path) return false;
        var start = root is null ? 0 : root.Length + 1;
        while (true)
        {
            var slash = path.IndexOf('/', start);
            if (slash < 0) return Matches(path);
            if (Matches(path[..slash])) return true;
            start = slash + 1;
        }
    }
}
