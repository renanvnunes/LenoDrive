using Avalonia.Media;
using Avalonia.Media.Immutable;
using LenoDrive.Services;

namespace LenoDrive.ViewModels;

/// <summary>Uma linha da lista de atividade.</summary>
public sealed class LogItem(LogEntry entry, DateTime at)
{
    private static readonly IBrush Gray = Brush("#8E8E93"), Blue = Brush("#66AEE5"), Green = Brush("#5FD07A"),
        Orange = Brush("#FFB340"), Red = Brush("#FF6B5E");

    private bool IsFile => entry.Kind != LogKind.Info && entry.Text.Contains('/');

    public string Icon => entry.Kind switch
    {
        LogKind.Upload => "↑",
        LogKind.Download => "↓",
        LogKind.Delete => "✕",
        LogKind.Conflict => "⚠",
        LogKind.Error => "!",
        _ => "•",
    };

    public IBrush Color => entry.Kind switch
    {
        LogKind.Upload => Blue,
        LogKind.Download => Green,
        LogKind.Delete or LogKind.Conflict => Orange,
        LogKind.Error => Red,
        _ => Gray,
    };

    /// <summary>Nome do arquivo (ou a mensagem).</summary>
    public string Title => IsFile ? entry.Text[(entry.Text.LastIndexOf('/') + 1)..] : entry.Text;

    /// <summary>Detalhe (tamanho, erro…) e a pasta onde está.</summary>
    public string Subtitle
    {
        get
        {
            if (!IsFile) return entry.Detail;
            var folder = entry.Text[..entry.Text.LastIndexOf('/')];
            return entry.Detail.Length == 0 ? folder : $"{entry.Detail} · {folder}";
        }
    }

    public string Time => at.ToString("HH:mm:ss");

    public string Tip => entry.Detail.Length == 0 ? entry.Text : $"{entry.Text}\n{entry.Detail}";

    private static ImmutableSolidColorBrush Brush(string color) => new(Avalonia.Media.Color.Parse(color));
}
