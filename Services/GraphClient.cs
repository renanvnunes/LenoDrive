using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace LenoDrive.Services;

public sealed class GraphException(HttpStatusCode status, string message) : Exception(message)
{
    public HttpStatusCode Status { get; } = status;
}

/// <summary>Chamadas à Microsoft Graph API (OneDrive) via HttpClient, sem SDK.</summary>
public sealed class GraphClient(HttpClient http, AuthService auth)
{
    private const string Base = "https://graph.microsoft.com/v1.0/me/drive";
    private const string Select = "$select=id,name,size,eTag,cTag,lastModifiedDateTime,folder,file,fileSystemInfo,parentReference";
    private const long SimpleUploadLimit = 4 * 1024 * 1024;
    private const int ChunkSize = 320 * 1024 * 32; // 10 MiB, múltiplo de 320 KiB como a API exige

    public Throttle Throttle { get; } = new();

    public Task<Drive> GetDriveAsync(CancellationToken ct) =>
        GetJsonAsync(Base + "?$select=owner,quota", AppJsonContext.Default.Drive, ct);

    /// <summary>Lista as subpastas e arquivos de uma pasta ("" = raiz).</summary>
    public async Task<List<DriveItem>> ListChildrenAsync(string path, CancellationToken ct)
    {
        var items = new List<DriveItem>();
        string? url = $"{ItemUrl(path)}/children?{Select}&$top=500";
        while (url is not null)
        {
            var page = await GetJsonAsync(url, AppJsonContext.Default.ItemPage, ct);
            items.AddRange(page.Value);
            url = page.NextLink;
        }
        return items;
    }

    /// <summary>Uma página das mudanças na nuvem (<paramref name="link"/> nulo = tudo).</summary>
    public Task<ItemPage> DeltaAsync(string? link, CancellationToken ct) =>
        GetJsonAsync(link ?? $"{Base}/root/delta?{Select},deleted,root", AppJsonContext.Default.ItemPage, ct);

    public async Task<DriveItem?> GetItemAsync(string path, CancellationToken ct)
    {
        try
        {
            return await GetJsonAsync($"{ItemUrl(path)}?{Select}", AppJsonContext.Default.DriveItem, ct);
        }
        catch (GraphException e) when (e.Status == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    public async Task DownloadAsync(string itemId, Stream destination, Action<long>? progress, CancellationToken ct)
    {
        using var response = await SendAsync(() => new HttpRequestMessage(HttpMethod.Get, $"{Base}/items/{itemId}/content"),
            ct, HttpCompletionOption.ResponseHeadersRead);
        await EnsureSuccessAsync(response, ct);
        await using var source = await response.Content.ReadAsStreamAsync(ct);
        var buffer = new byte[256 * 1024];
        long total = 0;
        int read;
        while ((read = await source.ReadAsync(buffer, ct)) > 0)
        {
            await destination.WriteAsync(buffer.AsMemory(0, read), ct);
            total += read;
            progress?.Invoke(total);
        }
    }

    /// <summary>Cria uma pasta. Se já existir, devolve a existente.</summary>
    public async Task<DriveItem> CreateFolderAsync(string path, CancellationToken ct)
    {
        var slash = path.LastIndexOf('/');
        var parent = slash < 0 ? "" : path[..slash];
        var name = slash < 0 ? path : path[(slash + 1)..];
        var body = JsonSerializer.Serialize(new CreateFolderRequest { Name = name }, AppJsonContext.Default.CreateFolderRequest);

        using var response = await SendAsync(() => new HttpRequestMessage(HttpMethod.Post, $"{ItemUrl(parent)}/children")
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        }, ct);

        if (response.StatusCode == HttpStatusCode.Conflict)
            return await GetItemAsync(path, ct) ?? throw new GraphException(HttpStatusCode.Conflict, $"Conflito ao criar {path}");

        return await ReadJsonAsync(response, AppJsonContext.Default.DriveItem, ct);
    }

    /// <summary>Envia um arquivo local para o caminho indicado, substituindo se existir.</summary>
    public async Task<DriveItem> UploadAsync(string path, string localFile, DateTime lastWriteUtc,
        Action<long>? progress, CancellationToken ct)
    {
        var length = new FileInfo(localFile).Length;
        var mtime = new FileSystemInfoFacet { LastModified = new DateTimeOffset(lastWriteUtc, TimeSpan.Zero) };

        if (length <= SimpleUploadLimit)
        {
            DriveItem uploaded;
            {
                using var response = await SendAsync(() =>
                {
                    var stream = File.OpenRead(localFile);
                    return new HttpRequestMessage(HttpMethod.Put,
                        $"{ItemUrl(path)}/content?@microsoft.graph.conflictBehavior=replace")
                    {
                        Content = new StreamContent(stream),
                    };
                }, ct);
                uploaded = await ReadJsonAsync(response, AppJsonContext.Default.DriveItem, ct);
            }
            progress?.Invoke(length);

            // Mantém a data de modificação original do arquivo na nuvem.
            var patch = JsonSerializer.Serialize(new PatchFileSystemInfo { FileSystemInfo = mtime },
                AppJsonContext.Default.PatchFileSystemInfo);
            using var patchResponse = await SendAsync(() => new HttpRequestMessage(HttpMethod.Patch, $"{Base}/items/{uploaded.Id}?{Select}")
            {
                Content = new StringContent(patch, Encoding.UTF8, "application/json"),
            }, ct);
            return patchResponse.IsSuccessStatusCode
                ? await ReadJsonAsync(patchResponse, AppJsonContext.Default.DriveItem, ct)
                : uploaded;
        }

        // Arquivo grande: sessão de upload em partes.
        var sessionBody = JsonSerializer.Serialize(new UploadSessionRequest { Item = { FileSystemInfo = mtime } },
            AppJsonContext.Default.UploadSessionRequest);
        UploadSession session;
        {
            using var response = await SendAsync(() => new HttpRequestMessage(HttpMethod.Post, $"{ItemUrl(path)}/createUploadSession")
            {
                Content = new StringContent(sessionBody, Encoding.UTF8, "application/json"),
            }, ct);
            session = await ReadJsonAsync(response, AppJsonContext.Default.UploadSession, ct);
        }

        await using var file = File.OpenRead(localFile);
        var buffer = new byte[ChunkSize];
        long offset = 0;
        while (true)
        {
            var read = await file.ReadAtLeastAsync(buffer, (int)Math.Min(ChunkSize, length - offset), throwOnEndOfStream: true, ct);
            var start = offset;
            using var response = await SendAsync(() =>
            {
                var content = new ByteArrayContent(buffer, 0, read);
                content.Headers.ContentRange = new ContentRangeHeaderValue(start, start + read - 1, length);
                return new HttpRequestMessage(HttpMethod.Put, session.UploadUrl) { Content = content };
            }, ct, authenticate: false);

            offset += read;
            progress?.Invoke(offset);
            if (offset >= length)
                return await ReadJsonAsync(response, AppJsonContext.Default.DriveItem, ct);
            await EnsureSuccessAsync(response, ct);
        }
    }

    /// <summary>Move ou renomeia um item, sem transferir o conteúdo. Falha se já houver outro no destino.</summary>
    public async Task<DriveItem> MoveAsync(string itemId, string parentId, string name, CancellationToken ct)
    {
        var body = JsonSerializer.Serialize(new MoveRequest { Name = name, ParentReference = new ParentReference { Id = parentId } },
            AppJsonContext.Default.MoveRequest);
        using var response = await SendAsync(() => new HttpRequestMessage(HttpMethod.Patch, $"{Base}/items/{itemId}?{Select}")
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        }, ct);
        return await ReadJsonAsync(response, AppJsonContext.Default.DriveItem, ct);
    }

    /// <summary>Apaga um item (vai para a lixeira do OneDrive).</summary>
    public async Task DeleteAsync(string itemId, CancellationToken ct)
    {
        using var response = await SendAsync(() => new HttpRequestMessage(HttpMethod.Delete, $"{Base}/items/{itemId}"), ct);
        if (response.StatusCode != HttpStatusCode.NotFound)
            await EnsureSuccessAsync(response, ct);
    }

    // ---------------------------------------------------------------- infraestrutura

    private static string ItemUrl(string path) =>
        path.Length == 0
            ? $"{Base}/root"
            : $"{Base}/root:/{string.Join('/', path.Split('/').Select(Uri.EscapeDataString))}:";

    private async Task<T> GetJsonAsync<T>(string url, JsonTypeInfo<T> type, CancellationToken ct)
    {
        using var response = await SendAsync(() => new HttpRequestMessage(HttpMethod.Get, url), ct);
        return await ReadJsonAsync(response, type, ct);
    }

    private static async Task<T> ReadJsonAsync<T>(HttpResponseMessage response, JsonTypeInfo<T> type, CancellationToken ct)
    {
        await EnsureSuccessAsync(response, ct);
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        return await JsonSerializer.DeserializeAsync(stream, type, ct)
               ?? throw new GraphException(response.StatusCode, "Resposta vazia da API.");
    }

    private static async Task EnsureSuccessAsync(HttpResponseMessage response, CancellationToken ct)
    {
        if (response.IsSuccessStatusCode) return;
        var body = await response.Content.ReadAsStringAsync(ct);
        string? message = null;
        try { message = JsonSerializer.Deserialize(body, AppJsonContext.Default.GraphErrorResponse)?.Error?.Message; }
        catch (JsonException) { }
        throw new GraphException(response.StatusCode, $"{(int)response.StatusCode} {message ?? response.ReasonPhrase}");
    }

    /// <summary>Envia com token, renovando em 401 e respeitando limites (429/503 com Retry-After).</summary>
    private async Task<HttpResponseMessage> SendAsync(Func<HttpRequestMessage> createRequest, CancellationToken ct,
        HttpCompletionOption completion = HttpCompletionOption.ResponseContentRead, bool authenticate = true)
    {
        var refreshed = false;
        var forceRefresh = false;
        for (var attempt = 1; ; attempt++)
        {
            using var request = createRequest();
            if (authenticate)
            {
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await auth.GetAccessTokenAsync(ct, forceRefresh));
                forceRefresh = false;
            }

            await Throttle.WaitAsync(ct);
            HttpResponseMessage response;
            try
            {
                response = await http.SendAsync(request, completion, ct);
            }
            catch (HttpRequestException) when (attempt < 5)
            {
                await Task.Delay(TimeSpan.FromSeconds(Math.Pow(2, attempt)), ct);
                continue;
            }

            if (authenticate && response.StatusCode == HttpStatusCode.Unauthorized && !refreshed)
            {
                response.Dispose();
                refreshed = true;
                forceRefresh = true;
                continue;
            }

            var retryable = response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable
                or HttpStatusCode.BadGateway or HttpStatusCode.GatewayTimeout;
            if (retryable && attempt < 6)
            {
                var wait = response.Headers.RetryAfter?.Delta ?? TimeSpan.FromSeconds(Math.Pow(2, attempt));
                var throttled = response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable;
                response.Dispose();
                if (throttled) Throttle.Slow(wait); // a espera acontece no início da próxima volta, para todos
                else await Task.Delay(wait, ct);
                continue;
            }

            if (response.IsSuccessStatusCode) Throttle.Succeeded();

            return response;
        }
    }
}
