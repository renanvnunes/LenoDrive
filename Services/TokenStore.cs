using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace LenoDrive.Services;

/// <summary>
/// Guarda o token no chaveiro do sistema (via secret-tool, do pacote libsecret-tools).
/// Sem chaveiro disponível, usa o arquivo com permissão 600.
/// No Windows, grava o arquivo cifrado com a conta do usuário (DPAPI).
/// </summary>
public static class TokenStore
{
    // A pasta de configuração entra na chave para perfis diferentes não se misturarem.
    private static string[] Attributes => ["application", "lenodrive", "profile", AppPaths.ConfigDir];

    private static string ProtectedFile => AppPaths.TokenFile + ".dpapi";

    public static StoredToken? Load()
    {
        if (OperatingSystem.IsWindows())
        {
            try
            {
                return File.Exists(ProtectedFile)
                    ? Parse(Encoding.UTF8.GetString(ProtectedData.Unprotect(File.ReadAllBytes(ProtectedFile), null, DataProtectionScope.CurrentUser)))
                    : null;
            }
            catch (Exception e) when (e is IOException or CryptographicException) { return null; }
        }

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
        if (OperatingSystem.IsWindows())
        {
            File.WriteAllBytes(ProtectedFile,
                ProtectedData.Protect(Encoding.UTF8.GetBytes(json), null, DataProtectionScope.CurrentUser));
            return;
        }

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
        File.Delete(ProtectedFile);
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
