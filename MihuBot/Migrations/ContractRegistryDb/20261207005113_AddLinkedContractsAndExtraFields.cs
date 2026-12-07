using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MihuBot.Migrations.ContractRegistryDb;

/// <inheritdoc />
public partial class _20261207005113_AddLinkedContractsAndExtraFields : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "type",
            table: "cr_parties",
            type: "text",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "linked_contract_id",
            table: "cr_contracts",
            type: "text",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "price_not_stated_reason",
            table: "cr_contracts",
            type: "text",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "procurement_number",
            table: "cr_contracts",
            type: "text",
            nullable: true);

        migrationBuilder.CreateIndex(
            name: "IX_cr_contracts_linked_contract_id",
            table: "cr_contracts",
            column: "linked_contract_id",
            filter: "linked_contract_id IS NOT NULL");

        // Existing rows predate these columns and the word-only search text; re-importing every month backfills both.
        // Unchanged records keep their content hash, so this doesn't queue any embedding or attachment work.
        migrationBuilder.Sql("UPDATE cr_months SET imported_hash = NULL;");

        // Extracted attachment text used to keep PostgreSQL parser tokens like "a.s." intact, which query terms never matched.
        // Stripping ASCII punctuation is what matters; other characters already separate tokens.
        migrationBuilder.Sql("UPDATE cr_attachments SET extracted_search_text = regexp_replace(extracted_search_text, '[[:punct:]]+', ' ', 'g') WHERE extracted_search_text ~ '[[:punct:]]';");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "IX_cr_contracts_linked_contract_id",
            table: "cr_contracts");

        migrationBuilder.DropColumn(
            name: "type",
            table: "cr_parties");

        migrationBuilder.DropColumn(
            name: "linked_contract_id",
            table: "cr_contracts");

        migrationBuilder.DropColumn(
            name: "price_not_stated_reason",
            table: "cr_contracts");

        migrationBuilder.DropColumn(
            name: "procurement_number",
            table: "cr_contracts");
    }
}
