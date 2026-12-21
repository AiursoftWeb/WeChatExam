using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Aiursoft.WeChatExam.MySql.Migrations
{
    /// <inheritdoc />
    public partial class AddVipProductBundlesAndReferralFields : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "ReferralDiscountInFen",
                table: "VipProducts",
                type: "int",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<int>(
                name: "ReferralRewardInFen",
                table: "VipProducts",
                type: "int",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.CreateTable(
                name: "VipProductCategories",
                columns: table => new
                {
                    VipProductId = table.Column<Guid>(type: "char(36)", nullable: false, collation: "ascii_general_ci"),
                    TotalCategoryId = table.Column<Guid>(type: "char(36)", nullable: false, collation: "ascii_general_ci")
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_VipProductCategories", x => new { x.VipProductId, x.TotalCategoryId });
                    table.ForeignKey(
                        name: "FK_VipProductCategories_TotalCategories_TotalCategoryId",
                        column: x => x.TotalCategoryId,
                        principalTable: "TotalCategories",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_VipProductCategories_VipProducts_VipProductId",
                        column: x => x.VipProductId,
                        principalTable: "VipProducts",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                })
                .Annotation("MySql:CharSet", "utf8mb4");

            migrationBuilder.CreateTable(
                name: "VipProductInstitutions",
                columns: table => new
                {
                    VipProductId = table.Column<Guid>(type: "char(36)", nullable: false, collation: "ascii_general_ci"),
                    InstitutionId = table.Column<Guid>(type: "char(36)", nullable: false, collation: "ascii_general_ci")
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_VipProductInstitutions", x => new { x.VipProductId, x.InstitutionId });
                    table.ForeignKey(
                        name: "FK_VipProductInstitutions_Institutions_InstitutionId",
                        column: x => x.InstitutionId,
                        principalTable: "Institutions",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_VipProductInstitutions_VipProducts_VipProductId",
                        column: x => x.VipProductId,
                        principalTable: "VipProducts",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                })
                .Annotation("MySql:CharSet", "utf8mb4");

            migrationBuilder.AddCheckConstraint(
                name: "CK_VipProducts_BundleTarget",
                table: "VipProducts",
                sql: "`Type` <> 3 OR (`TotalCategoryId` IS NULL AND `InstitutionId` IS NULL)");

            migrationBuilder.AddCheckConstraint(
                name: "CK_VipProducts_ReferralAmounts",
                table: "VipProducts",
                sql: "`ReferralDiscountInFen` >= 0 AND `ReferralRewardInFen` >= 0");

            migrationBuilder.CreateIndex(
                name: "IX_VipProductCategories_TotalCategoryId",
                table: "VipProductCategories",
                column: "TotalCategoryId");

            migrationBuilder.CreateIndex(
                name: "IX_VipProductInstitutions_InstitutionId",
                table: "VipProductInstitutions",
                column: "InstitutionId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "VipProductCategories");

            migrationBuilder.DropTable(
                name: "VipProductInstitutions");

            migrationBuilder.DropCheckConstraint(
                name: "CK_VipProducts_BundleTarget",
                table: "VipProducts");

            migrationBuilder.DropCheckConstraint(
                name: "CK_VipProducts_ReferralAmounts",
                table: "VipProducts");

            migrationBuilder.DropColumn(
                name: "ReferralDiscountInFen",
                table: "VipProducts");

            migrationBuilder.DropColumn(
                name: "ReferralRewardInFen",
                table: "VipProducts");
        }
    }
}
