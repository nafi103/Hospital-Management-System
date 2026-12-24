using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using HospitalManagementSystem.Models;

namespace HospitalManagementSystem.Services
{
    public interface IClinicalAccessService
    {
        int? GetEffectiveDoctorId(ClaimsPrincipal user);
        Task<bool> CanAccessPatientAsync(ClaimsPrincipal user, int patientId, CancellationToken ct = default);
        Task<bool> CanAccessMedicalRecordAsync(ClaimsPrincipal user, MedicalRecord record, CancellationToken ct = default);
        IQueryable<Patient> ScopePatientsForUser(IQueryable<Patient> query, ClaimsPrincipal user);
    }
}
