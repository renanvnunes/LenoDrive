using System.Diagnostics;
using System.Text.Json;

namespace LenoDrive.Services;

/// <summary>
/// Guarda o token no chaveiro do sistema (via secret-tool, do pacote libsecret-tools).
/// Sem chaveiro disponível, usa o arquivo com permissão 600.
/// </summary>
public static class TokenStore
{
    // A pasta de configuração entra na chave para perfis diferentes não se misturarem.
    private static string[] Attributes => ["application", "lenodrive", "profile", AppPaths.ConfigDir];

    public static StoredToken? Load()
    {
        var (ok, secret) = SecretTool(["lookup", .. Attributes]);
        if (ok && Parse(secret) is { } stored) return stored;

        try
        {
            if (!File.Exists(AppPaths.TokenFile)) return null;
            var token = Parse(File.ReadAllText(AppPaths.TokenFile));
            if (token is not null) Save(token); // leva para o chaveiro, se houver
            return token;
        }
        catch (IOException) { return null; }
    }

    public static void Save(StoredToken token)
    {
        var json = JsonSerializer.Serialize(token, AppJsonContext.Default.StoredToken);
        // O segredo vai pela entrada padrão (argumentos aparecem na lista de processos).
        var stored = SecretTool(["store", "--label=LenoDrive", .. Attributes], json).Ok
                     && Parse(SecretTool(["lookup", .. Attributes]).Output)?.RefreshToken == token.RefreshToken;
        if (stored) File.Delete(AppPaths.TokenFile);
        else AppPaths.WriteAtomic(AppPaths.TokenFile, json, privateFile: true);
    }

    public static void Delete()
    {
        SecretTool(["clear", .. Attributes]);
        File.Delete(AppPaths.TokenFile);
    }

    private static StoredToken? Parse(string json)
    {
        try { return JsonSerializer.Deserialize(json, AppJsonContext.Default.StoredToken); }
        catch (JsonException) { return null; }
    }

    private static (bool Ok, string Output) SecretTool(string[] args, string? input = null)
    {
        try
        {
            var info = new ProcessStartInfo("secret-tool")
            {
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            foreach (var arg in args) info.ArgumentList.Add(arg);
            using var process = Process.Start(info)!;
            var output = process.StandardOutput.ReadToEndAsync();
            _ = process.StandardError.ReadToEndAsync();
            if (input is not null) process.StandardInput.Write(input);
            process.StandardInput.Close();
            // Espera o bastante para o usuário digitar a senha do chaveiro, se ele estiver trancado.
            if (!process.WaitForExit(TimeSpan.FromSeconds(60)))
            {
                process.Kill();
                return (false, "");
            }
            return (process.ExitCode == 0, output.Result);
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or IOException)
        {
            return (false, ""); // secret-tool não instalado
        }
    }
}
