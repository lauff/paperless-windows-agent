using PaperlessAgent.Core.Configuration;

namespace PaperlessAgent.Host.Presentation;

/// <summary>Names and explanations of the modes.</summary>
public static class ModeTexts
{
    /// <summary>The modes a user can choose from.</summary>
    public static IReadOnlyList<ShareMode> Selectable { get; } = [ShareMode.ReadOnly, ShareMode.UploadOnly, ShareMode.MoveRename, ShareMode.MoveRenameDelete];

    public static string Name(ShareMode mode) => Strings.Get(mode switch
    {
        ShareMode.UploadOnly => Strings.Keys.ModeUploadOnly,
        ShareMode.MoveRename => Strings.Keys.ModeMoveRename,
        ShareMode.MoveRenameDelete => Strings.Keys.ModeMoveRenameDelete,
        _ => Strings.Keys.ModeReadOnly,
    });

    public static string Description(ShareMode mode) => Strings.Get(mode switch
    {
        ShareMode.UploadOnly => Strings.Keys.ModeUploadOnlyDescription,
        ShareMode.MoveRename => Strings.Keys.ModeMoveRenameDescription,
        ShareMode.MoveRenameDelete => Strings.Keys.ModeMoveRenameDeleteDescription,
        _ => Strings.Keys.ModeReadOnlyDescription,
    });
}
