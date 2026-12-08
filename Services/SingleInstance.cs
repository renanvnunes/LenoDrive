using System.Net.Sockets;

namespace LenoDrive.Services;

/// <summary>
/// Impede duas cópias do app (que sincronizariam ao mesmo tempo). Abrir de novo só mostra a janela
/// da cópia que já está rodando.
/// </summary>
public sealed class SingleInstance : IDisposable
{
    private readonly FileStream _lock;
    private readonly Socket _socket;

    public static event Action? ShowRequested;

    private static string SocketPath => Path.Combine(AppPaths.StateDir, "app.sock");

    private SingleInstance(FileStream held)
    {
        _lock = held;
        File.Delete(SocketPath);
        _socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        _socket.Bind(new UnixDomainSocketEndPoint(SocketPath));
        _socket.Listen();
        _ = ListenAsync();
    }

    /// <summary>Nulo se já houver outra cópia rodando.</summary>
    public static SingleInstance? Acquire()
    {
        try
        {
            return new SingleInstance(new FileStream(Path.Combine(AppPaths.StateDir, "app.lock"),
                FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None));
        }
        catch (IOException)
        {
            return null;
        }
    }

    public static void ShowOther()
    {
        try
        {
            using var client = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            client.Connect(new UnixDomainSocketEndPoint(SocketPath));
        }
        catch (SocketException) { }
    }

    private async Task ListenAsync()
    {
        try
        {
            while (true)
            {
                using var client = await _socket.AcceptAsync().ConfigureAwait(false);
                ShowRequested?.Invoke();
            }
        }
        catch (Exception e) when (e is SocketException or ObjectDisposedException) { }
    }

    public void Dispose()
    {
        _socket.Dispose();
        _lock.Dispose();
    }
}
