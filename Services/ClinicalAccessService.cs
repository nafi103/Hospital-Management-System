using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using HospitalManagementSystem.Models;

namespace HospitalManagementSystem.Services
{
    public class ClinicalAccessService : IClinicalAccessService
    {
        private readonly ApplicationDbContext _context;

        public ClinicalAccessService(ApplicationDbContext context)
        {
            _context = context;
        }

        public int? GetEffectiveDoctorId(ClaimsPrincipal user)
        {
            if (user.IsInRole("Doctor"))
            {
                var claim = user.FindFirst("UserId")?.Value;
                return int.TryParse(claim, out int docId) && docId > 0 ? docId : null;
            }

            if (user.IsInRole("Assistant"))
            {
                var claim = user.FindFirst("AssignedDoctorId")?.Value;
                return int.TryParse(claim, out int docId) && docId > 0 ? docId : null;
            }

            return null;
        }

        public async Task<bool> CanAccessPatientAsync(ClaimsPrincipal user, int patientId, CancellationToken ct = default)
        {
            if (user.IsInRole("Admin"))
            {
                return true;
            }

            if (user.IsInRole("Doctor") || user.IsInRole("Assistant"))
            {
                var effectiveDoctorId = GetEffectiveDoctorId(user);
                if (!effectiveDoctorId.HasValue)
                {
                    return false;
                }

                var docId = effectiveDoctorId.Value;
                return await _context.Appointments.AnyAsync(a => a.PatientId == patientId && a.DoctorId == docId, ct)
                    || await _context.Admissions.AnyAsync(a => a.PatientId == patientId && a.AdmittingDoctorId == docId, ct)
                    || await _context.MedicalRecords.AnyAsync(m => m.PatientId == patientId && m.DoctorId == docId, ct)
                    || await _context.Prescriptions.AnyAsync(p => p.PatientId == patientId && p.DoctorId == docId, ct);
            }

            return false;
        }

        public async Task<bool> CanAccessMedicalRecordAsync(ClaimsPrincipal user, MedicalRecord record, CancellationToken ct = default)
        {
            if (user.IsInRole("Admin"))
            {
                return true;
            }

            if (user.IsInRole("Doctor") || user.IsInRole("Assistant"))
            {
                var effectiveDoctorId = GetEffectiveDoctorId(user);
                if (!effectiveDoctorId.HasValue)
                {
                    return false;
                }

                if (record.DoctorId == effectiveDoctorId.Value)
                {
                    return true;
                }

                return await CanAccessPatientAsync(user, record.PatientId, ct);
            }

            return false;
        }

        public IQueryable<Patient> ScopePatientsForUser(IQueryable<Patient> query, ClaimsPrincipal user)
        {
            if (user.IsInRole("Admin") || user.IsInRole("Receptionist"))
            {
                return query;
            }

            if (user.IsInRole("Doctor") || user.IsInRole("Assistant"))
            {
                var effectiveDoctorId = GetEffectiveDoctorId(user);
                if (!effectiveDoctorId.HasValue)
                {
                    return query.Where(_ => false);
                }

                var docId = effectiveDoctorId.Value;
                return query.Where(p =>
                    _context.Appointments.Any(a => a.PatientId == p.Id && a.DoctorId == docId)
                    || _context.Admissions.Any(a => a.PatientId == p.Id && a.AdmittingDoctorId == docId)
                    || _context.MedicalRecords.Any(m => m.PatientId == p.Id && m.DoctorId == docId)
                    || _context.Prescriptions.Any(pr => pr.PatientId == p.Id && pr.DoctorId == docId));
            }

            return query.Where(_ => false);
        }
    }
}
