using System.Text.Json;
using System.Text.Json.Serialization;

namespace SideBySide.Modules.DirectConnect;

/// <summary>LocalSend 프로토콜 v2.2의 JSON (https://github.com/localsend/protocol). 이름과 값을 바꾸면 휴대폰 앱과 통신할 수 없다.</summary>
internal static class LocalSendMessages
{
    public const string Version = "2.2";
    public const string BasePath = "/api/localsend/v2/";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    public sealed class Device
    {
        public string? Alias { get; set; }

        public string? Version { get; set; }

        public string? DeviceModel { get; set; }

        public string? DeviceType { get; set; }

        public string? Fingerprint { get; set; }

        public int? Port { get; set; }

        public string? Protocol { get; set; }

        public bool? Download { get; set; }

        public bool? Announce { get; set; }
    }

    public sealed class Metadata
    {
        public string? Modified { get; set; }
    }

    public sealed class FileInfoDto
    {
        public string? Id { get; set; }

        public string? FileName { get; set; }

        public long Size { get; set; }

        public string? FileType { get; set; }

        public string? Sha256 { get; set; }

        public string? Preview { get; set; }

        public Metadata? Metadata { get; set; }
    }

    public sealed class PrepareUpload
    {
        public Device? Info { get; set; }

        public Dictionary<string, FileInfoDto?>? Files { get; set; }
    }

    public sealed class PrepareUploadResult
    {
        public string? SessionId { get; set; }

        public Dictionary<string, string>? Files { get; set; }
    }

    public static Device Self(string name, string fingerprint, int port) => new()
    {
        Alias = name,
        Version = Version,
        DeviceModel = "Windows",
        DeviceType = "desktop",
        Fingerprint = fingerprint,
        Port = port,
        Protocol = "https",
        Download = false,
    };

    public static byte[] Announcement(string name, string fingerprint, int port)
    {
        var device = Self(name, fingerprint, port);
        device.Announce = true;
        return Encode(device);
    }

    public static byte[] Encode<T>(T value) => JsonSerializer.SerializeToUtf8Bytes(value, Json);

    public static T? Decode<T>(ReadOnlySpan<byte> json) where T : class
    {
        try
        {
            return JsonSerializer.Deserialize<T>(json, Json);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>화면에 보일 상대 이름: 비어 있으면 대신할 값, 너무 길면 자른다.</summary>
    public static string DisplayName(string? alias, string fallback)
    {
        var name = string.IsNullOrWhiteSpace(alias) ? fallback : alias.Trim();
        return name.Length > 64 ? name[..64] : name;
    }

    /// <summary>파일 종류 (MIME). 휴대폰 앱은 이것으로 갤러리 저장 여부와 아이콘을 정한다.</summary>
    public static string MimeType(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".jpg" or ".jpeg" => "image/jpeg",
        ".png" => "image/png",
        ".gif" => "image/gif",
        ".webp" => "image/webp",
        ".bmp" => "image/bmp",
        ".heic" => "image/heic",
        ".heif" => "image/heif",
        ".avif" => "image/avif",
        ".svg" => "image/svg+xml",
        ".tif" or ".tiff" => "image/tiff",
        ".mp4" or ".m4v" => "video/mp4",
        ".mov" => "video/quicktime",
        ".mkv" => "video/x-matroska",
        ".webm" => "video/webm",
        ".avi" => "video/x-msvideo",
        ".mp3" => "audio/mpeg",
        ".m4a" => "audio/mp4",
        ".wav" => "audio/wav",
        ".flac" => "audio/flac",
        ".ogg" => "audio/ogg",
        ".pdf" => "application/pdf",
        ".zip" => "application/zip",
        ".apk" => "application/vnd.android.package-archive",
        ".txt" or ".log" => "text/plain",
        ".csv" => "text/csv",
        ".md" => "text/markdown",
        ".json" => "application/json",
        ".doc" => "application/msword",
        ".docx" => "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
        ".xls" => "application/vnd.ms-excel",
        ".xlsx" => "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
        ".ppt" => "application/vnd.ms-powerpoint",
        ".pptx" => "application/vnd.openxmlformats-officedocument.presentationml.presentation",
        _ => "application/octet-stream",
    };
}
