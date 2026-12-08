using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace LenoDrive.Services;

public sealed class GitHubRelease
{
    [JsonPropertyName("tag_name")] public string TagName { get; set; } = "";
    [JsonPropertyName("assets")] public List<GitHubAsset> Assets { get; set; } = [];
}

public sealed class GitHubAsset
{
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("browser_download_url")] public string Url { get; set; } = "";
}

public sealed record UpdateInfo(string Version, string AssetName, string AssetUrl, string ChecksumsUrl);

/// <summary>
/// Busca e instala novas versões a partir das releases do GitHub (igual ao LenoShot). O pacote só é
/// instalado depois de conferir o SHA-256 contra o SHA256SUMS da própria release, e só vem de
/// endereços do repositório do app.
/// </summary>
public static class UpdateService
{
    private const string Repository = "renanvnunes/LenoDrive";
    private const string DownloadPrefix = $"https://github.com/{Repository}/releases/download/";

    public const string ReleasesPage = $"https://github.com/{Repository}/releases/latest";

    public static string CurrentVersion { get; } = typeof(UpdateService).Assembly.GetName().Version!.ToString(3);

    /// <summary>Só a cópia instalada (pelo .deb ou pelo instalador) pode ser atualizada por cima.</summary>
    public static bool IsSystemInstall => OperatingSystem.IsWindows()
        ? File.Exists(Path.Combine(AppContext.BaseDirectory, "unins000.exe"))
        : Environment.ProcessPath?.StartsWith("/usr/lib/lenodrive/", StringComparison.Ordinal) == true;

    private static string PackageSuffix => OperatingSystem.IsWindows() ? "-setup.exe" : ".deb";

    /// <summary>Se deu para consultar e, havendo, qual é a versão nova.</summary>
    public static async Task<(bool Checked, UpdateInfo? Newer)> CheckAsync(HttpClient http)
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            using var response = await GetAsync(http, $"https://api.github.com/repos/{Repository}/releases/latest", timeout.Token);
            var json = await response.Content.ReadAsStringAsync(timeout.Token);
            var release = JsonSerializer.Deserialize(json, AppJsonContext.Default.GitHubRelease);
            var tag = release?.TagName.TrimStart('v');
            if (!Version.TryParse(tag, out var latest)) return (false, null);
            if (latest <= Version.Parse(CurrentVersion)) return (true, null);

            var ours = release!.Assets.Where(a => a.Url.StartsWith(DownloadPrefix, StringComparison.Ordinal)).ToList();
            var deb = ours.FirstOrDefault(a => a.Name.EndsWith(PackageSuffix, StringComparison.Ordinal));
            var sums = ours.FirstOrDefault(a => a.Name == "SHA256SUMS");
            // Release ainda sem os arquivos (publicação em andamento): tenta de novo depois.
            return deb is null || sums is null
                ? (false, null)
                : (true, new UpdateInfo(tag!, Path.GetFileName(deb.Name), deb.Url, sums.Url));
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException or JsonException)
        {
            return (false, null); // sem internet: tenta de novo mais tarde
        }
    }

    /// <summary>Baixa o pacote numa pasta temporária e confere o SHA-256. Devolve o caminho do arquivo.</summary>
    public static async Task<string> DownloadAsync(HttpClient http, UpdateInfo update, Action<int> onPercent)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(10));
        var ct = timeout.Token;
        var file = Path.Combine(Directory.CreateTempSubdirectory("lenodrive-update-").FullName, update.AssetName);

        using (var response = await GetAsync(http, update.AssetUrl, ct))
        {
            var total = response.Content.Headers.ContentLength ?? 0;
            await using var source = await response.Content.ReadAsStreamAsync(ct);
            await using var target = File.Create(file);
            var buffer = new byte[128 * 1024];
            long done = 0;
            var shown = -1;
            int read;
            while ((read = await source.ReadAsync(buffer, ct)) > 0)
            {
                await target.WriteAsync(buffer.AsMemory(0, read), ct);
                done += read;
                var percent = total > 0 ? (int)(done * 100 / total) : 0;
                if (percent != shown) onPercent(shown = percent);
            }
        }

        using var sumsResponse = await GetAsync(http, update.ChecksumsUrl, ct);
        var expected = (await sumsResponse.Content.ReadAsStringAsync(ct))
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(l => l.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .FirstOrDefault(p => p.Length == 2 && p[1].TrimStart('*') == update.AssetName)?[0];

        await using var stream = File.OpenRead(file);
        var actual = Convert.ToHexString(await SHA256.HashDataAsync(stream, ct));
        if (!actual.Equals(expected, StringComparison.OrdinalIgnoreCase))
        {
            File.Delete(file);
            throw new InvalidOperationException("o arquivo baixado não confere com o SHA256SUMS");
        }
        return file;
    }

    /// <summary>Instala com a janela de senha do sistema. Falso se o usuário cancelar ou o apt falhar.</summary>
    public static async Task<bool> InstallAsync(string package)
    {
        if (OperatingSystem.IsWindows())
        {
            // O instalador fecha este app, troca os arquivos e o abre de novo.
            Process.Start(new ProcessStartInfo(package, "/SILENT /SUPPRESSMSGBOXES /NORESTART"))?.Dispose();
            return true;
        }

        var info = new ProcessStartInfo("pkexec");
        foreach (var arg in new[] { "apt-get", "install", "-y", package }) info.ArgumentList.Add(arg);
        using var apt = Process.Start(info)!;
        await apt.WaitForExitAsync();
        return apt.ExitCode == 0;
    }

    /// <summary>Abre o app novo assim que este processo terminar.</summary>
    public static void RestartAfterExit()
    {
        if (OperatingSystem.IsWindows()) return; // quem reabre é o instalador

        var info = new ProcessStartInfo("sh");
        info.ArgumentList.Add("-c");
        info.ArgumentList.Add($"while kill -0 {Environment.ProcessId} 2>/dev/null; do sleep 0.2; done; exec /usr/bin/lenodrive");
        Process.Start(info)?.Dispose();
    }

    private static async Task<HttpResponseMessage> GetAsync(HttpClient http, string url, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.UserAgent.ParseAdd("LenoDrive"); // a API do GitHub exige
        var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        response.EnsureSuccessStatusCode();
        return response;
    }
}
