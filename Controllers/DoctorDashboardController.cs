using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Caching.Memory;
using System.Collections.Generic;
using System.Text.Json;
using HospitalManagementSystem.Models;
using HospitalManagementSystem.Models.ViewModels;
using HospitalManagementSystem.Services;
using HospitalManagementSystem.Hubs;

namespace HospitalManagementSystem.Controllers
{
    [Authorize(Roles = "Doctor")]
    public class DoctorDashboardController : Controller
    {
        private readonly ApplicationDbContext _context;
        private readonly IHubContext<NotificationHub> _hubContext;
        private readonly IConsultationService _consultationService;
        private readonly IAcuityQueueService? _acuityService;
        private readonly IMemoryCache? _cache;

        public DoctorDashboardController(
            ApplicationDbContext context,
            IHubContext<NotificationHub> hubContext,
            IConsultationService consultationService,
            IAcuityQueueService? acuityService = null,
            IMemoryCache? cache = null)
        {
            _context = context;
            _hubContext = hubContext;
            _consultationService = consultationService;
            _acuityService = acuityService;
            _cache = cache;
        }

        // GET: DoctorDashboard
        public async Task<IActionResult> Index()
        {
            var userIdClaim = User.FindFirst("UserId")?.Value;
            int.TryParse(userIdClaim, out int doctorId);

            // Fetch appointments that are currently InConsultation, scoped to this doctor
            // Filter to visits from the last 24 hours to prevent stale/abandoned consultations from lingering indefinitely
            var cutoff = DateTime.UtcNow.AddHours(-24);
            var activeConsultations = await _context.Appointments
                .Include(a => a.Patient)
                .Include(a => a.Doctor)
                .Where(a => a.Status == AppointmentStatus.InConsultation && a.DoctorId == doctorId && a.UpdatedAt >= cutoff)
                .OrderBy(a => a.UpdatedAt) // Oldest sent in first
                .ToListAsync();

            // The latest CaseSummary draft per patient
            var patientIds = activeConsultations.Select(a => a.PatientId).ToList();
            var latestSuggestionByPatient = (await _context.AiSuggestions
                    .Include(s => s.ReviewedBy)
                    .Where(s => patientIds.Contains(s.PatientId) && s.SuggestionType == AiSuggestionType.CaseSummary)
                    .OrderByDescending(s => s.CreatedAt)
                    .ToListAsync())
                .GroupBy(s => s.PatientId)
                .ToDictionary(g => g.Key, g => g.First());

            ViewBag.LatestAiSuggestionByPatient = latestSuggestionByPatient;

            // Pre-fetch allergies so the dashboard cards immediately alert for severe anaphylactic reactions
            var allergiesByPatient = (await _context.PatientAllergies
                    .Where(al => patientIds.Contains(al.PatientId))
                    .ToListAsync())
                .GroupBy(al => al.PatientId)
                .ToDictionary(g => g.Key, g => g.ToList());
            ViewBag.AllergiesByPatient = allergiesByPatient;

            // The vitals tied to this specific visit (by AppointmentId)
            var appointmentIds = activeConsultations.Select(a => a.Id).ToList();
            ViewBag.VitalsByAppointment = (await _context.PatientVitals
                    .Where(v => v.AppointmentId.HasValue && appointmentIds.Contains(v.AppointmentId.Value))
                    .OrderByDescending(v => v.CreatedAt)
                    .ToListAsync())
                .GroupBy(v => v.AppointmentId!.Value)
                .ToDictionary(g => g.Key, g => g.First());

            return View(activeConsultations);
        }

        // POST: DoctorDashboard/MarkCompleted/5
        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> MarkCompleted(int id)
        {
            var userIdClaim = User.FindFirst("UserId")?.Value;
            if (!int.TryParse(userIdClaim, out int currentDoctorId))
            {
                return Forbid();
            }

            var appointment = await _context.Appointments
                .Include(a => a.Patient)
                .FirstOrDefaultAsync(a => a.Id == id);

            if (appointment != null && appointment.Status == AppointmentStatus.InConsultation)
            {
                if (appointment.DoctorId != currentDoctorId)
                {
                    return Forbid();
                }

                try
                {
                    appointment.Status = AppointmentStatus.Completed;
                    appointment.UpdatedAt = DateTime.UtcNow;
                    _context.Update(appointment);
                    await _context.SaveChangesAsync();

                    // Distinct typed event for consultation completion
                    await _hubContext.Clients.Group($"Doctor_{appointment.DoctorId}")
                        .SendAsync("ConsultationCompleted", new
                        {
                            appointmentId = appointment.Id,
                            patientName = appointment.Patient?.FullName ?? "Unknown Patient"
                        });

                    TempData["SuccessMessage"] = "Consultation marked as completed.";
                }
                catch (DbUpdateConcurrencyException)
                {
                    // Concurrency race (e.g. double-click): already completed
                    TempData["InfoMessage"] = "Consultation was already completed.";
                }
            }
            return RedirectToAction(nameof(Index));
        }

        // POST: DoctorDashboard/ReturnToWaitingRoom/5
        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> ReturnToWaitingRoom(int id)
        {
            var userIdClaim = User.FindFirst("UserId")?.Value;
            if (!int.TryParse(userIdClaim, out int currentDoctorId))
            {
                return Forbid();
            }

            var appointment = await _context.Appointments
                .Include(a => a.Patient)
                .FirstOrDefaultAsync(a => a.Id == id);

            if (appointment != null && appointment.Status == AppointmentStatus.InConsultation)
            {
                if (appointment.DoctorId != currentDoctorId)
                {
                    return Forbid();
                }

                try
                {
                    appointment.Status = AppointmentStatus.Scheduled;
                    appointment.UpdatedAt = DateTime.UtcNow;
                    _context.Update(appointment);
                    await _context.SaveChangesAsync();

                    // Distinct typed event so assistant's queue updates the row back to Scheduled instead of deleting it
                    await _hubContext.Clients.Group($"Doctor_{appointment.DoctorId}")
                        .SendAsync("PatientReturnedToQueue", new
                        {
                            appointmentId = appointment.Id,
                            patientName = appointment.Patient?.FullName ?? "Unknown"
                        });

                    TempData["SuccessMessage"] = "Patient returned to waiting room queue.";
                }
                catch (DbUpdateConcurrencyException)
                {
                    TempData["ErrorMessage"] = "Could not update appointment status due to a concurrent modification.";
                }
            }
            return RedirectToAction(nameof(Index));
        }

        // POST: DoctorDashboard/CancelConsultation/5
        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> CancelConsultation(int id, string? reason)
        {
            var userIdClaim = User.FindFirst("UserId")?.Value;
            if (!int.TryParse(userIdClaim, out int currentDoctorId))
            {
                return Forbid();
            }

            var appointment = await _context.Appointments
                .Include(a => a.Patient)
                .FirstOrDefaultAsync(a => a.Id == id);

            if (appointment != null && appointment.Status == AppointmentStatus.InConsultation)
            {
                if (appointment.DoctorId != currentDoctorId)
                {
                    return Forbid();
                }

                try
                {
                    appointment.Status = AppointmentStatus.Cancelled;
                    appointment.UpdatedAt = DateTime.UtcNow;
                    if (!string.IsNullOrWhiteSpace(reason))
                    {
                        appointment.ReasonForVisit = string.IsNullOrWhiteSpace(appointment.ReasonForVisit)
                            ? $"Cancelled: {reason}"
                            : $"{appointment.ReasonForVisit} [Cancelled: {reason}]";
                    }
                    _context.Update(appointment);
                    await _context.SaveChangesAsync();

                    // Distinct typed event for cancelled / walkout consultation
                    await _hubContext.Clients.Group($"Doctor_{appointment.DoctorId}")
                        .SendAsync("ConsultationCancelled", new
                        {
                            appointmentId = appointment.Id,
                            patientName = appointment.Patient?.FullName ?? "Unknown",
                            reason = reason
                        });

                    TempData["SuccessMessage"] = "Consultation cancelled (patient walkout / no-show).";
                }
                catch (DbUpdateConcurrencyException)
                {
                    TempData["ErrorMessage"] = "Could not cancel appointment due to a concurrent modification.";
                }
            }
            return RedirectToAction(nameof(Index));
        }

        // GET: DoctorDashboard/Cockpit/5
        public async Task<IActionResult> Cockpit(int id)
        {
            var userIdClaim = User.FindFirst("UserId")?.Value;
            if (!int.TryParse(userIdClaim, out int doctorId)) return Forbid();

            var appointment = await _context.Appointments
                .Include(a => a.Patient)
                    .ThenInclude(p => p.GuardianPatient)
                .Include(a => a.Doctor)
                .FirstOrDefaultAsync(a => a.Id == id);

            if (appointment == null) return NotFound();

            if (appointment.DoctorId != doctorId)
            {
                return Forbid();
            }

            if (appointment.Status != AppointmentStatus.InConsultation)
            {
                TempData["ErrorMessage"] = $"This appointment is not currently in consultation (Status: {appointment.Status}).";
                return RedirectToAction(nameof(Index));
            }

            var patient = appointment.Patient;
            if (patient == null) return NotFound();

            // Load allergies
            var allergies = await _context.PatientAllergies
                .Where(a => a.PatientId == patient.Id)
                .OrderByDescending(a => a.Severity)
                .ToListAsync();

            // Load latest vitals for this visit (or fallback to latest patient vitals)
            var vitals = await _context.PatientVitals
                .Where(v => v.AppointmentId == appointment.Id)
                .OrderByDescending(v => v.CreatedAt)
                .FirstOrDefaultAsync();

            if (vitals == null)
            {
                vitals = await _context.PatientVitals
                    .Where(v => v.PatientId == patient.Id)
                    .OrderByDescending(v => v.CreatedAt)
                    .FirstOrDefaultAsync();
            }

            // Calculate NEWS2 and Longitudinal Delta-NEWS2
            News2Calculator.Result? news2 = null;
            var longitudinalVitals = await _context.PatientVitals
                .Where(v => v.PatientId == patient.Id)
                .OrderByDescending(v => v.CreatedAt)
                .Take(8)
                .ToListAsync();

            DeltaNews2Result? deltaNews2 = null;
            if (vitals != null)
            {
                news2 = News2Calculator.TryCalculate(
                    patient.IsPediatric,
                    vitals.RespiratoryRate,
                    vitals.Spo2,
                    vitals.OnSupplementalOxygen,
                    vitals.Temperature,
                    vitals.SystolicBp,
                    vitals.HeartRate,
                    vitals.Consciousness
                );

                if (!patient.IsPediatric && _acuityService != null)
                {
                    deltaNews2 = _acuityService.ComputeDeltaNews2(vitals, longitudinalVitals);
                }
            }

            ViewBag.DeltaNews2 = deltaNews2;
            ViewBag.LongitudinalVitals = longitudinalVitals;

            // Load past medical records for timeline track in left column
            var pastRecords = await _context.MedicalRecords
                .Include(r => r.Doctor)
                .Where(r => r.PatientId == patient.Id && r.AppointmentId != appointment.Id)
                .OrderByDescending(r => r.CreatedAt)
                .Take(6)
                .ToListAsync();
            ViewBag.PastMedicalRecords = pastRecords;

            // Load active medications via shared IConsultationService
            var activeMeds = await _consultationService.GetActiveMedicationsAsync(patient.Id);

            // Load latest AI Case Summary
            var latestAi = await _context.AiSuggestions
                .Include(s => s.ReviewedBy)
                .Where(s => s.PatientId == patient.Id && s.SuggestionType == AiSuggestionType.CaseSummary)
                .OrderByDescending(s => s.CreatedAt)
                .FirstOrDefaultAsync();

            // Load formulary medicines (stock quantities are pharmacist-only and omitted from doctor view)
            var medicines = await _context.Medicines
                .AsNoTracking()
                .Select(m => new CockpitMedicineDto
                {
                    Id = m.Id,
                    Name = m.Name,
                    GenericName = m.GenericName ?? "",
                    DisplayName = m.Name + " (" + (m.GenericName ?? "") + ") - ৳" + m.UnitPrice.ToString("0.00"),
                    UnitPrice = m.UnitPrice,
                    Strength = m.Strength ?? ""
                })
                .ToListAsync();

            // Check if existing MedicalRecord exists
            var existingRecord = await _context.MedicalRecords
                .FirstOrDefaultAsync(r => r.AppointmentId == appointment.Id);

            // Check if existing Prescription exists
            var existingPrescription = await _context.Prescriptions
                .Include(p => p.PrescriptionItems)
                .FirstOrDefaultAsync(p => p.AppointmentId == appointment.Id && p.Status == PrescriptionStatus.PendingPharmacy);

            var viewModel = new ClinicalCockpitViewModel
            {
                Appointment = appointment,
                Patient = patient,
                AgeDisplay = ComputeAgeDisplay(patient.DateOfBirth, patient.IsChild),
                Allergies = allergies,
                LatestVitals = vitals,
                News2Result = news2,
                ActiveMedications = activeMeds,
                LatestAiCaseSummary = latestAi,
                FormularyMedicines = medicines,
                ExistingMedicalRecordId = existingRecord?.Id,
                ChiefComplaint = existingRecord?.ChiefComplaint ?? appointment.ReasonForVisit,
                Diagnosis = existingRecord?.Diagnosis ?? existingPrescription?.Diagnosis,
                Treatment = existingRecord?.Treatment ?? existingPrescription?.Notes,
                ExistingPrescriptionId = existingPrescription?.Id,
                ExistingPrescriptionItems = existingPrescription?.PrescriptionItems ?? new()
            };

            return View("Cockpit", viewModel);
        }

        // POST: DoctorDashboard/CompleteConsultation
        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> CompleteConsultation(ClinicalCockpitSubmitModel model)
        {
            var userIdClaim = User.FindFirst("UserId")?.Value;
            if (!int.TryParse(userIdClaim, out int doctorId)) return Forbid();

            // Defensive model binding verification: prevent silent loss of prescribed medications
            if (model.PrescriptionItems == null || model.PrescriptionItems.Count == 0)
            {
                var hasRawMedicineInputs = Request.HasFormContentType && Request.Form.Keys.Any(k =>
                    k.StartsWith("PrescriptionItems[") && k.EndsWith(".MedicineId") && !string.IsNullOrWhiteSpace(Request.Form[k]));

                if (hasRawMedicineInputs)
                {
                    TempData["ErrorMessage"] = "A technical error occurred while binding prescription items. Please re-check prescribed items and submit again.";
                    return RedirectToAction(nameof(Cockpit), new { id = model.AppointmentId });
                }
            }

            var result = await _consultationService.CompleteConsultationAsync(doctorId, model);
            if (result.IsNotFound) return NotFound();
            if (result.IsForbidden) return Forbid();

            if (result.Succeeded)
            {
                TempData["SuccessMessage"] = $"Consultation for {result.PatientName} completed successfully.";
                return RedirectToAction(nameof(Index));
            }

            if (!string.IsNullOrEmpty(result.InfoMessage))
            {
                TempData["InfoMessage"] = result.InfoMessage;
            }
            else
            {
                TempData["ErrorMessage"] = result.ErrorMessage ?? "An error occurred while saving the consultation encounter.";
            }

            return result.RedirectToIndex
                ? RedirectToAction(nameof(Index))
                : RedirectToAction(nameof(Cockpit), new { id = model.AppointmentId });
        }

        private static string ComputeAgeDisplay(DateTime dob, bool isChild)
        {
            var today = DateTime.UtcNow.Date;
            var totalMonths = ((today.Year - dob.Year) * 12) + today.Month - dob.Month;
            if (today.Day < dob.Day) totalMonths--;

            if (totalMonths < 0) return "0 mos";

            int years = totalMonths / 12;
            int months = totalMonths % 12;

            if (isChild)
            {
                if (years == 0) return $"{months} mos";
                return months > 0 ? $"{years} yrs {months} mos" : $"{years} yrs";
            }

            return $"{years} yrs";
        }

        // GET: DoctorDashboard/MyAssistant
        public async Task<IActionResult> MyAssistant()
        {
            var doctorIdClaim = User.Claims.FirstOrDefault(c => c.Type == "UserId")?.Value;
            if (int.TryParse(doctorIdClaim, out int docId))
            {
                var assistants = await _context.Users
                    .Where(u => u.AssignedDoctorId == docId && u.Role.RoleName == "Assistant")
                    .ToListAsync();
                
                return View(assistants);
            }
            return RedirectToAction(nameof(Index));
        }

        // POST: DoctorDashboard/CreateAssistant
        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> CreateAssistant(string username, string password, string fullName)
        {
            var doctorIdClaim = User.Claims.FirstOrDefault(c => c.Type == "UserId")?.Value;
            if (!int.TryParse(doctorIdClaim, out int docId))
            {
                return Forbid();
            }

            var trimmedUsername = username?.Trim() ?? string.Empty;
            var trimmedFullName = fullName?.Trim() ?? string.Empty;

            if (string.IsNullOrWhiteSpace(trimmedUsername) || string.IsNullOrWhiteSpace(trimmedFullName))
            {
                TempData["Error"] = "Full name and username are required.";
                return RedirectToAction(nameof(MyAssistant));
            }

            if (string.IsNullOrEmpty(password) || password.Length < AuthController.MinPasswordLength)
            {
                TempData["Error"] = $"Password must be at least {AuthController.MinPasswordLength} characters long.";
                return RedirectToAction(nameof(MyAssistant));
            }

            if (await _context.Users.IgnoreQueryFilters().AnyAsync(u => u.Username.ToLower() == trimmedUsername.ToLower()))
            {
                TempData["Error"] = "Username is already taken.";
                return RedirectToAction(nameof(MyAssistant));
            }

            var role = await _context.Roles.FirstOrDefaultAsync(r => r.RoleName == "Assistant");
            if (role == null)
            {
                TempData["Error"] = "Assistant role is not configured in the system.";
                return RedirectToAction(nameof(MyAssistant));
            }

            var nowUtc = DateTime.UtcNow;
            var assistant = new User
            {
                Username = trimmedUsername,
                PasswordHash = BCrypt.Net.BCrypt.HashPassword(password),
                SecurityStamp = Guid.NewGuid().ToString("N"),
                FullName = trimmedFullName,
                RoleId = role.Id,
                AssignedDoctorId = docId,
                Category = "Staff",
                CreatedAt = nowUtc,
                UpdatedAt = nowUtc
            };

            try
            {
                _context.Users.Add(assistant);
                await _context.SaveChangesAsync();
                TempData["Success"] = "Assistant created successfully!";
            }
            catch (DbUpdateException)
            {
                TempData["Error"] = "Username is already taken.";
            }

            return RedirectToAction(nameof(MyAssistant));
        }

        // POST: DoctorDashboard/FireAssistant/5
        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> FireAssistant(int id)
        {
            var doctorIdClaim = User.Claims.FirstOrDefault(c => c.Type == "UserId")?.Value;
            if (!int.TryParse(doctorIdClaim, out int docId))
            {
                return Forbid();
            }

            var assistant = await _context.Users
                .Include(u => u.Role)
                .FirstOrDefaultAsync(u => u.Id == id && u.AssignedDoctorId == docId && u.Role.RoleName == "Assistant");

            if (assistant == null)
            {
                return RedirectToAction(nameof(MyAssistant));
            }

            var hasClinicalHistory =
                await _context.PatientVitals.AnyAsync(v => v.RecordedById == assistant.Id) ||
                await _context.PatientAllergies.AnyAsync(a => a.RecordedById == assistant.Id);

            if (hasClinicalHistory)
            {
                await SoftArchiveAssistantAsync(assistant);
                TempData["Success"] = "Assistant deactivated and archived (clinical records preserved).";
                return RedirectToAction(nameof(MyAssistant));
            }

            try
            {
                assistant.SecurityStamp = Guid.NewGuid().ToString("N");
                _context.Users.Remove(assistant);
                await _context.SaveChangesAsync();
                _cache?.Remove($"user-stamp-{assistant.Id}");
                TempData["Success"] = "Assistant account deleted (fired) successfully!";
            }
            catch (DbUpdateException)
            {
                // Race-safe fallback: if another record linked to this assistant concurrently, archive instead of 500
                _context.Entry(assistant).State = EntityState.Unchanged;
                await SoftArchiveAssistantAsync(assistant);
                TempData["Success"] = "Assistant deactivated and archived (linked records preserved).";
            }

            return RedirectToAction(nameof(MyAssistant));
        }

        private async Task SoftArchiveAssistantAsync(User assistant)
        {
            var nowUtc = DateTime.UtcNow;
            assistant.IsArchived = true;
            assistant.ArchivedAt = nowUtc;
            assistant.SecurityStamp = Guid.NewGuid().ToString("N");
            assistant.UpdatedAt = nowUtc;
            await _context.SaveChangesAsync();
            _cache?.Remove($"user-stamp-{assistant.Id}");
        }

        // POST: DoctorDashboard/UpdateAssistant/5
        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> UpdateAssistant(int id, string fullName, string username, string password)
        {
            var doctorIdClaim = User.Claims.FirstOrDefault(c => c.Type == "UserId")?.Value;
            if (!int.TryParse(doctorIdClaim, out int docId))
            {
                return Forbid();
            }

            var assistant = await _context.Users
                .Include(u => u.Role)
                .FirstOrDefaultAsync(u => u.Id == id && u.AssignedDoctorId == docId && u.Role.RoleName == "Assistant");

            if (assistant == null)
            {
                return RedirectToAction(nameof(MyAssistant));
            }

            var trimmedUsername = username?.Trim() ?? string.Empty;
            var trimmedFullName = fullName?.Trim() ?? string.Empty;

            if (string.IsNullOrWhiteSpace(trimmedUsername) || string.IsNullOrWhiteSpace(trimmedFullName))
            {
                TempData["Error"] = "Full name and username are required.";
                return RedirectToAction(nameof(MyAssistant));
            }

            if (!string.IsNullOrEmpty(password) && password.Length < AuthController.MinPasswordLength)
            {
                TempData["Error"] = $"Password must be at least {AuthController.MinPasswordLength} characters long.";
                return RedirectToAction(nameof(MyAssistant));
            }

            if (await _context.Users.IgnoreQueryFilters().AnyAsync(u => u.Username.ToLower() == trimmedUsername.ToLower() && u.Id != id))
            {
                TempData["Error"] = "Username is already taken by another user.";
                return RedirectToAction(nameof(MyAssistant));
            }

            var securityChanged = !string.IsNullOrEmpty(password)
                               || !string.Equals(assistant.Username, trimmedUsername, StringComparison.Ordinal);

            assistant.FullName = trimmedFullName;
            assistant.Username = trimmedUsername;
            if (!string.IsNullOrEmpty(password))
            {
                assistant.PasswordHash = BCrypt.Net.BCrypt.HashPassword(password);
            }
            if (securityChanged)
            {
                assistant.SecurityStamp = Guid.NewGuid().ToString("N");
            }
            assistant.UpdatedAt = DateTime.UtcNow;

            try
            {
                await _context.SaveChangesAsync();
                if (securityChanged)
                {
                    _cache?.Remove($"user-stamp-{assistant.Id}");
                }
                TempData["Success"] = "Assistant credentials updated successfully!";
            }
            catch (DbUpdateException)
            {
                TempData["Error"] = "Username is already taken by another user.";
            }

            return RedirectToAction(nameof(MyAssistant));
        }
    }
}
