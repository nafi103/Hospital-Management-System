using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using HospitalManagementSystem.Models;
using HospitalManagementSystem.Models.ViewModels;

namespace HospitalManagementSystem.Services
{
    public class OperationSchedulingService : IOperationSchedulingService
    {
        private readonly ApplicationDbContext _context;
        private readonly IAppointmentBookingService _appointmentBookingService;
        private readonly ILogger<OperationSchedulingService> _logger;

        public OperationSchedulingService(
            ApplicationDbContext context,
            IAppointmentBookingService appointmentBookingService,
            ILogger<OperationSchedulingService> logger)
        {
            _context = context;
            _appointmentBookingService = appointmentBookingService;
            _logger = logger;
        }

        public async Task<OperationScheduleResult<(Operation Operation, Patient Patient, Bed RecoveryBed)>> ScheduleOperationAsync(
            OperationCreateViewModel model,
            CancellationToken ct = default)
        {
            var opStart = AdmissionService.ConvertInputToUtc(model.OperationDatetime);
            var opEnd = opStart.AddHours(2);

            await using var transaction = await _context.Database.BeginTransactionAsync(ct);
            try
            {
                var errors = new Dictionary<string, string>();

                // Constraint 1: Validate Surgeon exists, is strictly a Doctor, and has no conflicting slot
                var surgeon = await _context.Users
                    .Include(u => u.Role)
                    .FirstOrDefaultAsync(u => u.Id == model.SurgeonId, ct);

                if (surgeon == null || surgeon.Role?.RoleName != "Doctor")
                {
                    errors["SurgeonId"] = "Please select a valid surgeon with the Doctor role.";
                }
                else
                {
                    var surgeonConflict = await _appointmentBookingService.CheckDoctorCollisionAsync(model.SurgeonId, opStart, opEnd);
                    if (surgeonConflict)
                    {
                        var startLocal = HospitalClock.ToHospitalLocal(opStart);
                        var endLocal = HospitalClock.ToHospitalLocal(opEnd);
                        errors["SurgeonId"] = $"Surgeon Dr. {surgeon.FullName} has a conflicting outpatient appointment or active surgical booking during {startLocal:yyyy-MM-dd HH:mm} - {endLocal:HH:mm}.";
                    }
                }

                // Resolve normalized OperatingTheatre lookup if available
                OperatingTheatre? theatre = null;
                if (model.OperatingTheatreId.HasValue)
                {
                    theatre = await _context.OperatingTheatres
                        .FirstOrDefaultAsync(ot => ot.Id == model.OperatingTheatreId.Value && ot.IsActive, ct);
                }
                if (theatre == null && !string.IsNullOrWhiteSpace(model.OtRoom))
                {
                    var trimmed = model.OtRoom.Trim();
                    theatre = await _context.OperatingTheatres
                        .FirstOrDefaultAsync(ot => ot.IsActive && (ot.Name == trimmed || ot.Code == trimmed), ct);
                }
                var otRoomLabel = theatre?.Name ?? model.OtRoom.Trim();

                // Constraint 2: Operating Theatre room availability (check inside transaction)
                var otCollision = await _context.Operations
                    .AnyAsync(o => ((theatre != null && o.OperatingTheatreId == theatre.Id) || o.OtRoom == otRoomLabel)
                                && o.Status != OperationStatus.Completed
                                && o.Status != OperationStatus.Cancelled
                                && o.OperationDatetime < opEnd
                                && (o.EndTime ?? o.OperationDatetime.AddHours(2)) > opStart, ct);

                if (otCollision)
                {
                    var startLocal = HospitalClock.ToHospitalLocal(opStart);
                    var endLocal = HospitalClock.ToHospitalLocal(opEnd);
                    errors["OtRoom"] = $"Operating Theatre '{otRoomLabel}' is already booked for another surgical operation during {startLocal:yyyy-MM-dd HH:mm} - {endLocal:HH:mm}.";
                }

                // Constraint 3: Recovery Bed must be ICU or Cabin and currently unoccupied
                var bed = await _context.Beds.FirstOrDefaultAsync(b => b.Id == model.RecoveryBedId, ct);
                if (bed == null || (bed.Category != BedCategory.ICU && bed.Category != BedCategory.Cabin))
                {
                    errors["RecoveryBedId"] = "Recovery bed must be a valid ICU or Cabin bed.";
                }
                else
                {
                    var isBedOccupied = await _context.BedTransfers
                        .AnyAsync(bt => bt.BedId == model.RecoveryBedId && bt.EndDate == null, ct);
                    if (isBedOccupied)
                    {
                        errors["RecoveryBedId"] = $"Selected recovery bed {bed.BedNumber} ({bed.Category}) is currently occupied. Please choose an available bed.";
                    }
                }

                var patient = await _context.Patients.FirstOrDefaultAsync(p => p.Id == model.PatientId, ct);
                if (patient == null)
                {
                    errors["PatientId"] = "Selected patient does not exist.";
                }

                if (errors.Count > 0)
                {
                    await transaction.RollbackAsync(ct);
                    return OperationScheduleResult<(Operation, Patient, Bed)>.ValidationFailed(errors);
                }

                var nowUtc = DateTime.UtcNow;

                // Ensure inpatient admission exists for post-op recovery
                var activeAdmission = await _context.Admissions
                    .Include(a => a.BedTransfers)
                    .FirstOrDefaultAsync(a => a.PatientId == model.PatientId && a.DischargeDate == null, ct);

                if (activeAdmission == null)
                {
                    activeAdmission = new Admission
                    {
                        PatientId = model.PatientId,
                        AdmittingDoctorId = model.SurgeonId,
                        AdmissionDate = opStart,
                        CreatedAt = nowUtc,
                        UpdatedAt = nowUtc
                    };
                    _context.Admissions.Add(activeAdmission);
                    await _context.SaveChangesAsync(ct);
                }

                // Never create a 2nd open BedTransfer on an already-bedded admission
                // (preserves ix_bed_transfers_admission_active and prevents bed leaks).
                if (!activeAdmission.BedTransfers.Any(bt => bt.EndDate == null))
                {
                    _context.BedTransfers.Add(new BedTransfer
                    {
                        AdmissionId = activeAdmission.Id,
                        BedId = model.RecoveryBedId,
                        StartDate = opStart
                    });
                }

                var checklist = model.PreparationChecklist?.Trim() ?? string.Empty;
                var bedStamp = $"[Recovery Bed: {bed!.BedNumber} ({bed.Category})]";
                if (!checklist.Contains(bedStamp))
                {
                    checklist = string.IsNullOrWhiteSpace(checklist) ? bedStamp : $"{checklist} | {bedStamp}";
                }

                var procedureFee = model.ProcedureFee > 0 ? Math.Round(model.ProcedureFee, 2) : 15000.00m;

                var operation = new Operation
                {
                    PatientId = model.PatientId,
                    SurgeonId = model.SurgeonId,
                    OtRoom = otRoomLabel,
                    OperatingTheatreId = theatre?.Id,
                    OperationDatetime = opStart,
                    EndTime = opEnd,
                    ProcedureFee = procedureFee,
                    AdmissionId = activeAdmission.Id,
                    ReservedRecoveryBedId = bed.Id,
                    PreparationChecklist = checklist,
                    Status = OperationStatus.Scheduled,
                    CreatedAt = nowUtc,
                    UpdatedAt = nowUtc
                };

                _context.Operations.Add(operation);
                await _context.SaveChangesAsync(ct);
                await transaction.CommitAsync(ct);

                _logger.LogInformation("Scheduled Operation #{OpId} in {OtRoom} for Patient #{PatientId} with Surgeon #{SurgeonId} and recovery Bed #{BedId}.",
                    operation.Id, operation.OtRoom, operation.PatientId, operation.SurgeonId, bed.Id);

                return OperationScheduleResult<(Operation, Patient, Bed)>.Ok((operation, patient!, bed));
            }
            catch (DbUpdateException ex)
            {
                await transaction.RollbackAsync(ct);
                _logger.LogWarning(ex, "Database conflict scheduling operation for Patient #{PatientId}, OT '{OtRoom}'", model.PatientId, model.OtRoom);
                return OperationScheduleResult<(Operation, Patient, Bed)>.Fail("A concurrent booking conflicted with this surgeon, operating theatre, or recovery bed. Please review availability and try again.");
            }
            catch (Exception ex)
            {
                await transaction.RollbackAsync(ct);
                _logger.LogError(ex, "Unexpected error scheduling operation for Patient #{PatientId}", model.PatientId);
                return OperationScheduleResult<(Operation, Patient, Bed)>.Fail("An unexpected error occurred while scheduling the operation. Please try again.");
            }
        }

        public async Task<OperationScheduleResult<Operation>> UpdateStatusAsync(
            int operationId,
            OperationStatus newStatus,
            CancellationToken ct = default)
        {
            var operation = await _context.Operations.FindAsync(new object[] { operationId }, ct);
            if (operation == null)
            {
                return OperationScheduleResult<Operation>.NotFound();
            }

            if (operation.Status == newStatus)
            {
                return OperationScheduleResult<Operation>.Ok(operation);
            }

            var isValidTransition = (operation.Status, newStatus) switch
            {
                (OperationStatus.Scheduled, OperationStatus.InSurgery) => true,
                (OperationStatus.Scheduled, OperationStatus.Cancelled) => true,
                (OperationStatus.InSurgery, OperationStatus.Recovery) => true,
                (OperationStatus.InSurgery, OperationStatus.Completed) => true,
                (OperationStatus.Recovery, OperationStatus.Completed) => true,
                _ => false
            };

            if (!isValidTransition)
            {
                return OperationScheduleResult<Operation>.Fail(
                    $"Invalid status transition from '{operation.Status}' to '{newStatus}'. Operations must progress forward through the surgical workflow (or be cancelled while still Scheduled).");
            }

            var nowUtc = DateTime.UtcNow;
            if (newStatus == OperationStatus.Cancelled)
            {
                // Release recovery bed reservation if it was earmarked specifically for this scheduled surgery
                if (operation.AdmissionId.HasValue && operation.ReservedRecoveryBedId.HasValue)
                {
                    var reservedBedId = operation.ReservedRecoveryBedId.Value;
                    var earmarkedTransfer = await _context.BedTransfers
                        .FirstOrDefaultAsync(bt => bt.AdmissionId == operation.AdmissionId.Value
                            && bt.BedId == reservedBedId
                            && bt.EndDate == null
                            && bt.StartDate == operation.OperationDatetime, ct);

                    if (earmarkedTransfer != null)
                    {
                        earmarkedTransfer.EndDate = nowUtc >= earmarkedTransfer.StartDate
                            ? nowUtc
                            : earmarkedTransfer.StartDate;
                    }
                }
                operation.ReservedRecoveryBedId = null;
            }

            operation.Status = newStatus;
            operation.UpdatedAt = nowUtc;
            await _context.SaveChangesAsync(ct);

            _logger.LogInformation("Operation #{OpId} transitioned to {Status}.", operationId, newStatus);
            return OperationScheduleResult<Operation>.Ok(operation);
        }
    }
}
