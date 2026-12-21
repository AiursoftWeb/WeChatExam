using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Aiursoft.WeChatExam.Sqlite.Migrations
{
    /// <inheritdoc />
    public partial class AddCouponVipProductDiscountInFen : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "DiscountInFen",
                table: "CouponVipProducts",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.AddCheckConstraint(
                name: "CK_CouponVipProducts_DiscountInFen",
                table: "CouponVipProducts",
                sql: "`DiscountInFen` IS NULL OR `DiscountInFen` >= 0");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "CK_CouponVipProducts_DiscountInFen",
                table: "CouponVipProducts");

            migrationBuilder.DropColumn(
                name: "DiscountInFen",
                table: "CouponVipProducts");
        }
    }
}
