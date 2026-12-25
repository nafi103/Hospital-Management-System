using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using HospitalManagementSystem.Hubs;
using HospitalManagementSystem.Models;
using HospitalManagementSystem.Models.ViewModels;

namespace HospitalManagementSystem.Services
{
    public class ConsultationService : IConsultationService
    {
        private readonly ApplicationDbContext _context;
        private readonly IHubContext<NotificationHub> _hubContext;
        private readonly ILogger<ConsultationService> _logger;

        public ConsultationService(
            ApplicationDbContext context,
            IHubContext<NotificationHub> hubContext,
            ILogger<ConsultationService> logger)
        {
            _context = context;
            _hubContext = hubContext;
            _logger = logger;
        }

        public async Task<List<ActiveMedicationInfo>> GetActiveMedicationsAsync(int patientId, CancellationToken ct = default)
        {
            var now = DateTime.UtcNow;

            var activePrescriptions = await _context.Prescriptions
                .AsNoTracking()
                .Where(p => p.PatientId == patientId
                         && (p.Status == PrescriptionStatus.Dispensed || p.Status == PrescriptionStatus.PendingPharmacy))
                .Include(p => p.PrescriptionItems)
                    .ThenInclude(pi => pi.Medicine)
                .OrderByDescending(p => p.DispensedAt ?? p.CreatedAt)
                .Take(20)
                .ToListAsync(ct);

            var activeMeds = new List<ActiveMedicationInfo>();

            foreach (var p in activePrescriptions)
            {
                var startDate = p.DispensedAt ?? p.CreatedAt;
                foreach (var item in p.PrescriptionItems)
                {
                    if (item.Medicine == null) continue;

                    var duration = item.DurationDays ?? 30;
                    if (startDate.AddDays(duration) >= now)
                    {
                        activeMeds.Add(new ActiveMedicationInfo(
                            item.MedicineId,
                            item.Medicine.Name,
                            item.Medicine.GenericName,
                            startDate,
                            item.DurationDays,
                            p.Id));
                    }
                }
            }

            return activeMeds;
        }

        public async Task<List<SafetyWarning>> ComputeSafetyWarningsAsync(int patientId, List<SafetyCheckItem> items, CancellationToken ct = default)
        {
            var patient = await _context.Patients.AsNoTracking().FirstOrDefaultAsync(p => p.Id == patientId, ct);
            if (patient == null || items.Count == 0)
            {
                return new List<SafetyWarning>();
            }

            var allergies = await _context.PatientAllergies
                .AsNoTracking()
                .Where(a => a.PatientId == patientId)
                .Select(a => new SafetyCheckAllergy(a.Substance, a.AllergenGenericName, a.Severity))
                .ToListAsync(ct);

            var requestedIds = items.Select(i => i.MedicineId).Distinct().ToList();
            var requestedMedicines = await _context.Medicines
                .AsNoTracking()
                .Where(m => requestedIds.Contains(m.Id))
                .Select(m => new MedicineInfo(m.Id, m.Name, m.GenericName, m.Strength, m.StockQuantity))
                .ToListAsync(ct);

            var generics = requestedMedicines
                .Where(m => !string.IsNullOrWhiteSpace(m.GenericName))
                .Select(m => m.GenericName)
                .Distinct()
                .ToList();

            var alternatives = generics.Count == 0
                ? new List<MedicineInfo>()
                : await _context.Medicines
                    .AsNoTracking()
                    .Where(m => !requestedIds.Contains(m.Id) && m.StockQuantity > 0 && generics.Contains(m.GenericName))
                    .Select(m => new MedicineInfo(m.Id, m.Name, m.GenericName, m.Strength, m.StockQuantity))
                    .ToListAsync(ct);

            var activeMedications = await GetActiveMedicationsAsync(patientId, ct);
            // Stock levels are pharmacist-only; doctors see purely clinical safety checks (allergies, DDI, duplicates, pediatric dosing).
            return PrescriptionSafetyChecker.Check(
                patient.IsPediatric,
                allergies,
                items,
                requestedMedicines.Concat(alternatives).ToList(),
                activeMedications)
                .Where(w => !string.Equals(w.Category, "Insufficient Stock", StringComparison.OrdinalIgnoreCase))
                .ToList();
        }

        public async Task<ConsultationResult> CompleteConsultationAsync(
            int doctorId,
            ClinicalCockpitSubmitModel model,
            CancellationToken ct = default)
        {
            var appointment = await _context.Appointments
                .Include(a => a.Patient)
                .FirstOrDefaultAsync(a => a.Id == model.AppointmentId, ct);

            if (appointment == null) return new ConsultationResult(false, IsNotFound: true);
            if (appointment.DoctorId != doctorId) return new ConsultationResult(false, IsForbidden: true);

            if (appointment.Status != AppointmentStatus.InConsultation)
            {
                return new ConsultationResult(
                    false,
                    ErrorMessage: $"This consultation cannot be completed because its status is '{appointment.Status}'.",
                    RedirectToIndex: true);
            }

            if (string.IsNullOrWhiteSpace(model.Diagnosis))
            {
                return new ConsultationResult(false, ErrorMessage: "Clinical diagnosis is required to complete the consultation.");
            }

            var medLookup = new Dictionary<int, Medicine>();
            List<SafetyWarning> warnings = new();

            if (model.PrescriptionItems != null && model.PrescriptionItems.Count > 0)
            {
                // Auto-calculate quantities from structured dosing schedule + duration when applicable
                foreach (var item in model.PrescriptionItems)
                {
                    var dailyDose = Math.Max(0m, item.DoseMorning) + Math.Max(0m, item.DoseAfternoon) + Math.Max(0m, item.DoseEvening);
                    var hasSolidSchedule = (item.DoseUnit == DoseUnit.Tablet || item.DoseUnit == DoseUnit.Capsule)
                                        && dailyDose > 0m
                                        && item.DurationDays.HasValue
                                        && item.DurationDays.Value > 0;
                    if (hasSolidSchedule || item.Quantity <= 0)
                    {
                        item.Quantity = PrescriptionItem.CalculateQuantity(
                            item.DoseMorning, item.DoseAfternoon, item.DoseEvening, item.DurationDays, item.DoseUnit);
                    }
                }

                if (model.PrescriptionItems.Any(i => i.Quantity <= 0 || i.Quantity > 10000))
                {
                    return new ConsultationResult(false, ErrorMessage: "Each medicine quantity must be between 1 and 10,000.");
                }

                var duplicateIds = model.PrescriptionItems
                    .GroupBy(i => i.MedicineId)
                    .Where(g => g.Count() > 1)
                    .Select(g => g.Key)
                    .ToList();
                if (duplicateIds.Count > 0)
                {
                    return new ConsultationResult(false, ErrorMessage: "Duplicate medicines detected in prescription. Each medicine may only be prescribed once per prescription.");
                }

                // Batch-load all requested medicines in ONE query (eliminates N+1 FindAsync loop)
                var requestedMedIds = model.PrescriptionItems.Select(i => i.MedicineId).Distinct().ToList();
                medLookup = await _context.Medicines
                    .Where(m => requestedMedIds.Contains(m.Id))
                    .ToDictionaryAsync(m => m.Id, ct);

                if (medLookup.Count != requestedMedIds.Count)
                {
                    return new ConsultationResult(false, ErrorMessage: "One or more selected medicines do not exist in the formulary.");
                }

                var safetyItems = model.PrescriptionItems
                    .Select(i => new SafetyCheckItem(i.MedicineId, i.Quantity, i.DoseUnit))
                    .ToList();
                warnings = await ComputeSafetyWarningsAsync(appointment.PatientId, safetyItems, ct);

                if (warnings.Count > 0 && string.IsNullOrWhiteSpace(model.SafetyOverrideReason))
                {
                    return new ConsultationResult(
                        false,
                        ErrorMessage: $"Safety warnings were raised ({warnings.Count} warning(s)). You must acknowledge and provide an override rationale to proceed.");
                }
            }

            await using var transaction = await _context.Database.BeginTransactionAsync(ct);
            try
            {
                var nowUtc = DateTime.UtcNow;

                // 1. Update Appointment Status
                appointment.Status = AppointmentStatus.Completed;
                appointment.UpdatedAt = nowUtc;

                // 2. Upsert Medical Record for this appointment
                var existingRecord = await _context.MedicalRecords
                    .FirstOrDefaultAsync(r => r.AppointmentId == appointment.Id, ct);

                var treatment = string.IsNullOrWhiteSpace(model.Treatment) ? "Encounter completed." : model.Treatment;
                if (existingRecord == null)
                {
                    _context.MedicalRecords.Add(new MedicalRecord
                    {
                        PatientId = appointment.PatientId,
                        DoctorId = doctorId,
                        AppointmentId = appointment.Id,
                        ChiefComplaint = model.ChiefComplaint,
                        Diagnosis = model.Diagnosis,
                        Treatment = treatment,
                        RecordedAt = nowUtc,
                        CreatedAt = nowUtc,
                        UpdatedAt = nowUtc
                    });
                }
                else
                {
                    existingRecord.ChiefComplaint = model.ChiefComplaint;
                    existingRecord.Diagnosis = model.Diagnosis;
                    existingRecord.Treatment = treatment;
                    existingRecord.UpdatedAt = nowUtc;
                }

                // 3. Upsert existing PendingPharmacy prescription for this appointment instead of duplicating
                if (model.PrescriptionItems != null && model.PrescriptionItems.Count > 0)
                {
                    var existingRx = await _context.Prescriptions
                        .Include(p => p.PrescriptionItems)
                        .FirstOrDefaultAsync(p => p.AppointmentId == appointment.Id && p.Status == PrescriptionStatus.PendingPharmacy, ct);

                    var warningsJson = warnings.Count > 0
                        ? JsonSerializer.Serialize(warnings.Select(w => new { w.Category, Severity = w.Severity.ToString(), w.Message }))
                        : null;

                    if (existingRx == null)
                    {
                        existingRx = new Prescription
                        {
                            PatientId = appointment.PatientId,
                            DoctorId = doctorId,
                            AppointmentId = appointment.Id,
                            Status = PrescriptionStatus.PendingPharmacy,
                            CreatedAt = nowUtc
                        };
                        _context.Prescriptions.Add(existingRx);
                    }
                    else
                    {
                        _context.PrescriptionItems.RemoveRange(existingRx.PrescriptionItems);
                        existingRx.PrescriptionItems.Clear();
                    }

                    existingRx.ChiefComplaints = model.ChiefComplaint;
                    existingRx.Diagnosis = model.Diagnosis;
                    existingRx.Notes = model.Treatment;
                    existingRx.SafetyOverrideReason = warnings.Count > 0 ? model.SafetyOverrideReason : null;
                    existingRx.SafetyWarningsJson = warningsJson;
                    existingRx.UpdatedAt = nowUtc;

                    foreach (var itemInput in model.PrescriptionItems)
                    {
                        var med = medLookup[itemInput.MedicineId];
                        existingRx.PrescriptionItems.Add(new PrescriptionItem
                        {
                            MedicineId = med.Id,
                            Quantity = itemInput.Quantity,
                            DoseMorning = itemInput.DoseMorning,
                            DoseAfternoon = itemInput.DoseAfternoon,
                            DoseEvening = itemInput.DoseEvening,
                            DoseUnit = itemInput.DoseUnit,
                            DurationDays = itemInput.DurationDays,
                            Route = itemInput.Route,
                            Instructions = itemInput.Instructions,
                            UnitPrice = med.UnitPrice
                        });
                    }
                }

                await _context.SaveChangesAsync(ct);
                await transaction.CommitAsync(ct);

                await _hubContext.Clients.Group($"Doctor_{appointment.DoctorId}")
                    .SendAsync("ConsultationCompleted", new
                    {
                        appointmentId = appointment.Id,
                        patientName = appointment.Patient?.FullName ?? "Unknown Patient"
                    }, ct);

                _logger.LogInformation("Consultation completed for Appointment #{AppointmentId} by Doctor #{DoctorId}.", appointment.Id, doctorId);
                return new ConsultationResult(true, PatientName: appointment.Patient?.FullName);
            }
            catch (DbUpdateConcurrencyException ex)
            {
                await transaction.RollbackAsync(ct);
                _logger.LogWarning(ex, "Concurrency conflict completing consultation for Appointment #{AppointmentId}", model.AppointmentId);
                return new ConsultationResult(false, InfoMessage: "This consultation was already completed or modified concurrently.", RedirectToIndex: true);
            }
            catch (Exception ex)
            {
                await transaction.RollbackAsync(ct);
                _logger.LogError(ex, "Unexpected error completing consultation for Appointment #{AppointmentId}", model.AppointmentId);
                return new ConsultationResult(false, ErrorMessage: "An error occurred while saving the consultation encounter.");
            }
        }
    }
}
