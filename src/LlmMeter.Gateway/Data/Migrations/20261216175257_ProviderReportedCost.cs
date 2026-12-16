using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace LlmMeter.Gateway.Data.Migrations
{
    /// <inheritdoc />
    public partial class ProviderReportedCost : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<decimal>(
                name: "provider_reported_cost_usd",
                table: "usage_records",
                type: "numeric(20,12)",
                precision: 20,
                scale: 12,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "provider_reported_cost_usd",
                table: "usage_records");
        }
    }
}
