using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace PayBridge.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class RemovePaymentDescriptionAndCountry : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "country_code",
                table: "payments");

            migrationBuilder.DropColumn(
                name: "description",
                table: "payments");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "country_code",
                table: "payments",
                type: "character(2)",
                fixedLength: true,
                maxLength: 2,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "description",
                table: "payments",
                type: "character varying(500)",
                maxLength: 500,
                nullable: true);
        }
    }
}
