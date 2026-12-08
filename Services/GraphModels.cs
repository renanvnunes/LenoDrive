using System.Text.Json.Serialization;

namespace LenoDrive.Services;

public sealed class TokenResponse
{
    [JsonPropertyName("access_token")] public string AccessToken { get; set; } = "";
    [JsonPropertyName("refresh_token")] public string? RefreshToken { get; set; }
    [JsonPropertyName("expires_in")] public int ExpiresIn { get; set; }
    [JsonPropertyName("error")] public string? Error { get; set; }
    [JsonPropertyName("error_description")] public string? ErrorDescription { get; set; }
}

/// <summary>Token salvo em disco.</summary>
public sealed class StoredToken
{
    public string AccessToken { get; set; } = "";
    public string RefreshToken { get; set; } = "";
    public DateTimeOffset ExpiresAt { get; set; }
}

public sealed class DriveItem
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("size")] public long Size { get; set; }
    [JsonPropertyName("eTag")] public string? ETag { get; set; }
    [JsonPropertyName("cTag")] public string? CTag { get; set; }
    [JsonPropertyName("lastModifiedDateTime")] public DateTimeOffset? LastModified { get; set; }
    [JsonPropertyName("folder")] public FolderFacet? Folder { get; set; }
    [JsonPropertyName("file")] public FileFacet? File { get; set; }
    [JsonPropertyName("fileSystemInfo")] public FileSystemInfoFacet? FileSystemInfo { get; set; }

    [JsonPropertyName("parentReference")] public ParentReference? ParentReference { get; set; }
    [JsonPropertyName("deleted")] public Facet? Deleted { get; set; }
    [JsonPropertyName("root")] public Facet? Root { get; set; }

    [JsonIgnore] public bool IsFolder => Folder is not null;
    [JsonIgnore] public bool IsFile => File is not null;

    /// <summary>Identifica a versão do conteúdo (cTag muda só quando o conteúdo muda).</summary>
    [JsonIgnore] public string Version => CTag ?? ETag ?? "";
}

public sealed class ParentReference
{
    [JsonPropertyName("id")] public string? Id { get; set; }
}

/// <summary>Marcador sem campos que interessem: só a presença importa.</summary>
public sealed class Facet;

public sealed class FolderFacet
{
    [JsonPropertyName("childCount")] public int ChildCount { get; set; }
}

public sealed class FileFacet
{
    [JsonPropertyName("hashes")] public Hashes? Hashes { get; set; }
}

public sealed class Hashes
{
    [JsonPropertyName("quickXorHash")] public string? QuickXorHash { get; set; }
    [JsonPropertyName("sha1Hash")] public string? Sha1Hash { get; set; }
}

public sealed class FileSystemInfoFacet
{
    [JsonPropertyName("lastModifiedDateTime")] public DateTimeOffset? LastModified { get; set; }
}

public sealed class ItemPage
{
    [JsonPropertyName("value")] public List<DriveItem> Value { get; set; } = [];
    [JsonPropertyName("@odata.nextLink")] public string? NextLink { get; set; }
    [JsonPropertyName("@odata.deltaLink")] public string? DeltaLink { get; set; }
}

public sealed class Drive
{
    [JsonPropertyName("owner")] public IdentitySet? Owner { get; set; }
    [JsonPropertyName("quota")] public Quota? Quota { get; set; }
}

public sealed class IdentitySet
{
    [JsonPropertyName("user")] public Identity? User { get; set; }
}

public sealed class Identity
{
    [JsonPropertyName("displayName")] public string? DisplayName { get; set; }
}

public sealed class Quota
{
    [JsonPropertyName("total")] public long Total { get; set; }
    [JsonPropertyName("used")] public long Used { get; set; }
}

public sealed class UploadSession
{
    [JsonPropertyName("uploadUrl")] public string UploadUrl { get; set; } = "";
}

public sealed class CreateFolderRequest
{
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("folder")] public FolderFacet Folder { get; set; } = new();
    [JsonPropertyName("@microsoft.graph.conflictBehavior")] public string ConflictBehavior { get; set; } = "fail";
}

public sealed class UploadSessionRequest
{
    [JsonPropertyName("item")] public UploadSessionItem Item { get; set; } = new();
}

public sealed class UploadSessionItem
{
    [JsonPropertyName("@microsoft.graph.conflictBehavior")] public string ConflictBehavior { get; set; } = "replace";
    [JsonPropertyName("fileSystemInfo")] public FileSystemInfoFacet? FileSystemInfo { get; set; }
}

public sealed class MoveRequest
{
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("parentReference")] public ParentReference ParentReference { get; set; } = new();
}

public sealed class PatchFileSystemInfo
{
    [JsonPropertyName("fileSystemInfo")] public FileSystemInfoFacet FileSystemInfo { get; set; } = new();
}

public sealed class GraphErrorResponse
{
    [JsonPropertyName("error")] public GraphError? Error { get; set; }
}

public sealed class GraphError
{
    [JsonPropertyName("code")] public string? Code { get; set; }
    [JsonPropertyName("message")] public string? Message { get; set; }
}
