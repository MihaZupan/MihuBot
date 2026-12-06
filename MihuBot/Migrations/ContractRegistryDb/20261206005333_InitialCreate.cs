using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;
using NpgsqlTypes;

#pragma warning disable CA1861 // Avoid constant arrays as arguments

#nullable disable

namespace MihuBot.Migrations.ContractRegistryDb;

/// <inheritdoc />
public partial class _20261206005333_InitialCreate : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "cr_catalog",
            columns: table => new
            {
                id = table.Column<int>(type: "integer", nullable: false),
                fetched_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_cr_catalog", x => x.id);
            });

        migrationBuilder.CreateTable(
            name: "cr_contracts",
            columns: table => new
            {
                id = table.Column<long>(type: "bigint", nullable: false)
                    .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                version_id = table.Column<string>(type: "text", nullable: false),
                month = table.Column<int>(type: "integer", nullable: false),
                contract_id = table.Column<string>(type: "text", nullable: true),
                published_at = table.Column<string>(type: "text", nullable: true),
                signed_at = table.Column<string>(type: "text", nullable: true),
                active = table.Column<bool>(type: "boolean", nullable: true),
                subject = table.Column<string>(type: "text", nullable: true),
                publisher = table.Column<string>(type: "text", nullable: true),
                publisher_ico = table.Column<string>(type: "text", nullable: true),
                publisher_data_box = table.Column<string>(type: "text", nullable: true),
                publisher_address = table.Column<string>(type: "text", nullable: true),
                publisher_department = table.Column<string>(type: "text", nullable: true),
                publisher_is_recipient = table.Column<string>(type: "text", nullable: true),
                publisher_is_payer = table.Column<string>(type: "text", nullable: true),
                reference = table.Column<string>(type: "text", nullable: true),
                value_without_vat_czk = table.Column<decimal>(type: "numeric(18,2)", nullable: true),
                value_with_vat_czk = table.Column<decimal>(type: "numeric(18,2)", nullable: true),
                effective_value_czk = table.Column<decimal>(type: "numeric(18,2)", nullable: true),
                foreign_currency = table.Column<string>(type: "text", nullable: true),
                foreign_currency_value = table.Column<decimal>(type: "numeric(18,2)", nullable: true),
                approved_by = table.Column<string>(type: "text", nullable: true),
                note = table.Column<string>(type: "text", nullable: true),
                attachment_count = table.Column<int>(type: "integer", nullable: false),
                search_text = table.Column<string>(type: "text", nullable: false),
                search_vector = table.Column<NpgsqlTsVector>(type: "tsvector", nullable: true)
                    .Annotation("Npgsql:TsVectorConfig", "simple")
                    .Annotation("Npgsql:TsVectorProperties", new[] { "search_text" }),
                content_hash = table.Column<string>(type: "text", nullable: false),
                first_seen_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                last_seen_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                deleted_upstream_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_cr_contracts", x => x.id);
            });

        migrationBuilder.CreateTable(
            name: "cr_months",
            columns: table => new
            {
                month = table.Column<int>(type: "integer", nullable: false),
                source = table.Column<string>(type: "text", nullable: false),
                expected_bytes = table.Column<long>(type: "bigint", nullable: false),
                hash_algorithm = table.Column<string>(type: "text", nullable: false),
                expected_hash = table.Column<string>(type: "text", nullable: false),
                generated = table.Column<string>(type: "text", nullable: false),
                imported_hash = table.Column<string>(type: "text", nullable: true),
                record_count = table.Column<int>(type: "integer", nullable: true),
                deleted_count = table.Column<int>(type: "integer", nullable: false),
                last_synced_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_cr_months", x => x.month);
            });

        migrationBuilder.CreateTable(
            name: "cr_attachments",
            columns: table => new
            {
                contract_id = table.Column<long>(type: "bigint", nullable: false),
                attachment_index = table.Column<int>(type: "integer", nullable: false),
                file_name = table.Column<string>(type: "text", nullable: false),
                hash_algorithm = table.Column<string>(type: "text", nullable: true),
                hash_value = table.Column<string>(type: "text", nullable: true),
                upstream_url = table.Column<string>(type: "text", nullable: true),
                local_status = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                storage_path = table.Column<string>(type: "text", nullable: true),
                local_size_bytes = table.Column<long>(type: "bigint", nullable: true),
                content_type = table.Column<string>(type: "text", nullable: true),
                downloaded_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                pinned = table.Column<bool>(type: "boolean", nullable: false, defaultValue: false),
                last_error = table.Column<string>(type: "text", nullable: true),
                attempt_count = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                next_attempt_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                extracted_text = table.Column<string>(type: "text", nullable: true),
                extracted_search_text = table.Column<string>(type: "text", nullable: false, defaultValue: ""),
                extracted_search_vector = table.Column<NpgsqlTsVector>(type: "tsvector", nullable: true)
                    .Annotation("Npgsql:TsVectorConfig", "simple")
                    .Annotation("Npgsql:TsVectorProperties", new[] { "extracted_search_text" }),
                extracted_by = table.Column<string>(type: "text", nullable: true),
                extracted_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                content_embedding_pending = table.Column<bool>(type: "boolean", nullable: false, defaultValue: false),
                content_embedding_chunks = table.Column<int>(type: "integer", nullable: false, defaultValue: 0)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_cr_attachments", x => new { x.contract_id, x.attachment_index });
                table.ForeignKey(
                    name: "FK_cr_attachments_cr_contracts_contract_id",
                    column: x => x.contract_id,
                    principalTable: "cr_contracts",
                    principalColumn: "id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "cr_embeddings",
            columns: table => new
            {
                contract_id = table.Column<long>(type: "bigint", nullable: false),
                content_hash = table.Column<string>(type: "text", nullable: false),
                embedded_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_cr_embeddings", x => x.contract_id);
                table.ForeignKey(
                    name: "FK_cr_embeddings_cr_contracts_contract_id",
                    column: x => x.contract_id,
                    principalTable: "cr_contracts",
                    principalColumn: "id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "cr_parties",
            columns: table => new
            {
                contract_id = table.Column<long>(type: "bigint", nullable: false),
                party_index = table.Column<int>(type: "integer", nullable: false),
                name = table.Column<string>(type: "text", nullable: true),
                ico = table.Column<string>(type: "text", nullable: true),
                data_box = table.Column<string>(type: "text", nullable: true),
                address = table.Column<string>(type: "text", nullable: true),
                department = table.Column<string>(type: "text", nullable: true),
                is_recipient = table.Column<string>(type: "text", nullable: true),
                is_payer = table.Column<string>(type: "text", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_cr_parties", x => new { x.contract_id, x.party_index });
                table.ForeignKey(
                    name: "FK_cr_parties_cr_contracts_contract_id",
                    column: x => x.contract_id,
                    principalTable: "cr_contracts",
                    principalColumn: "id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "IX_cr_attachments_contract_id_attachment_index",
            table: "cr_attachments",
            columns: new[] { "contract_id", "attachment_index" },
            filter: "content_embedding_pending");

        migrationBuilder.CreateIndex(
            name: "IX_cr_attachments_extracted_search_vector",
            table: "cr_attachments",
            column: "extracted_search_vector")
            .Annotation("Npgsql:IndexMethod", "GIN");

        migrationBuilder.CreateIndex(
            name: "IX_cr_attachments_local_status_contract_id",
            table: "cr_attachments",
            columns: new[] { "local_status", "contract_id" },
            filter: "local_status <> 0");

        migrationBuilder.CreateIndex(
            name: "IX_cr_attachments_storage_path",
            table: "cr_attachments",
            column: "storage_path",
            filter: "storage_path IS NOT NULL");

        migrationBuilder.CreateIndex(
            name: "IX_cr_contracts_contract_id_id",
            table: "cr_contracts",
            columns: new[] { "contract_id", "id" },
            descending: new[] { false, true });

        migrationBuilder.CreateIndex(
            name: "IX_cr_contracts_deleted_upstream_at",
            table: "cr_contracts",
            column: "deleted_upstream_at",
            filter: "deleted_upstream_at IS NOT NULL");

        migrationBuilder.CreateIndex(
            name: "IX_cr_contracts_effective_value_czk_id",
            table: "cr_contracts",
            columns: new[] { "effective_value_czk", "id" },
            descending: Array.Empty<bool>());

        migrationBuilder.CreateIndex(
            name: "IX_cr_contracts_month_version_id",
            table: "cr_contracts",
            columns: new[] { "month", "version_id" });

        migrationBuilder.CreateIndex(
            name: "IX_cr_contracts_published_at_id",
            table: "cr_contracts",
            columns: new[] { "published_at", "id" },
            descending: Array.Empty<bool>());

        migrationBuilder.CreateIndex(
            name: "IX_cr_contracts_publisher_ico_id",
            table: "cr_contracts",
            columns: new[] { "publisher_ico", "id" },
            descending: new[] { false, true });

        migrationBuilder.CreateIndex(
            name: "IX_cr_contracts_search_vector",
            table: "cr_contracts",
            column: "search_vector")
            .Annotation("Npgsql:IndexMethod", "GIN");

        migrationBuilder.CreateIndex(
            name: "IX_cr_contracts_version_id",
            table: "cr_contracts",
            column: "version_id",
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_cr_parties_ico_contract_id",
            table: "cr_parties",
            columns: new[] { "ico", "contract_id" },
            filter: "ico IS NOT NULL");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "cr_attachments");

        migrationBuilder.DropTable(
            name: "cr_catalog");

        migrationBuilder.DropTable(
            name: "cr_embeddings");

        migrationBuilder.DropTable(
            name: "cr_months");

        migrationBuilder.DropTable(
            name: "cr_parties");

        migrationBuilder.DropTable(
            name: "cr_contracts");
    }
}
