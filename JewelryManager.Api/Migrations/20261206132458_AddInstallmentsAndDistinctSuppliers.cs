using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace JewelryManager.Api.Migrations
{
    /// <inheritdoc />
    public partial class AddInstallmentsAndDistinctSuppliers : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "InstallmentNumber",
                table: "StatementLines",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "InstallmentTotal",
                table: "StatementLines",
                type: "integer",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "SupplierDistinctPairs",
                columns: table => new
                {
                    BusinessId = table.Column<Guid>(type: "uuid", nullable: false),
                    FirstId = table.Column<Guid>(type: "uuid", nullable: false),
                    SecondId = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SupplierDistinctPairs", x => new { x.BusinessId, x.FirstId, x.SecondId });
                    table.ForeignKey(
                        name: "FK_SupplierDistinctPairs_Businesses_BusinessId",
                        column: x => x.BusinessId,
                        principalTable: "Businesses",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_SupplierDistinctPairs_Suppliers_FirstId",
                        column: x => x.FirstId,
                        principalTable: "Suppliers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_SupplierDistinctPairs_Suppliers_SecondId",
                        column: x => x.SecondId,
                        principalTable: "Suppliers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_SupplierDistinctPairs_FirstId",
                table: "SupplierDistinctPairs",
                column: "FirstId");

            migrationBuilder.CreateIndex(
                name: "IX_SupplierDistinctPairs_SecondId",
                table: "SupplierDistinctPairs",
                column: "SecondId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "SupplierDistinctPairs");

            migrationBuilder.DropColumn(
                name: "InstallmentNumber",
                table: "StatementLines");

            migrationBuilder.DropColumn(
                name: "InstallmentTotal",
                table: "StatementLines");
        }
    }
}
