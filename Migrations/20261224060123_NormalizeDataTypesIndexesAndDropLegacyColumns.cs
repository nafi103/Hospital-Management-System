using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Hospital_Management_System.Migrations
{
    /// <inheritdoc />
    public partial class NormalizeDataTypesIndexesAndDropLegacyColumns : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_Prescriptions_PatientId",
                table: "Prescriptions");

            migrationBuilder.DropIndex(
                name: "IX_Operations_SurgeonId",
                table: "Operations");

            migrationBuilder.DropIndex(
                name: "IX_Bills_PatientId",
                table: "Bills");

            migrationBuilder.DropColumn(
                name: "RespiratoryDistress",
                table: "PatientVitals");

            migrationBuilder.DropColumn(
                name: "MedicalHistoryJson",
                table: "Patients");

            migrationBuilder.Sql(@"
                ALTER TABLE ""Prescriptions""
                ALTER COLUMN ""SafetyWarningsJson"" TYPE jsonb
                USING CASE WHEN ""SafetyWarningsJson"" IS NULL OR btrim(""SafetyWarningsJson"") = '' THEN NULL ELSE ""SafetyWarningsJson""::jsonb END;
            ");

            migrationBuilder.AlterColumn<decimal>(
                name: "UnitPrice",
                table: "PrescriptionItems",
                type: "numeric(18,2)",
                precision: 18,
                scale: 2,
                nullable: false,
                oldClrType: typeof(decimal),
                oldType: "numeric");

            migrationBuilder.AlterColumn<decimal>(
                name: "DoseMorning",
                table: "PrescriptionItems",
                type: "numeric(6,2)",
                precision: 6,
                scale: 2,
                nullable: false,
                oldClrType: typeof(decimal),
                oldType: "numeric");

            migrationBuilder.AlterColumn<decimal>(
                name: "DoseEvening",
                table: "PrescriptionItems",
                type: "numeric(6,2)",
                precision: 6,
                scale: 2,
                nullable: false,
                oldClrType: typeof(decimal),
                oldType: "numeric");

            migrationBuilder.AlterColumn<decimal>(
                name: "DoseAfternoon",
                table: "PrescriptionItems",
                type: "numeric(6,2)",
                precision: 6,
                scale: 2,
                nullable: false,
                oldClrType: typeof(decimal),
                oldType: "numeric");

            migrationBuilder.AlterColumn<decimal>(
                name: "WeightKg",
                table: "PatientVitals",
                type: "numeric(6,2)",
                precision: 6,
                scale: 2,
                nullable: true,
                oldClrType: typeof(decimal),
                oldType: "numeric",
                oldNullable: true);

            migrationBuilder.AlterColumn<decimal>(
                name: "Temperature",
                table: "PatientVitals",
                type: "numeric(6,2)",
                precision: 6,
                scale: 2,
                nullable: false,
                oldClrType: typeof(decimal),
                oldType: "numeric");

            migrationBuilder.AlterColumn<decimal>(
                name: "Spo2",
                table: "PatientVitals",
                type: "numeric(6,2)",
                precision: 6,
                scale: 2,
                nullable: false,
                oldClrType: typeof(decimal),
                oldType: "numeric");

            migrationBuilder.AlterColumn<decimal>(
                name: "BloodSugar",
                table: "PatientVitals",
                type: "numeric(6,2)",
                precision: 6,
                scale: 2,
                nullable: true,
                oldClrType: typeof(decimal),
                oldType: "numeric",
                oldNullable: true);

            migrationBuilder.Sql(@"
                ALTER TABLE ""Patients""
                ALTER COLUMN ""EmergencyContactPhone"" TYPE character varying(20)
                USING CASE WHEN ""EmergencyContactPhone"" IS NULL THEN NULL ELSE '+880' || ""EmergencyContactPhone""::text END;

                ALTER TABLE ""Patients""
                ALTER COLUMN ""ContactInfo"" TYPE character varying(20)
                USING CASE WHEN ""ContactInfo"" IS NULL THEN NULL ELSE '+880' || ""ContactInfo""::text END;
            ");

            migrationBuilder.AlterColumn<decimal>(
                name: "UnitPrice",
                table: "Medicines",
                type: "numeric(18,2)",
                precision: 18,
                scale: 2,
                nullable: false,
                oldClrType: typeof(decimal),
                oldType: "numeric");

            migrationBuilder.AlterColumn<decimal>(
                name: "SubtotalAmount",
                table: "Bills",
                type: "numeric(18,2)",
                precision: 18,
                scale: 2,
                nullable: false,
                oldClrType: typeof(decimal),
                oldType: "numeric");

            migrationBuilder.AlterColumn<decimal>(
                name: "PaidAmount",
                table: "Bills",
                type: "numeric(18,2)",
                precision: 18,
                scale: 2,
                nullable: false,
                oldClrType: typeof(decimal),
                oldType: "numeric");

            migrationBuilder.AlterColumn<decimal>(
                name: "NetTotal",
                table: "Bills",
                type: "numeric(18,2)",
                precision: 18,
                scale: 2,
                nullable: false,
                oldClrType: typeof(decimal),
                oldType: "numeric");

            migrationBuilder.AlterColumn<decimal>(
                name: "DiscountAmount",
                table: "Bills",
                type: "numeric(18,2)",
                precision: 18,
                scale: 2,
                nullable: false,
                oldClrType: typeof(decimal),
                oldType: "numeric");

            migrationBuilder.AlterColumn<decimal>(
                name: "Amount",
                table: "BillItems",
                type: "numeric(18,2)",
                precision: 18,
                scale: 2,
                nullable: false,
                oldClrType: typeof(decimal),
                oldType: "numeric");

            migrationBuilder.AlterColumn<decimal>(
                name: "DailyRate",
                table: "Beds",
                type: "numeric(18,2)",
                precision: 18,
                scale: 2,
                nullable: false,
                oldClrType: typeof(decimal),
                oldType: "numeric");

            migrationBuilder.Sql(@"
                ALTER TABLE ""AiSuggestions""
                ALTER COLUMN ""SourceRecordIds"" TYPE jsonb USING ""SourceRecordIds""::jsonb,
                ALTER COLUMN ""PayloadJson"" TYPE jsonb USING ""PayloadJson""::jsonb,
                ALTER COLUMN ""EditedPayloadJson"" TYPE jsonb USING CASE WHEN ""EditedPayloadJson"" IS NULL OR btrim(""EditedPayloadJson"") = '' THEN NULL ELSE ""EditedPayloadJson""::jsonb END;
            ");

            migrationBuilder.CreateIndex(
                name: "ix_prescriptions_patient_status_billed",
                table: "Prescriptions",
                columns: new[] { "PatientId", "Status", "IsBilled" });

            migrationBuilder.CreateIndex(
                name: "ix_operations_surgeon_active",
                table: "Operations",
                columns: new[] { "SurgeonId", "OperationDatetime" },
                filter: "\"Status\" <> 3");

            migrationBuilder.CreateIndex(
                name: "ix_bills_patient_status",
                table: "Bills",
                columns: new[] { "PatientId", "Status" });

            migrationBuilder.CreateIndex(
                name: "ix_ai_suggestions_patient_type_created",
                table: "AiSuggestions",
                columns: new[] { "PatientId", "SuggestionType", "CreatedAt" },
                descending: new[] { false, false, true });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ix_prescriptions_patient_status_billed",
                table: "Prescriptions");

            migrationBuilder.DropIndex(
                name: "ix_operations_surgeon_active",
                table: "Operations");

            migrationBuilder.DropIndex(
                name: "ix_bills_patient_status",
                table: "Bills");

            migrationBuilder.DropIndex(
                name: "ix_ai_suggestions_patient_type_created",
                table: "AiSuggestions");

            migrationBuilder.AlterColumn<string>(
                name: "SafetyWarningsJson",
                table: "Prescriptions",
                type: "text",
                nullable: true,
                oldClrType: typeof(string),
                oldType: "jsonb",
                oldNullable: true);

            migrationBuilder.AlterColumn<decimal>(
                name: "UnitPrice",
                table: "PrescriptionItems",
                type: "numeric",
                nullable: false,
                oldClrType: typeof(decimal),
                oldType: "numeric(18,2)",
                oldPrecision: 18,
                oldScale: 2);

            migrationBuilder.AlterColumn<decimal>(
                name: "DoseMorning",
                table: "PrescriptionItems",
                type: "numeric",
                nullable: false,
                oldClrType: typeof(decimal),
                oldType: "numeric(6,2)",
                oldPrecision: 6,
                oldScale: 2);

            migrationBuilder.AlterColumn<decimal>(
                name: "DoseEvening",
                table: "PrescriptionItems",
                type: "numeric",
                nullable: false,
                oldClrType: typeof(decimal),
                oldType: "numeric(6,2)",
                oldPrecision: 6,
                oldScale: 2);

            migrationBuilder.AlterColumn<decimal>(
                name: "DoseAfternoon",
                table: "PrescriptionItems",
                type: "numeric",
                nullable: false,
                oldClrType: typeof(decimal),
                oldType: "numeric(6,2)",
                oldPrecision: 6,
                oldScale: 2);

            migrationBuilder.AlterColumn<decimal>(
                name: "WeightKg",
                table: "PatientVitals",
                type: "numeric",
                nullable: true,
                oldClrType: typeof(decimal),
                oldType: "numeric(6,2)",
                oldPrecision: 6,
                oldScale: 2,
                oldNullable: true);

            migrationBuilder.AlterColumn<decimal>(
                name: "Temperature",
                table: "PatientVitals",
                type: "numeric",
                nullable: false,
                oldClrType: typeof(decimal),
                oldType: "numeric(6,2)",
                oldPrecision: 6,
                oldScale: 2);

            migrationBuilder.AlterColumn<decimal>(
                name: "Spo2",
                table: "PatientVitals",
                type: "numeric",
                nullable: false,
                oldClrType: typeof(decimal),
                oldType: "numeric(6,2)",
                oldPrecision: 6,
                oldScale: 2);

            migrationBuilder.AlterColumn<decimal>(
                name: "BloodSugar",
                table: "PatientVitals",
                type: "numeric",
                nullable: true,
                oldClrType: typeof(decimal),
                oldType: "numeric(6,2)",
                oldPrecision: 6,
                oldScale: 2,
                oldNullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "RespiratoryDistress",
                table: "PatientVitals",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AlterColumn<long>(
                name: "EmergencyContactPhone",
                table: "Patients",
                type: "bigint",
                nullable: true,
                oldClrType: typeof(string),
                oldType: "character varying(20)",
                oldMaxLength: 20,
                oldNullable: true);

            migrationBuilder.AlterColumn<long>(
                name: "ContactInfo",
                table: "Patients",
                type: "bigint",
                nullable: true,
                oldClrType: typeof(string),
                oldType: "character varying(20)",
                oldMaxLength: 20,
                oldNullable: true);

            migrationBuilder.AddColumn<string>(
                name: "MedicalHistoryJson",
                table: "Patients",
                type: "text",
                nullable: false,
                defaultValue: "");

            migrationBuilder.AlterColumn<decimal>(
                name: "UnitPrice",
                table: "Medicines",
                type: "numeric",
                nullable: false,
                oldClrType: typeof(decimal),
                oldType: "numeric(18,2)",
                oldPrecision: 18,
                oldScale: 2);

            migrationBuilder.AlterColumn<decimal>(
                name: "SubtotalAmount",
                table: "Bills",
                type: "numeric",
                nullable: false,
                oldClrType: typeof(decimal),
                oldType: "numeric(18,2)",
                oldPrecision: 18,
                oldScale: 2);

            migrationBuilder.AlterColumn<decimal>(
                name: "PaidAmount",
                table: "Bills",
                type: "numeric",
                nullable: false,
                oldClrType: typeof(decimal),
                oldType: "numeric(18,2)",
                oldPrecision: 18,
                oldScale: 2);

            migrationBuilder.AlterColumn<decimal>(
                name: "NetTotal",
                table: "Bills",
                type: "numeric",
                nullable: false,
                oldClrType: typeof(decimal),
                oldType: "numeric(18,2)",
                oldPrecision: 18,
                oldScale: 2);

            migrationBuilder.AlterColumn<decimal>(
                name: "DiscountAmount",
                table: "Bills",
                type: "numeric",
                nullable: false,
                oldClrType: typeof(decimal),
                oldType: "numeric(18,2)",
                oldPrecision: 18,
                oldScale: 2);

            migrationBuilder.AlterColumn<decimal>(
                name: "Amount",
                table: "BillItems",
                type: "numeric",
                nullable: false,
                oldClrType: typeof(decimal),
                oldType: "numeric(18,2)",
                oldPrecision: 18,
                oldScale: 2);

            migrationBuilder.AlterColumn<decimal>(
                name: "DailyRate",
                table: "Beds",
                type: "numeric",
                nullable: false,
                oldClrType: typeof(decimal),
                oldType: "numeric(18,2)",
                oldPrecision: 18,
                oldScale: 2);

            migrationBuilder.AlterColumn<string>(
                name: "SourceRecordIds",
                table: "AiSuggestions",
                type: "text",
                nullable: false,
                oldClrType: typeof(string),
                oldType: "jsonb");

            migrationBuilder.AlterColumn<string>(
                name: "PayloadJson",
                table: "AiSuggestions",
                type: "text",
                nullable: false,
                oldClrType: typeof(string),
                oldType: "jsonb");

            migrationBuilder.AlterColumn<string>(
                name: "EditedPayloadJson",
                table: "AiSuggestions",
                type: "text",
                nullable: true,
                oldClrType: typeof(string),
                oldType: "jsonb",
                oldNullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_Prescriptions_PatientId",
                table: "Prescriptions",
                column: "PatientId");

            migrationBuilder.CreateIndex(
                name: "IX_Operations_SurgeonId",
                table: "Operations",
                column: "SurgeonId");

            migrationBuilder.CreateIndex(
                name: "IX_Bills_PatientId",
                table: "Bills",
                column: "PatientId");
        }
    }
}
