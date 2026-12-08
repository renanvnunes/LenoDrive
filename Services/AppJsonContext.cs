using System.Text.Json.Serialization;

namespace LenoDrive.Services;

/// <summary>Serialização JSON gerada em tempo de compilação (obrigatória para Native AOT).</summary>
[JsonSourceGenerationOptions(WriteIndented = true, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(AppSettings))]
[JsonSerializable(typeof(GitHubRelease))]
[JsonSerializable(typeof(StoredToken))]
[JsonSerializable(typeof(SyncState))]
[JsonSerializable(typeof(RemoteIndex))]
[JsonSerializable(typeof(TokenResponse))]
[JsonSerializable(typeof(DriveItem))]
[JsonSerializable(typeof(ItemPage))]
[JsonSerializable(typeof(Drive))]
[JsonSerializable(typeof(UploadSession))]
[JsonSerializable(typeof(UploadSessionRequest))]
[JsonSerializable(typeof(CreateFolderRequest))]
[JsonSerializable(typeof(PatchFileSystemInfo))]
[JsonSerializable(typeof(MoveRequest))]
[JsonSerializable(typeof(GraphErrorResponse))]
public sealed partial class AppJsonContext : JsonSerializerContext;
