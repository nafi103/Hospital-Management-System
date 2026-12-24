using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Hospital_Management_System.Migrations
{
    /// <inheritdoc />
    public partial class AddDatabaseCheckConstraints : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddCheckConstraint(
                name: "ck_users_no_self_assigned_doctor",
                table: "Users",
                sql: "\"AssignedDoctorId\" IS NULL OR \"AssignedDoctorId\" <> \"Id\"");

            migrationBuilder.AddCheckConstraint(
                name: "ck_prescription_items_price_nonneg",
                table: "PrescriptionItems",
                sql: "\"UnitPrice\" >= 0");

            migrationBuilder.AddCheckConstraint(
                name: "ck_prescription_items_qty_pos",
                table: "PrescriptionItems",
                sql: "\"Quantity\" > 0");

            migrationBuilder.AddCheckConstraint(
                name: "ck_payment_transactions_amount_pos",
                table: "PaymentTransactions",
                sql: "\"Amount\" > 0");

            migrationBuilder.AddCheckConstraint(
                name: "ck_patients_no_self_guardian",
                table: "Patients",
                sql: "\"GuardianPatientId\" IS NULL OR \"GuardianPatientId\" <> \"Id\"");

            migrationBuilder.AddCheckConstraint(
                name: "ck_medicines_price_nonneg",
                table: "Medicines",
                sql: "\"UnitPrice\" >= 0");

            migrationBuilder.AddCheckConstraint(
                name: "ck_medicines_stock_nonneg",
                table: "Medicines",
                sql: "\"StockQuantity\" >= 0");

            migrationBuilder.AddCheckConstraint(
                name: "ck_medicine_batches_qty_bound",
                table: "MedicineBatches",
                sql: "\"QuantityRemaining\" <= \"InitialQuantity\"");

            migrationBuilder.AddCheckConstraint(
                name: "ck_medicine_batches_qty_nonneg",
                table: "MedicineBatches",
                sql: "\"QuantityRemaining\" >= 0 AND \"InitialQuantity\" >= 0");

            migrationBuilder.AddCheckConstraint(
                name: "ck_bills_amounts_nonneg",
                table: "Bills",
                sql: "\"SubtotalAmount\" >= 0 AND \"DiscountAmount\" >= 0 AND \"NetTotal\" >= 0 AND \"PaidAmount\" >= 0");

            migrationBuilder.AddCheckConstraint(
                name: "ck_bills_discount_lte_subtotal",
                table: "Bills",
                sql: "\"DiscountAmount\" <= \"SubtotalAmount\"");

            migrationBuilder.AddCheckConstraint(
                name: "ck_bill_items_amount_pos",
                table: "BillItems",
                sql: "\"Amount\" > 0");

            migrationBuilder.AddCheckConstraint(
                name: "ck_bed_transfers_date_order",
                table: "BedTransfers",
                sql: "\"EndDate\" IS NULL OR \"EndDate\" >= \"StartDate\"");

            migrationBuilder.AddCheckConstraint(
                name: "ck_appointments_time_order",
                table: "Appointments",
                sql: "\"EndTime\" > \"AppointmentDatetime\"");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "ck_users_no_self_assigned_doctor",
                table: "Users");

            migrationBuilder.DropCheckConstraint(
                name: "ck_prescription_items_price_nonneg",
                table: "PrescriptionItems");

            migrationBuilder.DropCheckConstraint(
                name: "ck_prescription_items_qty_pos",
                table: "PrescriptionItems");

            migrationBuilder.DropCheckConstraint(
                name: "ck_payment_transactions_amount_pos",
                table: "PaymentTransactions");

            migrationBuilder.DropCheckConstraint(
                name: "ck_patients_no_self_guardian",
                table: "Patients");

            migrationBuilder.DropCheckConstraint(
                name: "ck_medicines_price_nonneg",
                table: "Medicines");

            migrationBuilder.DropCheckConstraint(
                name: "ck_medicines_stock_nonneg",
                table: "Medicines");

            migrationBuilder.DropCheckConstraint(
                name: "ck_medicine_batches_qty_bound",
                table: "MedicineBatches");

            migrationBuilder.DropCheckConstraint(
                name: "ck_medicine_batches_qty_nonneg",
                table: "MedicineBatches");

            migrationBuilder.DropCheckConstraint(
                name: "ck_bills_amounts_nonneg",
                table: "Bills");

            migrationBuilder.DropCheckConstraint(
                name: "ck_bills_discount_lte_subtotal",
                table: "Bills");

            migrationBuilder.DropCheckConstraint(
                name: "ck_bill_items_amount_pos",
                table: "BillItems");

            migrationBuilder.DropCheckConstraint(
                name: "ck_bed_transfers_date_order",
                table: "BedTransfers");

            migrationBuilder.DropCheckConstraint(
                name: "ck_appointments_time_order",
                table: "Appointments");
        }
    }
}
