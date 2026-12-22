using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Aiursoft.WeChatExam.MySql.Migrations
{
    /// <inheritdoc />
    public partial class AddSelfServiceReferralProgram : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "ReferralRewardInFen",
                table: "PaymentOrders",
                type: "int",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<bool>(
                name: "IsSelfService",
                table: "DistributionChannels",
                type: "tinyint(1)",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "OwnerUserId",
                table: "DistributionChannels",
                type: "varchar(450)",
                maxLength: 450,
                nullable: true)
                .Annotation("MySql:CharSet", "utf8mb4");

            migrationBuilder.AddColumn<string>(
                name: "PayoutContact",
                table: "DistributionChannels",
                type: "varchar(128)",
                maxLength: 128,
                nullable: true)
                .Annotation("MySql:CharSet", "utf8mb4");

            migrationBuilder.AddColumn<bool>(
                name: "UseProductReferralRules",
                table: "Coupons",
                type: "tinyint(1)",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddCheckConstraint(
                name: "CK_PaymentOrders_ReferralRewardInFen",
                table: "PaymentOrders",
                sql: "`ReferralRewardInFen` >= 0");

            migrationBuilder.CreateIndex(
                name: "IX_DistributionChannels_OwnerUserId",
                table: "DistributionChannels",
                column: "OwnerUserId",
                unique: true);

            migrationBuilder.AddForeignKey(
                name: "FK_DistributionChannels_AspNetUsers_OwnerUserId",
                table: "DistributionChannels",
                column: "OwnerUserId",
                principalTable: "AspNetUsers",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_DistributionChannels_AspNetUsers_OwnerUserId",
                table: "DistributionChannels");

            migrationBuilder.DropCheckConstraint(
                name: "CK_PaymentOrders_ReferralRewardInFen",
                table: "PaymentOrders");

            migrationBuilder.DropIndex(
                name: "IX_DistributionChannels_OwnerUserId",
                table: "DistributionChannels");

            migrationBuilder.DropColumn(
                name: "ReferralRewardInFen",
                table: "PaymentOrders");

            migrationBuilder.DropColumn(
                name: "IsSelfService",
                table: "DistributionChannels");

            migrationBuilder.DropColumn(
                name: "OwnerUserId",
                table: "DistributionChannels");

            migrationBuilder.DropColumn(
                name: "PayoutContact",
                table: "DistributionChannels");

            migrationBuilder.DropColumn(
                name: "UseProductReferralRules",
                table: "Coupons");
        }
    }
}
