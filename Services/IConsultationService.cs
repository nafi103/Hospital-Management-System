using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using HospitalManagementSystem.Models.ViewModels;

namespace HospitalManagementSystem.Services
{
    public record ConsultationResult(
        bool Succeeded,
        string? PatientName = null,
        string? ErrorMessage = null,
        string? InfoMessage = null,
        bool IsNotFound = false,
        bool IsForbidden = false,
        bool RedirectToIndex = false);

    public interface IConsultationService
    {
        Task<List<ActiveMedicationInfo>> GetActiveMedicationsAsync(int patientId, CancellationToken ct = default);
        Task<List<SafetyWarning>> ComputeSafetyWarningsAsync(int patientId, List<SafetyCheckItem> items, CancellationToken ct = default);
        Task<ConsultationResult> CompleteConsultationAsync(int doctorId, ClinicalCockpitSubmitModel model, CancellationToken ct = default);
    }
}
