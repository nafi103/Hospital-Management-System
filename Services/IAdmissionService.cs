using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using HospitalManagementSystem.Models;

namespace HospitalManagementSystem.Services
{
    public record AdmissionResult<T>(
        bool Succeeded,
        T? Value = default,
        string? ErrorMessage = null,
        bool IsNotFound = false,
        string? InfoMessage = null)
    {
        public static AdmissionResult<T> Ok(T value, string? infoMessage = null) => new(true, value, InfoMessage: infoMessage);
        public static AdmissionResult<T> Fail(string error) => new(false, default, error);
        public static AdmissionResult<T> NotFound(string error = "Admission not found.") => new(false, default, error, IsNotFound: true);
    }

    public record AvailableBedOption(int Id, BedCategory Category, string BedNumber, decimal DailyRate, string DisplayName);

    public record DischargeFinancialSummary(
        int UnbilledPrescriptionsCount,
        decimal UnbilledPharmacyTotal,
        int TotalStayDays,
        decimal AccruedCabinRent,
        decimal UnbilledCabinRent,
        int OutstandingBillsCount,
        decimal OutstandingBalance,
        bool HasPendingFinancials);

    public interface IAdmissionService
    {
        Task<List<AvailableBedOption>> GetAvailableBedsAsync(int? includeBedId = null, CancellationToken ct = default);

        Task<AdmissionResult<Admission>> AdmitPatientAsync(
            int patientId,
            int admittingDoctorId,
            DateTime admissionDateInput,
            int? bedId,
            CancellationToken ct = default);

        Task<AdmissionResult<Admission>> UpdateAdmissionAsync(
            int admissionId,
            int admittingDoctorId,
            DateTime admissionDateInput,
            CancellationToken ct = default);

        Task<AdmissionResult<Admission>> TransferBedAsync(
            int admissionId,
            int targetBedId,
            CancellationToken ct = default);

        Task<AdmissionResult<Admission>> DischargePatientAsync(
            int admissionId,
            CancellationToken ct = default);

        Task<DischargeFinancialSummary> GetDischargeFinancialSummaryAsync(
            Admission admission,
            CancellationToken ct = default);
    }
}
