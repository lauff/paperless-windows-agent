using System.Text.Json;
using System.Text.Json.Serialization;

namespace PaperlessAgent.Core.Configuration;

/// <summary>What Paperless may do in a shared folder. Each mode includes the ones before it.</summary>
[JsonConverter(typeof(ShareModeConverter))]
public enum ShareMode
{
    /// <summary>Read files, nothing else.</summary>
    ReadOnly,

    /// <summary>Also create new files.</summary>
    UploadOnly,

    /// <summary>Also move and rename files, within the folder or to another place.</summary>
    MoveRename,

    /// <summary>Also delete the file of a document that is deleted in Paperless.</summary>
    MoveRenameDelete,
}

/// <summary>Names of the modes in the protocol and in the settings file.</summary>
public static class ShareModes
{
    public static string ToProtocol(this ShareMode mode) => mode switch
    {
        ShareMode.UploadOnly => "upload_only",
        ShareMode.MoveRename => "move_rename",
        ShareMode.MoveRenameDelete => "move_rename_delete",
        _ => "read_only",
    };

    /// <summary>The mode with that name, or null if this version does not know it.</summary>
    public static ShareMode? Parse(string? name) => name switch
    {
        "read_only" => ShareMode.ReadOnly,
        "upload_only" => ShareMode.UploadOnly,
        "move_rename" => ShareMode.MoveRename,
        "move_rename_delete" => ShareMode.MoveRenameDelete,
        _ => null,
    };
}

/// <summary>Writes the protocol name. An unknown name in the settings file is read as Read Only.</summary>
internal sealed class ShareModeConverter : JsonConverter<ShareMode>
{
    public override ShareMode Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        reader.TokenType == JsonTokenType.String
            ? ShareModes.Parse(reader.GetString()) ?? ShareMode.ReadOnly
            : throw new JsonException("A mode must be a string.");

    public override void Write(Utf8JsonWriter writer, ShareMode value, JsonSerializerOptions options) =>
        writer.WriteStringValue(value.ToProtocol());
}
