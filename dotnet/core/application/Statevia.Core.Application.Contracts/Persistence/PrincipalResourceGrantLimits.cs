namespace Statevia.Core.Application.Contracts.Persistence;

/// <summary>Principal リソース許可の件数のコード絶対天井。</summary>
/// <remarks>
/// design が例示した project 32 / definition 128。
/// Start は許可集合を都度メモリへ載せるため、テナント上限（<c>principal.grants.projects</c> / <c>principal.grants.definitions</c>）のコード窓の上端にし、上書きやデプロイ天井でもこれを超えさせない。
/// 管理 PUT が実際に使う件数は、この値ではなくテナントの実効値（上書きが無ければこの値）。
/// </remarks>
public static class PrincipalResourceGrantLimits
{
    /// <summary>1 Principal に付けられる project 許可の件数のコード絶対天井。</summary>
    public const int MaxProjects = 32;

    /// <summary>1 Principal に付けられる definition 許可の件数のコード絶対天井。</summary>
    public const int MaxDefinitions = 128;
}
