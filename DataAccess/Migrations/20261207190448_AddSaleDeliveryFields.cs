using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Onion.DataAccess.Migrations
{
    /// <inheritdoc />
    public partial class AddSaleDeliveryFields : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(@"
                ALTER TABLE IF EXISTS ""Sales"" ADD COLUMN IF NOT EXISTS ""DeliveryAddress"" text NULL;
                ALTER TABLE IF EXISTS ""Sales"" ADD COLUMN IF NOT EXISTS ""DeliveryFee"" numeric NOT NULL DEFAULT 0;
                ALTER TABLE IF EXISTS ""Sales"" ADD COLUMN IF NOT EXISTS ""IsDelivery"" boolean NOT NULL DEFAULT false;
            ");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(@"
                ALTER TABLE IF EXISTS ""Sales"" DROP COLUMN IF EXISTS ""DeliveryAddress"";
                ALTER TABLE IF EXISTS ""Sales"" DROP COLUMN IF EXISTS ""DeliveryFee"";
                ALTER TABLE IF EXISTS ""Sales"" DROP COLUMN IF EXISTS ""IsDelivery"";
            ");
        }
    }
}
