using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Statevia.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    /// <remarks>
    /// 書き手も読み手も無くなった <c>execution_cursors</c> を消す。待機は Checkpoint の <c>PendingWaits</c> と <c>execution_waits</c> から取り、
    /// 実行の位置はグラフと Checkpoint が持つ。Down は表だけを作り直し、消した行は戻さない（再開にも回復にも使われていなかった）。
    /// </remarks>
    public partial class DropExecutionCursors : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "execution_cursors");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "execution_cursors",
                columns: table => new
                {
                    execution_id = table.Column<Guid>(type: "uuid", nullable: false),
                    current_node_id = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    current_runtime_id = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    current_worker_id = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    state = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    tenant_id = table.Column<Guid>(type: "uuid", nullable: false),
                    updated_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_execution_cursors", x => x.execution_id);
                    table.ForeignKey(
                        name: "FK_execution_cursors_executions_execution_id",
                        column: x => x.execution_id,
                        principalTable: "executions",
                        principalColumn: "execution_id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_execution_cursors_tenants_tenant_id",
                        column: x => x.tenant_id,
                        principalTable: "tenants",
                        principalColumn: "tenant_id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_execution_cursors_tenant_id",
                table: "execution_cursors",
                column: "tenant_id");
        }
    }
}
