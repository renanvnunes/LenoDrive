namespace LenoDrive.Services;

/// <summary>
/// Move arquivos para a lixeira do sistema (padrão freedesktop) em vez de apagá-los,
/// assim nada que a sincronização remover localmente se perde de vez.
/// </summary>
public static class Trash
{
    public static void Move(string path)
    {
        var dataHome = Environment.GetEnvironmentVariable("XDG_DATA_HOME");
        if (string.IsNullOrWhiteSpace(dataHome))
            dataHome = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local/share");
        var filesDir = Path.Combine(dataHome, "Trash", "files");
        var infoDir = Path.Combine(dataHome, "Trash", "info");
        Directory.CreateDirectory(filesDir);
        Directory.CreateDirectory(infoDir);

        var name = Path.GetFileName(path.TrimEnd('/'));
        var target = name;
        for (var n = 2; File.Exists(Path.Combine(filesDir, target)) || Directory.Exists(Path.Combine(filesDir, target))
                        || File.Exists(Path.Combine(infoDir, target + ".trashinfo")); n++)
            target = $"{name}.{n}";

        File.WriteAllText(Path.Combine(infoDir, target + ".trashinfo"),
            $"[Trash Info]\nPath={Uri.EscapeDataString(Path.GetFullPath(path)).Replace("%2F", "/")}\n" +
            $"DeletionDate={DateTime.Now:yyyy-MM-ddTHH:mm:ss}\n");

        var dest = Path.Combine(filesDir, target);
        try
        {
            if (Directory.Exists(path)) Directory.Move(path, dest);
            else File.Move(path, dest);
        }
        catch (IOException)
        {
            // Lixeira em outro sistema de arquivos: copia e apaga.
            if (Directory.Exists(path))
            {
                CopyDirectory(path, dest);
                Directory.Delete(path, recursive: true);
            }
            else
            {
                File.Copy(path, dest);
                File.Delete(path);
            }
        }
    }

    private static void CopyDirectory(string source, string dest)
    {
        Directory.CreateDirectory(dest);
        foreach (var file in Directory.GetFiles(source))
            File.Copy(file, Path.Combine(dest, Path.GetFileName(file)));
        foreach (var dir in Directory.GetDirectories(source))
            CopyDirectory(dir, Path.Combine(dest, Path.GetFileName(dir)));
    }
}
