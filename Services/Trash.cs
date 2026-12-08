using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace LenoDrive.Services;

/// <summary>
/// Move arquivos para a lixeira do sistema (freedesktop no Linux, Lixeira no Windows) em vez de apagá-los,
/// assim nada que a sincronização remover localmente se perde de vez.
/// </summary>
public static class Trash
{
    public static void Move(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            Recycle(path);
            return;
        }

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

    [StructLayout(LayoutKind.Sequential)]
    private struct FileOperation
    {
        public nint Window;
        public uint Function;
        public nint From;
        public nint To;
        public ushort Flags;
        public int Aborted;
        public nint NameMappings;
        public nint ProgressTitle;
    }

    [DllImport("shell32.dll", EntryPoint = "SHFileOperationW")]
    private static extern int SHFileOperation(ref FileOperation operation);

    [SupportedOSPlatform("windows")]
    private static void Recycle(string path)
    {
        const uint delete = 3;
        // Permite desfazer, sem janelas, mas avisa antes se o item for apagado de vez (grande demais para a Lixeira).
        const ushort flags = 0x0040 | 0x0010 | 0x0004 | 0x0400 | 0x4000;
        var from = Marshal.StringToHGlobalUni(Path.GetFullPath(path) + "\0"); // lista terminada por dois nulos
        try
        {
            var operation = new FileOperation { Function = delete, From = from, Flags = flags };
            var result = SHFileOperation(ref operation);
            if (result != 0 || operation.Aborted != 0)
                throw new IOException($"Não foi possível mover para a Lixeira (código {result}).");
        }
        finally
        {
            Marshal.FreeHGlobal(from);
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
