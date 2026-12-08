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
        var name = path[(path.LastIndexOf('/') + 1)..];
        if (_names.Contains(name)) return true;
        foreach (var w in _wildcards)
            if (FileSystemName.MatchesSimpleExpression(w, name, ignoreCase: false)) return true;
        foreach (var p in _paths)
            if (FileSystemName.MatchesSimpleExpression(p, path, ignoreCase: false)) return true;
        return false;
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
