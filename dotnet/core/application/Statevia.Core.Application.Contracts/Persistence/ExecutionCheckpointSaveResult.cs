namespace Statevia.Core.Application.Contracts.Persistence;

/// <summary>世代と連番の条件つきで Checkpoint を保存した結果。</summary>
/// <remarks>
/// 「古い断面なので書かなかった」と「所有を失ったので書けなかった」を分ける。前者は成功とみなして続けてよいが、
/// 後者は、次の Action を呼ばずに打ち切らなければならない。
/// </remarks>
public enum ExecutionCheckpointSaveResult
{
    /// <summary>所有を失っていた（世代が違うか、レコードが無い）。書いていない。</summary>
    OwnershipLost = 0,

    /// <summary>所有は持っているが、同じか新しい連番の断面が保存済みだった。書いていない。</summary>
    AlreadySaved = 1,

    /// <summary>保存した。</summary>
    Saved = 2
}
