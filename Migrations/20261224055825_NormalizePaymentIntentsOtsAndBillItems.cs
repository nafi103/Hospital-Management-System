using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

#pragma warning disable CA1814 // Prefer jagged arrays over multidimensional

namespace Hospital_Management_System.Migrations
{
    /// <inheritdoc />
    public partial class NormalizePaymentIntentsOtsAndBillItems : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "AdmissionId",
                table: "Operations",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "EndTime",
                table: "Operations",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "OperatingTheatreId",
                table: "Operations",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<decimal>(
                name: "ProcedureFee",
                table: "Operations",
                type: "numeric(18,2)",
                nullable: false,
                defaultValue: 0m);

            migrationBuilder.AddColumn<int>(
                name: "ReservedRecoveryBedId",
                table: "Operations",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "BedTransferId",
                table: "BillItems",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "BilledFromDate",
                table: "BillItems",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "BilledToDate",
                table: "BillItems",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "OperationId",
                table: "BillItems",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "PrescriptionId",
                table: "BillItems",
                type: "integer",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "OperatingTheatres",
                columns: table => new
                {
                    Id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    Code = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: false),
                    Name = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: false),
                    IsActive = table.Column<bool>(type: "boolean", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_OperatingTheatres", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "PaymentIntents",
                columns: table => new
                {
                    Id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    PaymentId = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    BillId = table.Column<int>(type: "integer", nullable: false),
                    InitiatedByUserId = table.Column<int>(type: "integer", nullable: false),
                    ExpectedAmount = table.Column<decimal>(type: "numeric(18,2)", nullable: false),
                    Currency = table.Column<string>(type: "character varying(10)", maxLength: 10, nullable: false),
                    Status = table.Column<int>(type: "integer", nullable: false),
                    CompletedTrxId = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PaymentIntents", x => x.Id);
                    table.CheckConstraint("ck_payment_intents_amount_pos", "\"ExpectedAmount\" > 0");
                    table.ForeignKey(
                        name: "FK_PaymentIntents_Bills_BillId",
                        column: x => x.BillId,
                        principalTable: "Bills",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_PaymentIntents_Users_InitiatedByUserId",
                        column: x => x.InitiatedByUserId,
                        principalTable: "Users",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.InsertData(
                table: "OperatingTheatres",
                columns: new[] { "Id", "Code", "CreatedAt", "IsActive", "Name", "UpdatedAt" },
                values: new object[,]
                {
                    { 1, "OT-1", new DateTime(2024, 1, 1, 0, 0, 0, 0, DateTimeKind.Utc), true, "OT-1 (General Surgery)", new DateTime(2024, 1, 1, 0, 0, 0, 0, DateTimeKind.Utc) },
                    { 2, "OT-2", new DateTime(2024, 1, 1, 0, 0, 0, 0, DateTimeKind.Utc), true, "OT-2 (Orthopedic & Trauma)", new DateTime(2024, 1, 1, 0, 0, 0, 0, DateTimeKind.Utc) },
                    { 3, "OT-3", new DateTime(2024, 1, 1, 0, 0, 0, 0, DateTimeKind.Utc), true, "OT-3 (Laparoscopic / Day Care)", new DateTime(2024, 1, 1, 0, 0, 0, 0, DateTimeKind.Utc) },
                    { 4, "OT-CARDIAC", new DateTime(2024, 1, 1, 0, 0, 0, 0, DateTimeKind.Utc), true, "Cardiac OT", new DateTime(2024, 1, 1, 0, 0, 0, 0, DateTimeKind.Utc) },
                    { 5, "OT-NEURO", new DateTime(2024, 1, 1, 0, 0, 0, 0, DateTimeKind.Utc), true, "Neuro OT", new DateTime(2024, 1, 1, 0, 0, 0, 0, DateTimeKind.Utc) }
                });

            migrationBuilder.CreateIndex(
                name: "IX_Operations_AdmissionId",
                table: "Operations",
                column: "AdmissionId");

            migrationBuilder.CreateIndex(
                name: "IX_Operations_OperatingTheatreId",
                table: "Operations",
                column: "OperatingTheatreId");

            migrationBuilder.CreateIndex(
                name: "IX_Operations_ReservedRecoveryBedId",
                table: "Operations",
                column: "ReservedRecoveryBedId");

            migrationBuilder.AddCheckConstraint(
                name: "ck_operations_procedure_fee_nonneg",
                table: "Operations",
                sql: "\"ProcedureFee\" >= 0");

            migrationBuilder.AddCheckConstraint(
                name: "ck_operations_time_order",
                table: "Operations",
                sql: "\"EndTime\" IS NULL OR \"EndTime\" > \"OperationDatetime\"");

            migrationBuilder.CreateIndex(
                name: "ix_bill_items_operation_id",
                table: "BillItems",
                column: "OperationId",
                unique: true,
                filter: "\"OperationId\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "ix_bill_items_prescription_id",
                table: "BillItems",
                column: "PrescriptionId",
                unique: true,
                filter: "\"PrescriptionId\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_BillItems_BedTransferId",
                table: "BillItems",
                column: "BedTransferId");

            migrationBuilder.AddCheckConstraint(
                name: "ck_bill_items_date_order",
                table: "BillItems",
                sql: "\"BilledFromDate\" IS NULL OR \"BilledToDate\" IS NULL OR \"BilledToDate\" >= \"BilledFromDate\"");

            migrationBuilder.CreateIndex(
                name: "IX_OperatingTheatres_Code",
                table: "OperatingTheatres",
                column: "Code",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_PaymentIntents_BillId_Status",
                table: "PaymentIntents",
                columns: new[] { "BillId", "Status" });

            migrationBuilder.CreateIndex(
                name: "IX_PaymentIntents_InitiatedByUserId",
                table: "PaymentIntents",
                column: "InitiatedByUserId");

            migrationBuilder.CreateIndex(
                name: "IX_PaymentIntents_PaymentId",
                table: "PaymentIntents",
                column: "PaymentId",
                unique: true);

            migrationBuilder.AddForeignKey(
                name: "FK_BillItems_BedTransfers_BedTransferId",
                table: "BillItems",
                column: "BedTransferId",
                principalTable: "BedTransfers",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_BillItems_Operations_OperationId",
                table: "BillItems",
                column: "OperationId",
                principalTable: "Operations",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_BillItems_Prescriptions_PrescriptionId",
                table: "BillItems",
                column: "PrescriptionId",
                principalTable: "Prescriptions",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_Operations_Admissions_AdmissionId",
                table: "Operations",
                column: "AdmissionId",
                principalTable: "Admissions",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_Operations_Beds_ReservedRecoveryBedId",
                table: "Operations",
                column: "ReservedRecoveryBedId",
                principalTable: "Beds",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_Operations_OperatingTheatres_OperatingTheatreId",
                table: "Operations",
                column: "OperatingTheatreId",
                principalTable: "OperatingTheatres",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);

            // Backfill OperatingTheatreId and default 2-hour EndTime for existing rows
            migrationBuilder.Sql(@"
                UPDATE ""Operations"" o
                SET ""OperatingTheatreId"" = ot.""Id""
                FROM ""OperatingTheatres"" ot
                WHERE o.""OperatingTheatreId"" IS NULL AND o.""OtRoom"" = ot.""Name"";

                UPDATE ""Operations""
                SET ""EndTime"" = ""OperationDatetime"" + interval '2 hours'
                WHERE ""EndTime"" IS NULL;
            ");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_BillItems_BedTransfers_BedTransferId",
                table: "BillItems");

            migrationBuilder.DropForeignKey(
                name: "FK_BillItems_Operations_OperationId",
                table: "BillItems");

            migrationBuilder.DropForeignKey(
                name: "FK_BillItems_Prescriptions_PrescriptionId",
                table: "BillItems");

            migrationBuilder.DropForeignKey(
                name: "FK_Operations_Admissions_AdmissionId",
                table: "Operations");

            migrationBuilder.DropForeignKey(
                name: "FK_Operations_Beds_ReservedRecoveryBedId",
                table: "Operations");

            migrationBuilder.DropForeignKey(
                name: "FK_Operations_OperatingTheatres_OperatingTheatreId",
                table: "Operations");

            migrationBuilder.DropTable(
                name: "OperatingTheatres");

            migrationBuilder.DropTable(
                name: "PaymentIntents");

            migrationBuilder.DropIndex(
                name: "IX_Operations_AdmissionId",
                table: "Operations");

            migrationBuilder.DropIndex(
                name: "IX_Operations_OperatingTheatreId",
                table: "Operations");

            migrationBuilder.DropIndex(
                name: "IX_Operations_ReservedRecoveryBedId",
                table: "Operations");

            migrationBuilder.DropCheckConstraint(
                name: "ck_operations_procedure_fee_nonneg",
                table: "Operations");

            migrationBuilder.DropCheckConstraint(
                name: "ck_operations_time_order",
                table: "Operations");

            migrationBuilder.DropIndex(
                name: "ix_bill_items_operation_id",
                table: "BillItems");

            migrationBuilder.DropIndex(
                name: "ix_bill_items_prescription_id",
                table: "BillItems");

            migrationBuilder.DropIndex(
                name: "IX_BillItems_BedTransferId",
                table: "BillItems");

            migrationBuilder.DropCheckConstraint(
                name: "ck_bill_items_date_order",
                table: "BillItems");

            migrationBuilder.DropColumn(
                name: "AdmissionId",
                table: "Operations");

            migrationBuilder.DropColumn(
                name: "EndTime",
                table: "Operations");

            migrationBuilder.DropColumn(
                name: "OperatingTheatreId",
                table: "Operations");

            migrationBuilder.DropColumn(
                name: "ProcedureFee",
                table: "Operations");

            migrationBuilder.DropColumn(
                name: "ReservedRecoveryBedId",
                table: "Operations");

            migrationBuilder.DropColumn(
                name: "BedTransferId",
                table: "BillItems");

            migrationBuilder.DropColumn(
                name: "BilledFromDate",
                table: "BillItems");

            migrationBuilder.DropColumn(
                name: "BilledToDate",
                table: "BillItems");

            migrationBuilder.DropColumn(
                name: "OperationId",
                table: "BillItems");

            migrationBuilder.DropColumn(
                name: "PrescriptionId",
                table: "BillItems");
        }
    }
}
