using Microsoft.EntityFrameworkCore;
using Statevia.Core.Application.Configuration;
using System.Diagnostics;
using System.Reflection;

namespace Statevia.Core.Application.Infrastructure;

/// <summary>
/// イベント配送 dedup の DB 書き込みに対する再試行可否とバックオフ計算。
/// 一意制約・一時障害の判定は Npgsql 等へのコンパイル時依存を避け、実行時に読み込まれたプロバイダ例外の型名とプロパティで行う。
/// </summary>
internal static class EventDeliveryRetryPolicy
{
    private const BindingFlags PublicInstance = BindingFlags.Public | BindingFlags.Instance;

    /// <summary>PostgreSQL <c>unique_violation</c> の SQLSTATE。</summary>
    private const string PostgresUniqueViolationSqlState = "23505";

    /// <summary>PostgreSQL <c>serialization_failure</c>（Serializable 競合）。</summary>
    private const string PostgresSerializationFailureSqlState = "40001";

    /// <summary>PostgreSQL <c>deadlock_detected</c>。</summary>
    private const string PostgresDeadlockDetectedSqlState = "40P01";

    /// <summary>SQL Server: 一意キー違反（行）。</summary>
    private const int SqlServerErrorUniqueKeyRow = 2627;

    /// <summary>SQL Server: 一意インデックス違反。</summary>
    private const int SqlServerErrorUniqueIndex = 2601;

    /// <summary>SQLite: <c>SQLITE_CONSTRAINT</c>（一意違反を含む制約系）。</summary>
    private const int SqliteErrorCodeConstraint = 19;

    /// <summary>MySQL / MariaDB（MySqlConnector）: 重複エントリ（<c>ER_DUP_ENTRY</c> / エラー番号 1062）。</summary>
    private const int MySqlErrorDuplicateKeyEntry = 1062;

    /// <summary>
    /// タイムアウト・キャンセル系のため再試行しない例外かどうかを返す。
    /// </summary>
    /// <param name="exception">判定する例外。</param>
    /// <returns><see cref="OperationCanceledException"/>・<see cref="TaskCanceledException"/>・<see cref="TimeoutException"/> なら <see langword="true"/>。</returns>
    internal static bool IsNonRetryableTimeoutOrCancellation(Exception exception) =>
        exception is OperationCanceledException or TaskCanceledException or TimeoutException;

    /// <summary>
    /// <see cref="DbUpdateException"/> が一意制約違反（重複キー）に起因するか。
    /// <see cref="Exception.InnerException"/> チェーン上のプロバイダ例外を走査する。
    /// </summary>
    /// <param name="exception">EF Core の更新例外。</param>
    /// <returns>内部例外のどれかが一意制約違反なら <see langword="true"/>。</returns>
    internal static bool IsUniqueConstraintViolation(DbUpdateException exception) =>
        EnumerateInnerExceptions(exception).Any(e =>
            IsPostgresUniqueViolation(e)
            || IsSqliteUniqueViolation(e)
            || IsSqlServerUniqueViolation(e)
            || IsMySqlUniqueViolation(e));

    /// <summary>
    /// Serializable 分離レベルや並行更新に起因する、再試行で解消されうる PostgreSQL 競合か。
    /// 例外そのものと内部例外の連鎖のどこかに、直列化失敗（40001）かデッドロック（40P01）の PostgreSQL 例外があるかを見る。
    /// </summary>
    /// <param name="exception">判定する例外。内部例外もたどる。</param>
    /// <returns>シリアライズ失敗かデッドロックの PostgreSQL 例外が含まれれば <see langword="true"/>。</returns>
    internal static bool IsPostgresSerializableOrDeadlockConflict(Exception exception) =>
        EnumerateExceptionAndInner(exception).Any(e =>
            IsPostgresSqlState(e, PostgresSerializationFailureSqlState)
            || IsPostgresSqlState(e, PostgresDeadlockDetectedSqlState));

    /// <summary><paramref name="exception"/> から <see cref="Exception.InnerException"/> 連鎖を列挙する。</summary>
    private static IEnumerable<Exception> EnumerateExceptionAndInner(Exception exception)
    {
        var current = exception;
        while (current is not null)
        {
            yield return current;
            current = current.InnerException;
        }
    }

    /// <summary><paramref name="exception"/> の <see cref="Exception.InnerException"/> 以降のみを列挙する。</summary>
    private static IEnumerable<Exception> EnumerateInnerExceptions(Exception exception)
    {
        var current = exception.InnerException;
        while (current is not null)
        {
            yield return current;
            current = current.InnerException;
        }
    }

    private static bool IsPostgresSqlState(Exception exception, string sqlState)
    {
        if (!TypeFullNameEquals(exception, "Npgsql.PostgresException"))
            return false;

        var actual = exception.GetType().GetProperty("SqlState", PublicInstance)?.GetValue(exception) as string;
        return string.Equals(actual, sqlState, StringComparison.Ordinal);
    }

    /// <summary>
    /// 指数バックオフに基づく待機時間（ミリ秒）。<paramref name="failureIndex"/> は 0 始まり（初回失敗後は 0）。
    /// </summary>
    /// <remarks><c>BaseDelayMs × 2^failureIndex</c> を <c>MaxDelayMs</c> で頭打ちにする。ジッターが有効なら、その値の半分以上・その値以下の範囲で乱数にする。</remarks>
    /// <param name="failureIndex">何回目の失敗か（0 始まり）。0 以上であること。</param>
    /// <param name="options">基準の待機時間・上限・ジッターの設定。</param>
    /// <param name="random">ジッターに使う乱数。</param>
    /// <returns>次の再試行までの待機時間（ミリ秒）。</returns>
    internal static int ComputeBackoffDelayMs(int failureIndex, EventDeliveryRetryOptions options, Random random)
    {
        Debug.Assert(failureIndex >= 0, "failureIndex must be non-negative.");

        var exponent = Math.Min(failureIndex, 30);
        var raw = (long)options.BaseDelayMs << exponent;
        var capped = (int)Math.Min(raw, options.MaxDelayMs);
        if (capped < 0)
            capped = options.MaxDelayMs;

        if (!options.Jitter || capped == 0)
            return capped;

        var low = (int)(capped * 0.5);
#pragma warning disable CA5394
        return low + random.Next(0, Math.Max(1, capped - low + 1));
#pragma warning restore CA5394
    }

    /// <summary>
    /// 再試行に値する一時的な障害か。一意制約・タイムアウトは含めない。
    /// </summary>
    /// <param name="exception">判定する例外。</param>
    /// <returns>一時的な PostgreSQL / Npgsql の障害か <see cref="IOException"/> なら <see langword="true"/>。一意制約違反・タイムアウト・キャンセルは <see langword="false"/>。</returns>
    internal static bool IsTransientInfrastructureFailure(Exception exception)
    {
        if (IsNonRetryableTimeoutOrCancellation(exception))
            return false;

        if (exception is DbUpdateException dbUpdateException)
        {
            if (IsUniqueConstraintViolation(dbUpdateException))
                return false;

            if (EnumerateInnerExceptions(dbUpdateException).Any(IsPostgresExceptionTransient))
                return true;

            return false;
        }

        if (IsPostgresExceptionTransient(exception))
            return true;

        if (IsNpgsqlExceptionTransient(exception))
            return true;

        return exception is IOException;
    }

    private static bool IsPostgresUniqueViolation(Exception exception)
    {
        if (!TypeFullNameEquals(exception, "Npgsql.PostgresException"))
            return false;

        var sqlState = exception.GetType().GetProperty("SqlState", PublicInstance)?.GetValue(exception) as string;
        return string.Equals(sqlState, PostgresUniqueViolationSqlState, StringComparison.Ordinal);
    }

    private static bool IsSqliteUniqueViolation(Exception exception)
    {
        if (!TypeFullNameEquals(exception, "Microsoft.Data.Sqlite.SqliteException"))
            return false;

        var code = exception.GetType().GetProperty("SqliteErrorCode", PublicInstance)?.GetValue(exception);
        return code is int sqliteCode && sqliteCode == SqliteErrorCodeConstraint;
    }

    private static bool IsSqlServerUniqueViolation(Exception exception)
    {
        var fullName = exception.GetType().FullName;
        if (fullName is not ("Microsoft.Data.SqlClient.SqlException" or "System.Data.SqlClient.SqlException"))
            return false;

        var number = exception.GetType().GetProperty("Number", PublicInstance)?.GetValue(exception);
        return number is int sqlNumber
            && (sqlNumber == SqlServerErrorUniqueKeyRow || sqlNumber == SqlServerErrorUniqueIndex);
    }

    /// <summary>MySqlConnector の重複キー（1062 / <c>DuplicateKeyEntry</c>）。</summary>
    private static bool IsMySqlUniqueViolation(Exception exception)
    {
        if (!TypeFullNameEquals(exception, "MySqlConnector.MySqlException"))
            return false;

        var errorCode = exception.GetType().GetProperty("ErrorCode", PublicInstance)?.GetValue(exception);
        if (errorCode is null)
            return false;

        if (errorCode is int code && code == MySqlErrorDuplicateKeyEntry)
            return true;

        return string.Equals(errorCode.ToString(), "DuplicateKeyEntry", StringComparison.Ordinal);
    }

    private static bool IsPostgresExceptionTransient(Exception exception)
    {
        if (!TypeFullNameEquals(exception, "Npgsql.PostgresException"))
            return false;

        return exception.GetType().GetProperty("IsTransient", PublicInstance)?.GetValue(exception) is true;
    }

    private static bool IsNpgsqlExceptionTransient(Exception exception)
    {
        if (!TypeFullNameEquals(exception, "Npgsql.NpgsqlException"))
            return false;

        return exception.GetType().GetProperty("IsTransient", PublicInstance)?.GetValue(exception) is true;
    }

    private static bool TypeFullNameEquals(Exception exception, string expectedFullName) =>
        string.Equals(exception.GetType().FullName, expectedFullName, StringComparison.Ordinal);
}
