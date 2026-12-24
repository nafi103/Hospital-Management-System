using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Hospital_Management_System.Migrations
{
    /// <inheritdoc />
    public partial class AddPaymentTransactionRefundSupport : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "ReferenceTransactionId",
                table: "PaymentTransactions",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "TransactionType",
                table: "PaymentTransactions",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.CreateIndex(
                name: "IX_PaymentTransactions_ReferenceTransactionId",
                table: "PaymentTransactions",
                column: "ReferenceTransactionId");

            migrationBuilder.AddCheckConstraint(
                name: "ck_payment_transactions_no_self_ref",
                table: "PaymentTransactions",
                sql: "\"ReferenceTransactionId\" IS NULL OR \"ReferenceTransactionId\" <> \"Id\"");

            migrationBuilder.AddCheckConstraint(
                name: "ck_payment_transactions_payment_no_ref",
                table: "PaymentTransactions",
                sql: "\"TransactionType\" <> 0 OR \"ReferenceTransactionId\" IS NULL");

            migrationBuilder.AddCheckConstraint(
                name: "ck_payment_transactions_refund_has_ref",
                table: "PaymentTransactions",
                sql: "\"TransactionType\" = 0 OR \"ReferenceTransactionId\" IS NOT NULL");

            migrationBuilder.AddForeignKey(
                name: "FK_PaymentTransactions_PaymentTransactions_ReferenceTransactio~",
                table: "PaymentTransactions",
                column: "ReferenceTransactionId",
                principalTable: "PaymentTransactions",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_PaymentTransactions_PaymentTransactions_ReferenceTransactio~",
                table: "PaymentTransactions");

            migrationBuilder.DropIndex(
                name: "IX_PaymentTransactions_ReferenceTransactionId",
                table: "PaymentTransactions");

            migrationBuilder.DropCheckConstraint(
                name: "ck_payment_transactions_no_self_ref",
                table: "PaymentTransactions");

            migrationBuilder.DropCheckConstraint(
                name: "ck_payment_transactions_payment_no_ref",
                table: "PaymentTransactions");

            migrationBuilder.DropCheckConstraint(
                name: "ck_payment_transactions_refund_has_ref",
                table: "PaymentTransactions");

            migrationBuilder.DropColumn(
                name: "ReferenceTransactionId",
                table: "PaymentTransactions");

            migrationBuilder.DropColumn(
                name: "TransactionType",
                table: "PaymentTransactions");
        }
    }
}
