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

    /// <summary>A versão nova, ou nulo se não houver (ou se não der para consultar).</summary>
    public static async Task<string?> FindNewerAsync(HttpClient http)
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            using var request = new HttpRequestMessage(HttpMethod.Get, $"https://api.github.com/repos/{Repository}/releases/latest");
            request.Headers.UserAgent.ParseAdd("LenoDrive"); // a API do GitHub exige
            using var response = await http.SendAsync(request, timeout.Token);
            if (!response.IsSuccessStatusCode) return null;

            var json = await response.Content.ReadAsStringAsync(timeout.Token);
            var tag = JsonSerializer.Deserialize(json, AppJsonContext.Default.GitHubRelease)?.TagName.TrimStart('v');
            var current = typeof(UpdateChecker).Assembly.GetName().Version!;
            return Version.TryParse(tag, out var latest) && latest > new Version(current.Major, current.Minor, current.Build)
                ? tag
                : null;
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException or JsonException)
        {
            return null; // sem internet: tenta de novo mais tarde
        }
    }
}
