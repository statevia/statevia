using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Statevia.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    /// <remarks>
    /// 終端（Completed / Failed / Cancelled）の実行に残った、持ち主の無い Checkpoint の行を 1 回だけ消す。
    /// 所有を手放すときに終端の実行の行を消すようにする前は、終端の実行の work item が所有を取って何もせずに手放すと、
    /// 所有を取ったときの種（空の Checkpoint）が残っていた。終端の実行の行は中身にかかわらず不要なので、<c>checkpoint_json</c> では絞らない。
    /// 持ち主のある行は、手放すときに消えるので触らない。Down では戻さない（消した行は再開にも回復にも使われない）。
    /// </remarks>
    [System.Diagnostics.CodeAnalysis.ExcludeFromCodeCoverage]
    public partial class DeleteTerminalExecutionCheckpoints : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            ArgumentNullException.ThrowIfNull(migrationBuilder);

            migrationBuilder.Sql(
                """
                DELETE FROM execution_runtime_checkpoints AS c
                USING executions AS e
                WHERE e.execution_id = c.execution_id
                  AND e.status IN ('Completed', 'Failed', 'Cancelled')
                  AND c.owner_worker_id IS NULL;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            ArgumentNullException.ThrowIfNull(migrationBuilder);
        }
    }
}
