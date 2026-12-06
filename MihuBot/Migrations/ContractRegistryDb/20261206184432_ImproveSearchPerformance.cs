using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MihuBot.Migrations.ContractRegistryDb;

/// <inheritdoc />
public partial class _20261206184432_ImproveSearchPerformance : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateIndex(
            name: "IX_cr_contracts_search_vector_active",
            table: "cr_contracts",
            column: "search_vector",
            filter: "active")
            .Annotation("Npgsql:IndexMethod", "GIN");

        // More detailed term statistics let the planner tell common terms (walk the sort index and stop early) from rare
        // ones (use the GIN index), which the per-source LIMIT in ContractRegistryStore.SearchAsync relies on.
        migrationBuilder.Sql("ALTER TABLE cr_contracts ALTER COLUMN search_vector SET STATISTICS 1000;");
        migrationBuilder.Sql("ANALYZE cr_contracts;");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("ALTER TABLE cr_contracts ALTER COLUMN search_vector SET STATISTICS -1;");

        migrationBuilder.DropIndex(
            name: "IX_cr_contracts_search_vector_active",
            table: "cr_contracts");
    }
}
