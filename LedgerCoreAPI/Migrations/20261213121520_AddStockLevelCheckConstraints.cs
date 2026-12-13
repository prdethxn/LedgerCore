using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace LedgerCoreAPI.Migrations
{
    /// <inheritdoc />
    public partial class AddStockLevelCheckConstraints : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {   //Adding DB Schema level constraints to protect data integrity. In case app code is somehow bypassed by race conditions, for instance.
            migrationBuilder.Sql("""
                ALTER TABLE stock_levels
                ADD CONSTRAINT chk_stock_levels_on_hand_non_negative CHECK ("OnHand" >= 0),
                ADD CONSTRAINT chk_stock_levels_reserved_non_negative CHECK ("Reserved" >= 0),
                ADD CONSTRAINT chk_stock_levels_reserved_lte_on_hand CHECK ("Reserved" <= "OnHand")
                """);

        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                ALTER TABLE stock_levels
                DROP CONSTRAINT IF EXISTS chk_stock_levels_on_hand_non_negative,
                DROP CONSTRAINT IF EXISTS chk_stock_levels_reserved_non_negative,
                DROP CONSTRAINT IF EXISTS chk_stock_levels_reserved_lte_on_hand;
            """);
        }
    }
}
