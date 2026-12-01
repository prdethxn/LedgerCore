using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace LedgerCoreAPI.Migrations
{
    /// <inheritdoc />
    public partial class AddAppendOnlyTrigger : Migration
    {
        /// <inheritdoc />
               protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
            CREATE OR REPLACE FUNCTION prevent_movements_modification()
            RETURNS TRIGGER AS $$
            BEGIN
                RAISE EXCEPTION 'Movements table is append-only: % operations are not allowed.', TG_OP;
            END;
            $$ LANGUAGE plpgsql;

            CREATE TRIGGER trigger_prevent_movements_append_only
            BEFORE UPDATE OR DELETE ON movements
            FOR EACH ROW
            EXECUTE FUNCTION prevent_movements_modification();
            """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
            DROP TRIGGER IF EXISTS trigger_prevent_movements_append_only ON movements;
            DROP FUNCTION IF EXISTS prevent_movements_modification();
            """);
        }
    }
}
