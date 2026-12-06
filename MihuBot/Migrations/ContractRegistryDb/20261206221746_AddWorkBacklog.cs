using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MihuBot.Migrations.ContractRegistryDb;

/// <inheritdoc />
public partial class _20261206221746_AddWorkBacklog : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateSequence(
            name: "cr_backlog_seq");

        migrationBuilder.CreateTable(
            name: "cr_backlog",
            columns: table => new
            {
                queue = table.Column<short>(type: "smallint", nullable: false),
                contract_id = table.Column<long>(type: "bigint", nullable: false),
                seq = table.Column<long>(type: "bigint", nullable: false, defaultValueSql: "nextval('cr_backlog_seq')"),
                force = table.Column<bool>(type: "boolean", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_cr_backlog", x => new { x.queue, x.contract_id });
            });
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "cr_backlog");

        migrationBuilder.DropSequence(
            name: "cr_backlog_seq");
    }
}
