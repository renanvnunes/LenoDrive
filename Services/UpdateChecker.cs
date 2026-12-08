using System.Text.Json;
using System.Text.Json.Serialization;

namespace LenoDrive.Services;

public sealed class GitHubRelease
{
    [JsonPropertyName("tag_name")] public string TagName { get; set; } = "";
}

/// <summary>Verifica se há uma release mais nova no GitHub. Só avisa: não baixa nem instala nada.</summary>
public static class UpdateChecker
{
    private const string Repository = "renanvnunes/LenoDrive";

    public const string DownloadPage = $"https://github.com/{Repository}/releases/latest";

    public static string CurrentVersion { get; } = typeof(UpdateChecker).Assembly.GetName().Version!.ToString(3);

    /// <summary>Se deu para consultar e, havendo, qual é a versão nova.</summary>
    public static async Task<(bool Checked, string? Newer)> CheckAsync(HttpClient http)
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            using var request = new HttpRequestMessage(HttpMethod.Get, $"https://api.github.com/repos/{Repository}/releases/latest");
            request.Headers.UserAgent.ParseAdd("LenoDrive"); // a API do GitHub exige
            using var response = await http.SendAsync(request, timeout.Token);
            if (!response.IsSuccessStatusCode) return (false, null);

            var json = await response.Content.ReadAsStringAsync(timeout.Token);
            var tag = JsonSerializer.Deserialize(json, AppJsonContext.Default.GitHubRelease)?.TagName.TrimStart('v');
            if (!Version.TryParse(tag, out var latest)) return (false, null);
            return (true, latest > Version.Parse(CurrentVersion) ? tag : null);
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException or JsonException)
        {
            return (false, null); // sem internet: tenta de novo mais tarde
        }
    }
}
