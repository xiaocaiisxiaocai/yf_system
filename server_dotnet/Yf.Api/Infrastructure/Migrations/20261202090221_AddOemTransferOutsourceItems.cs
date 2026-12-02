using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Yf.Api.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddOemTransferOutsourceItems : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "oem_transfer_outsource_items",
                columns: table => new
                {
                    transfer_id = table.Column<ulong>(type: "bigint unsigned", nullable: false),
                    outsource_item_id = table.Column<ulong>(type: "bigint unsigned", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_oem_transfer_outsource_items", x => new { x.transfer_id, x.outsource_item_id });
                    table.ForeignKey(
                        name: "fk_oem_transfer_outsource_items_item",
                        column: x => x.outsource_item_id,
                        principalTable: "outsource_items",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_oem_transfer_outsource_items_transfer",
                        column: x => x.transfer_id,
                        principalTable: "oem_transfers",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                })
                .Annotation("MySql:CharSet", "utf8mb4")
                .Annotation("Relational:Collation", "utf8mb4_unicode_ci");

            migrationBuilder.CreateIndex(
                name: "idx_oem_transfer_outsource_items_item",
                table: "oem_transfer_outsource_items",
                column: "outsource_item_id");

            // Existing transfers carry one work order each: it becomes that transfer's only linked work order.
            migrationBuilder.Sql("""
                INSERT INTO oem_transfer_outsource_items(transfer_id, outsource_item_id)
                SELECT id, outsource_item_id FROM oem_transfers WHERE outsource_item_id IS NOT NULL;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "oem_transfer_outsource_items");
        }
    }
}
