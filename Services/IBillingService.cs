using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using HospitalManagementSystem.Models;

namespace HospitalManagementSystem.Services
{
    public record BillingResult<T>(bool Succeeded, T? Value = default, string? ErrorMessage = null, bool IsConcurrencyConflict = false, bool IsNotFound = false)
    {
        public static BillingResult<T> Ok(T value) => new(true, value);
        public static BillingResult<T> Fail(string error) => new(false, default, error);
        public static BillingResult<T> NotFound(string error = "Record not found.") => new(false, default, error, IsNotFound: true);
        public static BillingResult<T> ConcurrencyConflict(string error) => new(false, default, error, IsConcurrencyConflict: true);
    }

    public record BillItemInput(
        DepartmentType Department,
        string? Description,
        decimal Amount,
        int? PrescriptionId = null,
        int? OperationId = null,
        int? BedTransferId = null,
        DateTime? BilledFromDate = null,
        DateTime? BilledToDate = null);

    public record CabinRentLine(
        int BedTransferId,
        string BedNumber,
        BedCategory Category,
        int Days,
        decimal DailyRate,
        decimal Amount,
        DateTime FromDateUtc,
        DateTime ToDateUtc);

    public record CabinRentCalculation(
        int TotalDays,
        decimal TotalAccrued,
        decimal TotalAlreadyBilled,
        decimal TotalUnbilled,
        List<CabinRentLine> Lines);

    public interface IBillingService
    {
        Task<CabinRentCalculation> CalculateAdmissionCabinRentAsync(
            Admission admission,
            DateTime? asOfUtc = null,
            CancellationToken ct = default);

        Task<Bill?> BuildAdmissionDraftBillAsync(int admissionId, CancellationToken ct = default);

        Task<Bill?> BuildAppointmentConsultationDraftAsync(int appointmentId, CancellationToken ct = default);

        Task<BillingResult<Bill>> CreateBillAsync(
            int patientId,
            int? admissionId,
            decimal discountAmount,
            IReadOnlyList<BillItemInput> items,
            int? createdByUserId,
            bool isAdmin,
            CancellationToken ct = default);

        Task<BillingResult<PaymentTransaction>> RecordPaymentAsync(
            int billId,
            decimal amount,
            string paymentMethod,
            int? processedByUserId,
            string? notes = null,
            string? externalTransactionId = null,
            CancellationToken ct = default);

        Task<BillingResult<PaymentTransaction>> IssueRefundOrReversalAsync(
            int billId,
            int referenceTransactionId,
            PaymentTransactionType type,
            decimal amount,
            string reason,
            int adminUserId,
            CancellationToken ct = default);
    }
}
