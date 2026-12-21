using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace K_Sweet_Kreations_Co_Backend_API.Migrations
{
    /// <inheritdoc />
    public partial class GuestOrdering : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "RecordId",
                table: "WebsiteSubmissions",
                type: "int",
                nullable: true);

            migrationBuilder.AlterColumn<int>(
                name: "CustomerId",
                table: "CustomerOrders",
                type: "int",
                nullable: true,
                oldClrType: typeof(int),
                oldType: "int");

            migrationBuilder.AddColumn<string>(
                name: "GuestEmail",
                table: "CustomerOrders",
                type: "nvarchar(150)",
                maxLength: 150,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "TrackingCodeHash",
                table: "CustomerOrders",
                type: "nvarchar(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AlterColumn<int>(
                name: "CustomerId",
                table: "CustomCakeRequests",
                type: "int",
                nullable: true,
                oldClrType: typeof(int),
                oldType: "int");

            migrationBuilder.AddColumn<string>(
                name: "GuestEmail",
                table: "CustomCakeRequests",
                type: "nvarchar(150)",
                maxLength: 150,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "TrackingCodeHash",
                table: "CustomCakeRequests",
                type: "nvarchar(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_CustomerOrders_TrackingCodeHash",
                table: "CustomerOrders",
                column: "TrackingCodeHash");

            migrationBuilder.CreateIndex(
                name: "IX_CustomCakeRequests_TrackingCodeHash",
                table: "CustomCakeRequests",
                column: "TrackingCodeHash");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_CustomerOrders_TrackingCodeHash",
                table: "CustomerOrders");

            migrationBuilder.DropIndex(
                name: "IX_CustomCakeRequests_TrackingCodeHash",
                table: "CustomCakeRequests");

            migrationBuilder.DropColumn(
                name: "RecordId",
                table: "WebsiteSubmissions");

            migrationBuilder.DropColumn(
                name: "GuestEmail",
                table: "CustomerOrders");

            migrationBuilder.DropColumn(
                name: "TrackingCodeHash",
                table: "CustomerOrders");

            migrationBuilder.DropColumn(
                name: "GuestEmail",
                table: "CustomCakeRequests");

            migrationBuilder.DropColumn(
                name: "TrackingCodeHash",
                table: "CustomCakeRequests");

            migrationBuilder.AlterColumn<int>(
                name: "CustomerId",
                table: "CustomerOrders",
                type: "int",
                nullable: false,
                defaultValue: 0,
                oldClrType: typeof(int),
                oldType: "int",
                oldNullable: true);

            migrationBuilder.AlterColumn<int>(
                name: "CustomerId",
                table: "CustomCakeRequests",
                type: "int",
                nullable: false,
                defaultValue: 0,
                oldClrType: typeof(int),
                oldType: "int",
                oldNullable: true);
        }
    }
}
