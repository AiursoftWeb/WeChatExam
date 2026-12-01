using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Aiursoft.WeChatExam.Sqlite.Migrations
{
    /// <inheritdoc />
    public partial class AddVipProductMaxPurchasesPerUser : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "MaxPurchasesPerUser",
                table: "VipProducts",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.AddCheckConstraint(
                name: "CK_VipProducts_MaxPurchasesPerUser",
                table: "VipProducts",
                sql: "`MaxPurchasesPerUser` IS NULL OR `MaxPurchasesPerUser` >= 1");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "CK_VipProducts_MaxPurchasesPerUser",
                table: "VipProducts");

            migrationBuilder.DropColumn(
                name: "MaxPurchasesPerUser",
                table: "VipProducts");
        }
    }
}
