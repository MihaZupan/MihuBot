using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MihuBot.Migrations.ContractRegistryDb;

/// <inheritdoc />
public partial class _20261206021810_SimplifyAttachmentStorage : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "IX_cr_attachments_storage_path",
            table: "cr_attachments");

        migrationBuilder.DropColumn(
            name: "pinned",
            table: "cr_attachments");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<bool>(
            name: "pinned",
            table: "cr_attachments",
            type: "boolean",
            nullable: false,
            defaultValue: false);

        migrationBuilder.CreateIndex(
            name: "IX_cr_attachments_storage_path",
            table: "cr_attachments",
            column: "storage_path",
            filter: "storage_path IS NOT NULL");
    }
}
