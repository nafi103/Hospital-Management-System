using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Hospital_Management_System.Migrations
{
    /// <inheritdoc />
    public partial class AddConcurrencyIndexesAndGistExclusion : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_BedTransfers_AdmissionId",
                table: "BedTransfers");

            migrationBuilder.DropIndex(
                name: "IX_BedTransfers_BedId",
                table: "BedTransfers");

            migrationBuilder.DropIndex(
                name: "ix_appointments_doctor_slot_active",
                table: "Appointments");

            migrationBuilder.DropIndex(
                name: "IX_Admissions_PatientId",
                table: "Admissions");

            migrationBuilder.AddColumn<uint>(
                name: "xmin",
                table: "Prescriptions",
                type: "xid",
                rowVersion: true,
                nullable: false,
                defaultValue: 0u);

            migrationBuilder.AddColumn<uint>(
                name: "xmin",
                table: "MedicineBatches",
                type: "xid",
                rowVersion: true,
                nullable: false,
                defaultValue: 0u);

            migrationBuilder.CreateIndex(
                name: "ix_payment_transactions_previous_hash",
                table: "PaymentTransactions",
                column: "PreviousHash",
                unique: true,
                filter: "\"PreviousHash\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "ix_medicine_batches_medicine_batch_number",
                table: "MedicineBatches",
                columns: new[] { "MedicineId", "BatchNumber" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_bed_transfers_admission_active",
                table: "BedTransfers",
                column: "AdmissionId",
                unique: true,
                filter: "\"EndDate\" IS NULL");

            migrationBuilder.CreateIndex(
                name: "ix_bed_transfers_bed_active",
                table: "BedTransfers",
                column: "BedId",
                unique: true,
                filter: "\"EndDate\" IS NULL");

            migrationBuilder.CreateIndex(
                name: "ix_appointments_doctor_slot_active",
                table: "Appointments",
                columns: new[] { "DoctorId", "AppointmentDatetime" },
                unique: true,
                filter: "\"Status\" NOT IN (1, 2)");

            migrationBuilder.CreateIndex(
                name: "ix_admissions_patient_active",
                table: "Admissions",
                column: "PatientId",
                unique: true,
                filter: "\"DischargeDate\" IS NULL");

            migrationBuilder.Sql("CREATE EXTENSION IF NOT EXISTS btree_gist;");
            migrationBuilder.Sql(@"
                ALTER TABLE ""Appointments""
                ADD CONSTRAINT ex_appointments_doctor_no_overlap
                EXCLUDE USING gist (
                    ""DoctorId"" WITH =,
                    tstzrange(""AppointmentDatetime"", ""EndTime"", '[)') WITH &&
                )
                WHERE (""Status"" NOT IN (1, 2));
            ");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(@"ALTER TABLE ""Appointments"" DROP CONSTRAINT IF EXISTS ex_appointments_doctor_no_overlap;");

            migrationBuilder.DropIndex(
                name: "ix_payment_transactions_previous_hash",
                table: "PaymentTransactions");

            migrationBuilder.DropIndex(
                name: "ix_medicine_batches_medicine_batch_number",
                table: "MedicineBatches");

            migrationBuilder.DropIndex(
                name: "ix_bed_transfers_admission_active",
                table: "BedTransfers");

            migrationBuilder.DropIndex(
                name: "ix_bed_transfers_bed_active",
                table: "BedTransfers");

            migrationBuilder.DropIndex(
                name: "ix_appointments_doctor_slot_active",
                table: "Appointments");

            migrationBuilder.DropIndex(
                name: "ix_admissions_patient_active",
                table: "Admissions");

            migrationBuilder.DropColumn(
                name: "xmin",
                table: "Prescriptions");

            migrationBuilder.DropColumn(
                name: "xmin",
                table: "MedicineBatches");

            migrationBuilder.CreateIndex(
                name: "IX_BedTransfers_AdmissionId",
                table: "BedTransfers",
                column: "AdmissionId");

            migrationBuilder.CreateIndex(
                name: "IX_BedTransfers_BedId",
                table: "BedTransfers",
                column: "BedId");

            migrationBuilder.CreateIndex(
                name: "ix_appointments_doctor_slot_active",
                table: "Appointments",
                columns: new[] { "DoctorId", "AppointmentDatetime" },
                unique: true,
                filter: "\"Status\" <> 2");

            migrationBuilder.CreateIndex(
                name: "IX_Admissions_PatientId",
                table: "Admissions",
                column: "PatientId");
        }
    }
}
