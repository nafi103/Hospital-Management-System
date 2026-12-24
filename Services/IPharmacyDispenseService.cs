using System;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using HospitalManagementSystem.Models;

namespace HospitalManagementSystem.Services
{
    public record PharmacyResult<T>(
        bool Succeeded,
        T? Value = default,
        string? ErrorMessage = null,
        bool IsNotFound = false,
        bool IsForbidden = false,
        bool IsConcurrencyConflict = false)
    {
        public static PharmacyResult<T> Ok(T value) => new(true, value);
        public static PharmacyResult<T> Fail(string error) => new(false, default, error);
        public static PharmacyResult<T> NotFound(string error = "Record not found.") => new(false, default, error, IsNotFound: true);
        public static PharmacyResult<T> Forbidden(string error = "You are not authorized to perform this action.") => new(false, default, error, IsForbidden: true);
        public static PharmacyResult<T> ConcurrencyConflict(string error) => new(false, default, error, IsConcurrencyConflict: true);
    }

    public interface IPharmacyDispenseService
    {
        Task<PharmacyResult<Prescription>> DispenseAsync(
            int prescriptionId,
            int? pharmacistUserId,
            CancellationToken ct = default);

        Task<PharmacyResult<Prescription>> CancelAsync(
            int prescriptionId,
            ClaimsPrincipal user,
            string? reason,
            CancellationToken ct = default);

        Task<PharmacyResult<Prescription>> DiscontinueAsync(
            int prescriptionId,
            ClaimsPrincipal user,
            string? reason,
            CancellationToken ct = default);

        Task<PharmacyResult<MedicineBatch>> ReceiveBatchAsync(
            int medicineId,
            string batchNumber,
            DateTime expiryDate,
            int quantity,
            CancellationToken ct = default);

        Task<PharmacyResult<MedicineBatch>> AdjustBatchAsync(
            int batchId,
            int newQuantityRemaining,
            string reason,
            CancellationToken ct = default);
    }
}
