using Microsoft.EntityFrameworkCore.Migrations;
using NpgsqlTypes;

#nullable disable

namespace MihuBot.Migrations.ContractRegistryDb;

/// <inheritdoc />
public partial class _20261207005113_AddLinkedContractsAndExtraFields : Migration
{
    private const string WeightedSearchVectorSql =
        "setweight(to_tsvector('simple', publisher_search_text), 'A') || " +
        "setweight(to_tsvector('simple', party_search_text), 'B') || " +
        "setweight(to_tsvector('simple', subject_search_text), 'C') || " +
        "to_tsvector('simple', search_text)";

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

        migrationBuilder.AddColumn<string>(
            name: "publisher_search_text",
            table: "cr_contracts",
            type: "text",
            nullable: false,
            defaultValue: "");

        migrationBuilder.AddColumn<string>(
            name: "party_search_text",
            table: "cr_contracts",
            type: "text",
            nullable: false,
            defaultValue: "");

        migrationBuilder.AddColumn<string>(
            name: "subject_search_text",
            table: "cr_contracts",
            type: "text",
            nullable: false,
            defaultValue: "");

        migrationBuilder.AddColumn<DateTimeOffset>(
            name: "removed_upstream_at",
            table: "cr_attachments",
            type: "timestamp with time zone",
            nullable: true);

        migrationBuilder.CreateIndex(
            name: "IX_cr_contracts_linked_contract_id",
            table: "cr_contracts",
            column: "linked_contract_id",
            filter: "linked_contract_id IS NOT NULL");

        // The search vector now weighs the publisher, party and subject fields so filters can target them. A generated column's
        // expression can't be changed in place, so the column is re-added together with its indexes and statistics target.
        ReplaceSearchVector(migrationBuilder, WeightedSearchVectorSql);

        // Existing rows predate these columns and the word-only search text; re-importing every month backfills them.
        migrationBuilder.Sql("UPDATE cr_months SET imported_hash = NULL;");

        // Extracted attachment text used to keep PostgreSQL parser tokens like "a.s." intact, which query terms never matched.
        // Stripping ASCII punctuation is what matters; other characters already separate tokens.
        migrationBuilder.Sql("UPDATE cr_attachments SET extracted_search_text = regexp_replace(extracted_search_text, '[[:punct:]]+', ' ', 'g') WHERE extracted_search_text ~ '[[:punct:]]';");

        // Re-evaluate every contract against the rules once. Contracts imported before the work queues existed were never queued, and
        // attachment content embeddings now also depend on the rules. Unchanged records don't get queued by the re-import above.
        migrationBuilder.Sql("INSERT INTO cr_backlog (queue, contract_id, force) SELECT 0, id, false FROM cr_contracts ON CONFLICT DO NOTHING;");
        migrationBuilder.Sql("INSERT INTO cr_backlog (queue, contract_id, force) SELECT 1, id, false FROM cr_contracts WHERE attachment_count > 0 ON CONFLICT DO NOTHING;");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        ReplaceSearchVector(migrationBuilder, "to_tsvector('simple', search_text)");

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

        migrationBuilder.DropColumn(
            name: "publisher_search_text",
            table: "cr_contracts");

        migrationBuilder.DropColumn(
            name: "party_search_text",
            table: "cr_contracts");

        migrationBuilder.DropColumn(
            name: "subject_search_text",
            table: "cr_contracts");

        migrationBuilder.DropColumn(
            name: "removed_upstream_at",
            table: "cr_attachments");
    }

    private static void ReplaceSearchVector(MigrationBuilder migrationBuilder, string computedColumnSql)
    {
        migrationBuilder.DropIndex(
            name: "IX_cr_contracts_search_vector",
            table: "cr_contracts");

        migrationBuilder.DropIndex(
            name: "IX_cr_contracts_search_vector_active",
            table: "cr_contracts");

        migrationBuilder.DropColumn(
            name: "search_vector",
            table: "cr_contracts");

        migrationBuilder.AddColumn<NpgsqlTsVector>(
            name: "search_vector",
            table: "cr_contracts",
            type: "tsvector",
            nullable: true,
            computedColumnSql: computedColumnSql,
            stored: true);

        migrationBuilder.Sql("ALTER TABLE cr_contracts ALTER COLUMN search_vector SET STATISTICS 1000;");

        migrationBuilder.CreateIndex(
            name: "IX_cr_contracts_search_vector",
            table: "cr_contracts",
            column: "search_vector")
            .Annotation("Npgsql:IndexMethod", "GIN");

        migrationBuilder.CreateIndex(
            name: "IX_cr_contracts_search_vector_active",
            table: "cr_contracts",
            column: "search_vector",
            filter: "active")
            .Annotation("Npgsql:IndexMethod", "GIN");
    }
}
