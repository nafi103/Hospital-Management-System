using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using HospitalManagementSystem.Models;
using HospitalManagementSystem.Services;

namespace HospitalManagementSystem.Controllers
{
    [Authorize(Roles = "Doctor,Admin,Assistant")]
    public class PatientAllergiesController : Controller
    {
        private readonly ApplicationDbContext _context;
        private readonly IClinicalAccessService _accessService;

        public PatientAllergiesController(ApplicationDbContext context, IClinicalAccessService accessService)
        {
            _context = context;
            _accessService = accessService;
        }

        // POST: PatientAllergies/Create
        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> Create(int patientId, string substance, string? reactionType, AllergySeverity severity, string? allergenGenericName)
        {
            var patient = await _context.Patients.FindAsync(patientId);
            if (patient == null) return NotFound();

            if (!await _accessService.CanAccessPatientAsync(User, patientId))
            {
                return Forbid();
            }

            if (string.IsNullOrWhiteSpace(substance))
            {
                TempData["ErrorMessage"] = "Substance is required to record an allergy.";
                return RedirectToAction("Details", "Patients", new { id = patientId });
            }

            var userIdClaim = User.Claims.FirstOrDefault(c => c.Type == "UserId")?.Value;
            if (userIdClaim == null || !int.TryParse(userIdClaim, out int recordedById))
            {
                return Forbid();
            }

            var resolvedGeneric = string.IsNullOrWhiteSpace(allergenGenericName) ? null : allergenGenericName.Trim();
            if (string.IsNullOrEmpty(resolvedGeneric))
            {
                var trimmedSubstance = substance.Trim();
                var matchedMedicine = await _context.Medicines
                    .AsNoTracking()
                    .Where(m => !string.IsNullOrEmpty(m.GenericName) && (
                        EF.Functions.ILike(m.GenericName, trimmedSubstance) ||
                        EF.Functions.ILike(m.Name, $"%{trimmedSubstance}%") ||
                        EF.Functions.ILike(trimmedSubstance, $"%{m.GenericName}%")))
                    .FirstOrDefaultAsync();

                if (matchedMedicine != null && !string.IsNullOrWhiteSpace(matchedMedicine.GenericName))
                {
                    resolvedGeneric = matchedMedicine.GenericName;
                }
            }

            var allergy = new PatientAllergy
            {
                PatientId = patientId,
                Substance = substance.Trim(),
                AllergenGenericName = resolvedGeneric,
                ReactionType = string.IsNullOrWhiteSpace(reactionType) ? null : reactionType.Trim(),
                Severity = severity,
                RecordedById = recordedById,
                CreatedAt = DateTime.UtcNow
            };

            _context.PatientAllergies.Add(allergy);

            try
            {
                await _context.SaveChangesAsync();
            }
            catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
            {
                TempData["ErrorMessage"] = $"{allergy.Substance} is already recorded as an allergy for this patient.";
                return RedirectToAction("Details", "Patients", new { id = patientId });
            }

            TempData["SuccessMessage"] = $"Allergy to {allergy.Substance} recorded.";
            return RedirectToAction("Details", "Patients", new { id = patientId });
        }

        // POST: PatientAllergies/Delete/5
        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> Delete(int id)
        {
            var allergy = await _context.PatientAllergies.FindAsync(id);
            if (allergy == null) return NotFound();

            if (!await _accessService.CanAccessPatientAsync(User, allergy.PatientId))
            {
                return Forbid();
            }

            int patientId = allergy.PatientId;
            _context.PatientAllergies.Remove(allergy);
            await _context.SaveChangesAsync();

            TempData["SuccessMessage"] = "Allergy record removed.";
            return RedirectToAction("Details", "Patients", new { id = patientId });
        }
    }
}
