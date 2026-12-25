using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Hospital_Management_System.Migrations
{
    /// <inheritdoc />
    public partial class AddHotPathCompositeIndexes : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateIndex(
                name: "IX_Prescriptions_Status_CreatedAt",
                table: "Prescriptions",
                columns: new[] { "Status", "CreatedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_Prescriptions_Status_DispensedAt",
                table: "Prescriptions",
                columns: new[] { "Status", "DispensedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_Bills_Status_CreatedAt",
                table: "Bills",
                columns: new[] { "Status", "CreatedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_Admissions_PatientId_DischargeDate",
                table: "Admissions",
                columns: new[] { "PatientId", "DischargeDate" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_Prescriptions_Status_CreatedAt",
                table: "Prescriptions");

            migrationBuilder.DropIndex(
                name: "IX_Prescriptions_Status_DispensedAt",
                table: "Prescriptions");

            migrationBuilder.DropIndex(
                name: "IX_Bills_Status_CreatedAt",
                table: "Bills");

            migrationBuilder.DropIndex(
                name: "IX_Admissions_PatientId_DischargeDate",
                table: "Admissions");
        }
    }
}
