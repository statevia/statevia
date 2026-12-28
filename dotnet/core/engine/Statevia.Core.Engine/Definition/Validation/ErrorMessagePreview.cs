namespace Statevia.Core.Engine.Definition.Validation;

/// <summary>利用者が書いた長い名前やキーを、エラーメッセージに載せられる長さへ切り詰める。</summary>
internal static class ErrorMessagePreview
{
    /// <summary>残す先頭の文字数。長い名前の全文を応答やログに載せないため。</summary>
    private const int MaxLength = 64;

    /// <summary>先頭だけを残す。短ければそのまま返す。</summary>
    /// <param name="text">名前やキー。</param>
    /// <returns>先頭 64 文字と <c>...</c>。64 文字以下なら <paramref name="text"/> そのもの。</returns>
    public static string Of(string text) =>
        text.Length > MaxLength ? $"{text[..MaxLength]}..." : text;
}
