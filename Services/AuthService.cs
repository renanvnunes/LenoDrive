using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace LenoDrive.Services;

public sealed class AuthRequiredException(string message) : Exception(message);

/// <summary>
/// Login OAuth2 (Authorization Code + PKCE) para contas pessoais Microsoft, feito na mão.
/// Abre o navegador, recebe o código num servidor HTTP local (loopback) e troca por tokens.
/// </summary>
public sealed class AuthService(HttpClient http)
{
    private const string Authority = "https://login.microsoftonline.com/consumers/oauth2/v2.0";
    private const string Scopes = "Files.ReadWrite offline_access";

    private readonly SemaphoreSlim _lock = new(1, 1);
    private StoredToken? _token = LoadToken();

    public string ClientId { get; set; } = "";

    public bool IsSignedIn => _token is not null;

    public async Task SignInAsync(CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(ClientId))
            throw new InvalidOperationException("Informe o Client ID antes de entrar.");

        var verifier = Base64Url(RandomNumberGenerator.GetBytes(32));
        var challenge = Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        var state = Base64Url(RandomNumberGenerator.GetBytes(16));

        // "localhost" pode resolver para IPv4 ou IPv6, então escutamos nos dois na mesma porta.
        var listeners = new List<TcpListener> { new(IPAddress.Loopback, 0) };
        listeners[0].Start();
        var port = ((IPEndPoint)listeners[0].LocalEndpoint).Port;
        try
        {
            var v6 = new TcpListener(IPAddress.IPv6Loopback, port);
            v6.Start();
            listeners.Add(v6);
        }
        catch (SocketException) { /* sem IPv6: tudo bem */ }

        var redirectUri = $"http://localhost:{port}";
        var authorizeUrl =
            $"{Authority}/authorize?client_id={Uri.EscapeDataString(ClientId)}" +
            $"&response_type=code&response_mode=query" +
            $"&redirect_uri={Uri.EscapeDataString(redirectUri)}" +
            $"&scope={Uri.EscapeDataString(Scopes)}" +
            $"&code_challenge={challenge}&code_challenge_method=S256" +
            $"&state={state}&prompt=select_account";

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMinutes(5));

        Dictionary<string, string> query;
        try
        {
            OpenBrowser(authorizeUrl);
            query = await WaitForRedirectAsync(listeners, timeout.Token);
        }
        finally
        {
            foreach (var l in listeners) l.Stop();
        }

        if (query.TryGetValue("error", out var error))
            throw new InvalidOperationException($"Login recusado: {error} {query.GetValueOrDefault("error_description")}");
        if (query.GetValueOrDefault("state") != state)
            throw new InvalidOperationException("Resposta de login inválida (state não confere).");
        if (!query.TryGetValue("code", out var code))
            throw new InvalidOperationException("Resposta de login sem código.");

        await RequestTokenAsync(new Dictionary<string, string>
        {
            ["client_id"] = ClientId,
            ["grant_type"] = "authorization_code",
            ["code"] = code,
            ["redirect_uri"] = redirectUri,
            ["code_verifier"] = verifier,
            ["scope"] = Scopes,
        }, ct);
    }

    public void SignOut()
    {
        _token = null;
        File.Delete(AppPaths.TokenFile);
    }

    /// <summary>Devolve um access token válido, renovando-o se estiver perto de expirar.</summary>
    public async Task<string> GetAccessTokenAsync(CancellationToken ct, bool forceRefresh = false)
    {
        await _lock.WaitAsync(ct);
        try
        {
            if (_token is null)
                throw new AuthRequiredException("Não conectado.");
            if (forceRefresh || _token.ExpiresAt <= DateTimeOffset.UtcNow.AddMinutes(2))
            {
                await RequestTokenAsync(new Dictionary<string, string>
                {
                    ["client_id"] = ClientId,
                    ["grant_type"] = "refresh_token",
                    ["refresh_token"] = _token.RefreshToken,
                    ["scope"] = Scopes,
                }, ct);
            }
            return _token!.AccessToken;
        }
        finally
        {
            _lock.Release();
        }
    }

    private async Task RequestTokenAsync(Dictionary<string, string> form, CancellationToken ct)
    {
        using var response = await http.PostAsync($"{Authority}/token", new FormUrlEncodedContent(form), ct);
        var body = await response.Content.ReadAsStringAsync(ct);
        var token = JsonSerializer.Deserialize(body, AppJsonContext.Default.TokenResponse);

        if (!response.IsSuccessStatusCode || token is null || string.IsNullOrEmpty(token.AccessToken))
        {
            if (token?.Error is "invalid_grant" or "interaction_required")
            {
                SignOut();
                throw new AuthRequiredException("Sessão expirada. Entre novamente.");
            }
            throw new InvalidOperationException($"Falha ao obter token: {token?.Error} {token?.ErrorDescription}".Trim());
        }

        _token = new StoredToken
        {
            AccessToken = token.AccessToken,
            RefreshToken = token.RefreshToken ?? _token?.RefreshToken ?? "",
            ExpiresAt = DateTimeOffset.UtcNow.AddSeconds(token.ExpiresIn),
        };
        AppPaths.WriteAtomic(AppPaths.TokenFile,
            JsonSerializer.Serialize(_token, AppJsonContext.Default.StoredToken), privateFile: true);
    }

    private static async Task<Dictionary<string, string>> WaitForRedirectAsync(List<TcpListener> listeners, CancellationToken ct)
    {
        var pending = listeners.ToDictionary(l => l.AcceptTcpClientAsync(ct).AsTask(), l => l);
        while (true)
        {
            var done = await Task.WhenAny(pending.Keys);
            var listener = pending[done];
            pending.Remove(done);

            using var client = await done; // propaga cancelamento/timeout
            pending[listener.AcceptTcpClientAsync(ct).AsTask()] = listener;

            await using var stream = client.GetStream();
            using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
            var requestLine = await reader.ReadLineAsync(ct) ?? "";
            var parts = requestLine.Split(' ');
            var target = parts.Length >= 2 ? parts[1] : "";
            var q = target.IndexOf('?');
            var query = q >= 0 ? ParseQuery(target[(q + 1)..]) : [];

            var isCallback = query.ContainsKey("code") || query.ContainsKey("error");
            var html = isCallback
                ? "<html><body style='font-family:sans-serif'><h2>Pronto!</h2><p>Pode fechar esta aba e voltar ao app.</p></body></html>"
                : "";
            var status = isCallback ? "200 OK" : "404 Not Found";
            var bytes = Encoding.UTF8.GetBytes(html);
            var header = $"HTTP/1.1 {status}\r\nContent-Type: text/html; charset=utf-8\r\nContent-Length: {bytes.Length}\r\nConnection: close\r\n\r\n";
            await stream.WriteAsync(Encoding.ASCII.GetBytes(header), ct);
            await stream.WriteAsync(bytes, ct);

            if (isCallback)
                return query;
        }
    }

    private static Dictionary<string, string> ParseQuery(string query)
    {
        var result = new Dictionary<string, string>();
        foreach (var pair in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = pair.IndexOf('=');
            var key = Uri.UnescapeDataString((eq >= 0 ? pair[..eq] : pair).Replace('+', ' '));
            var value = eq >= 0 ? Uri.UnescapeDataString(pair[(eq + 1)..].Replace('+', ' ')) : "";
            result[key] = value;
        }
        return result;
    }

    private static void OpenBrowser(string url)
    {
        var psi = new ProcessStartInfo("xdg-open") { UseShellExecute = false };
        psi.ArgumentList.Add(url);
        Process.Start(psi);
    }

    private static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static StoredToken? LoadToken()
    {
        try
        {
            if (File.Exists(AppPaths.TokenFile))
                return JsonSerializer.Deserialize(File.ReadAllText(AppPaths.TokenFile), AppJsonContext.Default.StoredToken);
        }
        catch (JsonException) { }
        return null;
    }
}
