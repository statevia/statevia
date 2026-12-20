using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Statevia.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddProjectionSequenceColumns : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<long>(
                name: "checkpoint_seq",
                table: "execution_runtime_checkpoints",
                type: "bigint",
                nullable: false,
                defaultValue: 0L);

            migrationBuilder.AddColumn<long>(
                name: "owner_generation",
                table: "execution_graph_snapshots",
                type: "bigint",
                nullable: false,
                defaultValue: 0L);

            migrationBuilder.AddColumn<long>(
                name: "projected_seq",
                table: "execution_graph_snapshots",
                type: "bigint",
                nullable: false,
                defaultValue: 0L);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "checkpoint_seq",
                table: "execution_runtime_checkpoints");

            migrationBuilder.DropColumn(
                name: "owner_generation",
                table: "execution_graph_snapshots");

            migrationBuilder.DropColumn(
                name: "projected_seq",
                table: "execution_graph_snapshots");
        }
    }
}
