using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Statevia.Infrastructure.Persistence.Migrations
{
    /// <summary>保存の連番を Engine の checkpointSeq の写しに揃え、Restore の連続回数の列を足す。</summary>
    /// <remarks>
    /// 前の checkpoint_seq は保存の回数だった。Engine の番号より大きいまま残すと、新しい保存が古いとみなされて捨てられる。
    /// 保存の回数は残らないので、Down では列の値を元に戻さない。
    /// </remarks>
    public partial class AlignCheckpointSeqWithEngine : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "restore_count",
                table: "execution_runtime_checkpoints",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            // checkpoint_json は text で、利用者の値に jsonb へ変換できない文字（\u0000）がありうるので、正規表現で取り出す。
            // checkpointSeq は利用者の値より前に書かれるので、最初の一致が Engine の番号になる。種の行（{}）は 0 にする。
            migrationBuilder.Sql(
                """
                UPDATE execution_runtime_checkpoints
                SET checkpoint_seq = COALESCE(substring(checkpoint_json from '"checkpointSeq":\s*([0-9]+)')::bigint, 0);
                """);
            migrationBuilder.Sql(
                """
                UPDATE execution_graph_snapshots AS s
                SET projected_seq = 0
                WHERE s.projected_seq <> 0
                  AND EXISTS (SELECT 1 FROM execution_runtime_checkpoints AS c WHERE c.execution_id = s.execution_id);
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "restore_count",
                table: "execution_runtime_checkpoints");
        }
    }
}
