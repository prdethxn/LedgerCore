using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace LedgerCoreAPI.Migrations
{
    /// <inheritdoc />
    public partial class AddMovementIndexes : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateIndex(
                name: "IX_movements_Sku_CreatedAt_Id",
                table: "movements",
                columns: new[] { "Sku", "CreatedAt", "Id" });

            migrationBuilder.CreateIndex(
                name: "IX_movements_TransferId",
                table: "movements",
                column: "TransferId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_movements_Sku_CreatedAt_Id",
                table: "movements");

            migrationBuilder.DropIndex(
                name: "IX_movements_TransferId",
                table: "movements");
        }
    }
}
