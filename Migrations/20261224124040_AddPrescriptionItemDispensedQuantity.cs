using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Hospital_Management_System.Migrations
{
    /// <inheritdoc />
    public partial class AddPrescriptionItemDispensedQuantity : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "DispensedQuantity",
                table: "PrescriptionItems",
                type: "integer",
                nullable: true);

            migrationBuilder.AddCheckConstraint(
                name: "ck_prescription_items_dispensed_qty_bound",
                table: "PrescriptionItems",
                sql: "\"DispensedQuantity\" IS NULL OR (\"DispensedQuantity\" >= 0 AND \"DispensedQuantity\" <= \"Quantity\")");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "ck_prescription_items_dispensed_qty_bound",
                table: "PrescriptionItems");

            migrationBuilder.DropColumn(
                name: "DispensedQuantity",
                table: "PrescriptionItems");
        }
    }
}
