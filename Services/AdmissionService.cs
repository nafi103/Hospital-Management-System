using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using HospitalManagementSystem.Models;

namespace HospitalManagementSystem.Services
{
    public class AdmissionService : IAdmissionService
    {
        private readonly ApplicationDbContext _context;
        private readonly IBillingService _billingService;
        private readonly ILogger<AdmissionService> _logger;

        public AdmissionService(
            ApplicationDbContext context,
            IBillingService billingService,
            ILogger<AdmissionService> logger)
        {
            _context = context;
            _billingService = billingService;
            _logger = logger;
        }

        public async Task<List<AvailableBedOption>> GetAvailableBedsAsync(int? includeBedId = null, CancellationToken ct = default)
        {
            var beds = await _context.Beds
                .AsNoTracking()
                .Where(b => !b.BedTransfers.Any(bt => bt.EndDate == null) || (includeBedId.HasValue && b.Id == includeBedId.Value))
                .OrderBy(b => b.Category)
                .ThenBy(b => b.BedNumber)
                .Select(b => new AvailableBedOption(
                    b.Id,
                    b.Category,
                    b.BedNumber,
                    b.DailyRate,
                    b.BedNumber + " (" + b.Category + ")"))
                .ToListAsync(ct);

            return beds;
        }

        public async Task<AdmissionResult<Admission>> AdmitPatientAsync(
            int patientId,
            int admittingDoctorId,
            DateTime admissionDateInput,
            int? bedId,
            CancellationToken ct = default)
        {
            await using var transaction = await _context.Database.BeginTransactionAsync(ct);
            try
            {
                var patientExists = await _context.Patients.AnyAsync(p => p.Id == patientId, ct);
                if (!patientExists)
                {
                    await transaction.RollbackAsync(ct);
                    return AdmissionResult<Admission>.Fail("Selected patient does not exist.");
                }

                var doctorExists = await _context.Users
                    .Include(u => u.Role)
                    .AnyAsync(u => u.Id == admittingDoctorId && u.Role.RoleName == "Doctor", ct);
                if (!doctorExists)
                {
                    await transaction.RollbackAsync(ct);
                    return AdmissionResult<Admission>.Fail("Please select a valid admitting doctor.");
                }

                var hasActiveAdmission = await _context.Admissions
                    .AnyAsync(a => a.PatientId == patientId && a.DischargeDate == null, ct);
                if (hasActiveAdmission)
                {
                    await transaction.RollbackAsync(ct);
                    return AdmissionResult<Admission>.Fail("This patient already has an active inpatient admission. A patient cannot have multiple simultaneous admissions.");
                }

                if (bedId.HasValue)
                {
                    var isOccupied = await _context.BedTransfers
                        .AnyAsync(bt => bt.BedId == bedId.Value && bt.EndDate == null, ct);
                    if (isOccupied)
                    {
                        await transaction.RollbackAsync(ct);
                        return AdmissionResult<Admission>.Fail("The selected bed is currently occupied. Please choose an available bed.");
                    }
                }

                var admissionDateUtc = ConvertInputToUtc(admissionDateInput);
                var nowUtc = DateTime.UtcNow;

                var admission = new Admission
                {
                    PatientId = patientId,
                    AdmittingDoctorId = admittingDoctorId,
                    AdmissionDate = admissionDateUtc,
                    CreatedAt = nowUtc,
                    UpdatedAt = nowUtc
                };

                if (bedId.HasValue)
                {
                    admission.BedTransfers.Add(new BedTransfer
                    {
                        BedId = bedId.Value,
                        StartDate = admissionDateUtc
                    });
                }

                _context.Admissions.Add(admission);
                await _context.SaveChangesAsync(ct);
                await transaction.CommitAsync(ct);

                _logger.LogInformation("Patient #{PatientId} admitted (Admission #{AdmissionId}, Bed #{BedId}).",
                    patientId, admission.Id, bedId);
                return AdmissionResult<Admission>.Ok(admission);
            }
            catch (DbUpdateException ex)
            {
                await transaction.RollbackAsync(ct);
                _logger.LogWarning(ex, "Database conflict creating admission for Patient #{PatientId}, Bed #{BedId}", patientId, bedId);
                return AdmissionResult<Admission>.Fail("This patient is already admitted or the selected bed was just occupied by another staff member.");
            }
            catch (Exception ex)
            {
                await transaction.RollbackAsync(ct);
                _logger.LogError(ex, "Unexpected error creating admission for Patient #{PatientId}", patientId);
                return AdmissionResult<Admission>.Fail("An unexpected error occurred while creating the admission.");
            }
        }

        public async Task<AdmissionResult<Admission>> UpdateAdmissionAsync(
            int admissionId,
            int admittingDoctorId,
            DateTime admissionDateInput,
            CancellationToken ct = default)
        {
            var tracked = await _context.Admissions
                .Include(a => a.Patient)
                .FirstOrDefaultAsync(a => a.Id == admissionId, ct);

            if (tracked == null)
            {
                return AdmissionResult<Admission>.NotFound();
            }

            var doctorExists = await _context.Users
                .Include(u => u.Role)
                .AnyAsync(u => u.Id == admittingDoctorId && u.Role.RoleName == "Doctor", ct);
            if (!doctorExists)
            {
                return AdmissionResult<Admission>.Fail("Please select a valid admitting doctor.");
            }

            try
            {
                tracked.AdmittingDoctorId = admittingDoctorId;
                tracked.AdmissionDate = ConvertInputToUtc(admissionDateInput);
                tracked.UpdatedAt = DateTime.UtcNow;

                await _context.SaveChangesAsync(ct);
                return AdmissionResult<Admission>.Ok(tracked);
            }
            catch (DbUpdateConcurrencyException ex)
            {
                _logger.LogWarning(ex, "Concurrency conflict updating Admission #{AdmissionId}", admissionId);
                return AdmissionResult<Admission>.Fail("This admission was updated concurrently. Please reload and try again.");
            }
        }

        public async Task<AdmissionResult<Admission>> TransferBedAsync(
            int admissionId,
            int targetBedId,
            CancellationToken ct = default)
        {
            await using var transaction = await _context.Database.BeginTransactionAsync(ct);
            try
            {
                var admission = await _context.Admissions
                    .Include(a => a.BedTransfers)
                    .FirstOrDefaultAsync(a => a.Id == admissionId, ct);

                if (admission == null)
                {
                    await transaction.RollbackAsync(ct);
                    return AdmissionResult<Admission>.NotFound();
                }

                if (admission.DischargeDate.HasValue)
                {
                    await transaction.RollbackAsync(ct);
                    return AdmissionResult<Admission>.Fail("Cannot transfer beds for a patient who has already been discharged.");
                }

                var openTransfers = admission.BedTransfers.Where(bt => bt.EndDate == null).ToList();
                if (openTransfers.Count == 1 && openTransfers[0].BedId == targetBedId)
                {
                    await transaction.RollbackAsync(ct);
                    return AdmissionResult<Admission>.Ok(admission, "Patient is already in this bed.");
                }

                var isOccupied = await _context.BedTransfers
                    .AnyAsync(bt => bt.BedId == targetBedId && bt.EndDate == null && bt.AdmissionId != admissionId, ct);
                if (isOccupied)
                {
                    await transaction.RollbackAsync(ct);
                    return AdmissionResult<Admission>.Fail("The target bed is currently occupied. Please choose an available bed.");
                }

                var nowUtc = DateTime.UtcNow;
                foreach (var open in openTransfers)
                {
                    open.EndDate = nowUtc;
                }

                admission.BedTransfers.Add(new BedTransfer
                {
                    BedId = targetBedId,
                    StartDate = nowUtc
                });
                admission.UpdatedAt = nowUtc;

                await _context.SaveChangesAsync(ct);
                await transaction.CommitAsync(ct);

                _logger.LogInformation("Admission #{AdmissionId} transferred to Bed #{BedId}.", admissionId, targetBedId);
                return AdmissionResult<Admission>.Ok(admission, "Patient successfully transferred to the new bed.");
            }
            catch (DbUpdateException ex)
            {
                await transaction.RollbackAsync(ct);
                _logger.LogWarning(ex, "Database conflict transferring Admission #{AdmissionId} to Bed #{BedId}", admissionId, targetBedId);
                return AdmissionResult<Admission>.Fail("The target bed was just occupied by another admission. Please choose an available bed.");
            }
            catch (Exception ex)
            {
                await transaction.RollbackAsync(ct);
                _logger.LogError(ex, "Unexpected error transferring Admission #{AdmissionId} to Bed #{BedId}", admissionId, targetBedId);
                return AdmissionResult<Admission>.Fail("An unexpected error occurred while transferring beds.");
            }
        }

        public async Task<AdmissionResult<Admission>> DischargePatientAsync(int admissionId, CancellationToken ct = default)
        {
            await using var transaction = await _context.Database.BeginTransactionAsync(ct);
            try
            {
                var admission = await _context.Admissions
                    .Include(a => a.BedTransfers)
                    .FirstOrDefaultAsync(a => a.Id == admissionId, ct);

                if (admission == null)
                {
                    await transaction.RollbackAsync(ct);
                    return AdmissionResult<Admission>.NotFound();
                }

                if (admission.DischargeDate.HasValue)
                {
                    await transaction.RollbackAsync(ct);
                    return AdmissionResult<Admission>.Fail("This patient has already been discharged.");
                }

                var nowUtc = DateTime.UtcNow;
                admission.DischargeDate = nowUtc;
                admission.UpdatedAt = nowUtc;

                // Close ALL open bed transfers (prevents leaked beds even from legacy data)
                foreach (var openTransfer in admission.BedTransfers.Where(bt => bt.EndDate == null))
                {
                    openTransfer.EndDate = nowUtc;
                }

                await _context.SaveChangesAsync(ct);
                await transaction.CommitAsync(ct);

                _logger.LogInformation("Admission #{AdmissionId} discharged; all active bed transfers closed.", admissionId);
                return AdmissionResult<Admission>.Ok(admission);
            }
            catch (Exception ex)
            {
                await transaction.RollbackAsync(ct);
                _logger.LogError(ex, "Unexpected error discharging Admission #{AdmissionId}", admissionId);
                return AdmissionResult<Admission>.Fail("An unexpected error occurred while discharging the patient.");
            }
        }

        public async Task<DischargeFinancialSummary> GetDischargeFinancialSummaryAsync(
            Admission admission,
            CancellationToken ct = default)
        {
            var unbilledPrescriptions = await _context.Prescriptions
                .Include(p => p.PrescriptionItems)
                .Where(p => p.PatientId == admission.PatientId && p.Status == PrescriptionStatus.Dispensed && !p.IsBilled)
                .ToListAsync(ct);
            var unbilledPharmacyTotal = unbilledPrescriptions.Sum(p => p.PrescriptionItems.Sum(pi => pi.EffectiveDispensedQuantity * pi.UnitPrice));

            var cabinRent = await _billingService.CalculateAdmissionCabinRentAsync(admission, ct: ct);

            // Derive authoritative outstanding balances directly from PaymentTransactions (not stale PaidAmount)
            var billsWithTx = await _context.Bills
                .AsNoTracking()
                .Include(b => b.PaymentTransactions)
                .Where(b => b.AdmissionId == admission.Id || b.PatientId == admission.PatientId)
                .ToListAsync(ct);

            var unpaidBills = billsWithTx
                .Select(b =>
                {
                    var netPaid = Math.Max(0m, b.PaymentTransactions.Sum(t => t.SignedAmount));
                    var remaining = Math.Max(0m, b.NetTotal - netPaid);
                    return remaining;
                })
                .Where(remaining => remaining > 0m)
                .ToList();

            var outstandingBalance = unpaidBills.Sum();
            var hasPending = unbilledPrescriptions.Count > 0 || cabinRent.TotalUnbilled > 0 || outstandingBalance > 0;

            return new DischargeFinancialSummary(
                unbilledPrescriptions.Count,
                unbilledPharmacyTotal,
                cabinRent.TotalDays,
                cabinRent.TotalAccrued,
                cabinRent.TotalUnbilled,
                unpaidBills.Count,
                outstandingBalance,
                hasPending);
        }

        internal static DateTime ConvertInputToUtc(DateTime input)
        {
            return input.Kind switch
            {
                DateTimeKind.Utc => input,
                DateTimeKind.Local => input.ToUniversalTime(),
                _ => TimeZoneInfo.ConvertTimeToUtc(
                    DateTime.SpecifyKind(input, DateTimeKind.Unspecified),
                    HospitalClock.TimeZone)
            };
        }
    }
}
