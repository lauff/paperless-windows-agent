using PaperlessAgent.Core.Configuration;

namespace PaperlessAgent.Host.Presentation;

/// <summary>Names and explanations of the modes.</summary>
public static class ModeTexts
{
    /// <summary>The modes a user can choose from. Deleting documents follows later.</summary>
    public static IReadOnlyList<ShareMode> Selectable { get; } = [ShareMode.ReadOnly, ShareMode.UploadOnly, ShareMode.MoveRename];

    public static string Name(ShareMode mode) => Strings.Get(mode switch
    {
        ShareMode.UploadOnly => Strings.Keys.ModeUploadOnly,
        ShareMode.MoveRename or ShareMode.MoveRenameDelete => Strings.Keys.ModeMoveRename,
        _ => Strings.Keys.ModeReadOnly,
    });

    public static string Description(ShareMode mode) => Strings.Get(mode switch
    {
        ShareMode.UploadOnly => Strings.Keys.ModeUploadOnlyDescription,
        ShareMode.MoveRename or ShareMode.MoveRenameDelete => Strings.Keys.ModeMoveRenameDescription,
        _ => Strings.Keys.ModeReadOnlyDescription,
    });
}
