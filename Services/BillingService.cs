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
    public class BillingService : IBillingService
    {
        private const decimal DefaultOperationFee = 15000.00m;
        private const decimal MaxLineItemAmount = 10_000_000.00m;

        private readonly ApplicationDbContext _context;
        private readonly ILedgerIntegrityService _ledgerService;
        private readonly ILogger<BillingService> _logger;

        public BillingService(
            ApplicationDbContext context,
            ILedgerIntegrityService ledgerService,
            ILogger<BillingService> logger)
        {
            _context = context;
            _ledgerService = ledgerService;
            _logger = logger;
        }

        public async Task<CabinRentCalculation> CalculateAdmissionCabinRentAsync(
            Admission admission,
            DateTime? asOfUtc = null,
            CancellationToken ct = default)
        {
            var effectiveNowUtc = asOfUtc ?? DateTime.UtcNow;
            var transfers = (admission.BedTransfers ?? Enumerable.Empty<BedTransfer>())
                .Where(bt => bt.Bed != null)
                .OrderBy(bt => bt.StartDate)
                .ToList();

            if (transfers.Count == 0)
            {
                return new CabinRentCalculation(0, 0m, 0m, 0m, new List<CabinRentLine>());
            }

            // Load already-billed cabin rent items for this admission so repeat billing never double-charges.
            var existingCabinItems = await _context.BillItems
                .AsNoTracking()
                .Where(bi => bi.Department == DepartmentType.CabinRent && bi.Bill != null && bi.Bill.AdmissionId == admission.Id)
                .Select(bi => new { bi.BedTransferId, bi.BilledFromDate, bi.BilledToDate, bi.Amount })
                .ToListAsync(ct);

            var billedDays = new HashSet<DateTime>();
            var billedAmountTotal = existingCabinItems.Sum(i => i.Amount);

            foreach (var item in existingCabinItems)
            {
                if (item.BilledFromDate.HasValue && item.BilledToDate.HasValue)
                {
                    var fromLocal = HospitalClock.ToHospitalLocal(item.BilledFromDate.Value).Date;
                    var toLocal = HospitalClock.ToHospitalLocal(item.BilledToDate.Value).Date;
                    for (var d = fromLocal; d <= toLocal; d = d.AddDays(1))
                    {
                        billedDays.Add(d);
                    }
                }
            }

            // Assign each occupied hospital calendar day to exactly ONE bed transfer
            // (the transfer with the longest overlap that day; tie-break by higher DailyRate,
            // then latest StartDate). This eliminates mid-day transfer double/triple billing.
            var minStartLocal = transfers.Min(t => HospitalClock.ToHospitalLocal(t.StartDate).Date);
            var maxEndLocal = transfers.Max(t => HospitalClock.ToHospitalLocal(t.EndDate ?? effectiveNowUtc).Date);

            var dayAssignments = new Dictionary<DateTime, BedTransfer>();
            for (var day = minStartLocal; day <= maxEndLocal; day = day.AddDays(1))
            {
                var dayStartUtc = HospitalClock.GetStartOfDayUtc(day);
                var dayEndUtc = HospitalClock.GetEndOfDayUtc(day);

                BedTransfer? winner = null;
                TimeSpan bestOverlap = TimeSpan.Zero;

                foreach (var t in transfers)
                {
                    var tStart = EnsureUtc(t.StartDate);
                    var tEnd = EnsureUtc(t.EndDate ?? effectiveNowUtc);
                    if (tEnd < tStart) tEnd = tStart;

                    var overlapStart = tStart > dayStartUtc ? tStart : dayStartUtc;
                    var overlapEnd = tEnd < dayEndUtc ? tEnd : dayEndUtc;
                    var overlap = overlapEnd - overlapStart;

                    if (overlap > TimeSpan.Zero)
                    {
                        var isBetter =
                            winner == null ||
                            overlap > bestOverlap ||
                            (overlap == bestOverlap && t.Bed.DailyRate > winner.Bed.DailyRate) ||
                            (overlap == bestOverlap && t.Bed.DailyRate == winner.Bed.DailyRate && t.StartDate > winner.StartDate);

                        if (isBetter)
                        {
                            winner = t;
                            bestOverlap = overlap;
                        }
                    }
                }

                // Handle zero-duration brand-new admission on the current day
                if (winner == null && day == minStartLocal && minStartLocal == maxEndLocal)
                {
                    winner = transfers.OrderByDescending(t => t.Bed.DailyRate).ThenByDescending(t => t.StartDate).First();
                }

                if (winner != null)
                {
                    dayAssignments[day] = winner;
                }
            }

            // Guarantee at least 1 billed day for an admission with transfers
            if (dayAssignments.Count == 0)
            {
                dayAssignments[minStartLocal] = transfers.OrderByDescending(t => t.Bed.DailyRate).First();
            }

            var totalAccrued = dayAssignments.Values.Sum(t => t.Bed.DailyRate);
            var totalDays = dayAssignments.Count;

            // Build unbilled line items grouped by winning transfer.
            // If legacy cabin items existed without BilledFromDate/BilledToDate, fall back to
            // subtracting aggregate billed amount so we never over-bill historical invoices.
            var hasUnrangedLegacyCabinBill = existingCabinItems.Any(i => !i.BilledFromDate.HasValue || !i.BilledToDate.HasValue);
            var unbilledAssignments = hasUnrangedLegacyCabinBill
                ? dayAssignments
                : dayAssignments.Where(kv => !billedDays.Contains(kv.Key)).ToDictionary(kv => kv.Key, kv => kv.Value);

            var lines = unbilledAssignments
                .GroupBy(kv => kv.Value)
                .OrderBy(g => g.Min(x => x.Key))
                .Select(g =>
                {
                    var transfer = g.Key;
                    var fromLocal = g.Min(x => x.Key);
                    var toLocal = g.Max(x => x.Key);
                    var days = g.Count();
                    var amount = Math.Round(days * transfer.Bed.DailyRate, 2);
                    return new CabinRentLine(
                        transfer.Id,
                        transfer.Bed.BedNumber,
                        transfer.Bed.Category,
                        days,
                        transfer.Bed.DailyRate,
                        amount,
                        HospitalClock.GetStartOfDayUtc(fromLocal),
                        HospitalClock.GetStartOfDayUtc(toLocal));
                })
                .ToList();

            var totalUnbilled = Math.Max(0m, totalAccrued - billedAmountTotal);

            return new CabinRentCalculation(totalDays, totalAccrued, billedAmountTotal, totalUnbilled, lines);
        }

        public async Task<Bill?> BuildAdmissionDraftBillAsync(int admissionId, CancellationToken ct = default)
        {
            var admission = await _context.Admissions
                .Include(a => a.Patient)
                .Include(a => a.BedTransfers).ThenInclude(bt => bt.Bed)
                .FirstOrDefaultAsync(a => a.Id == admissionId, ct);

            if (admission == null) return null;

            var bill = new Bill
            {
                PatientId = admission.PatientId,
                AdmissionId = admission.Id,
                Patient = admission.Patient,
                Admission = admission
            };

            // 1. Unified cabin rent (no mid-day transfer triple-billing)
            var cabinRent = await CalculateAdmissionCabinRentAsync(admission, ct: ct);
            if (cabinRent.TotalUnbilled > 0)
            {
                foreach (var line in cabinRent.Lines)
                {
                    bill.BillItems.Add(new BillItem
                    {
                        Department = DepartmentType.CabinRent,
                        Description = $"Bed {line.BedNumber} ({line.Category}) - {line.Days} Day{(line.Days == 1 ? "" : "s")}",
                        Amount = line.Amount,
                        BedTransferId = line.BedTransferId,
                        BilledFromDate = line.FromDateUtc,
                        BilledToDate = line.ToDateUtc
                    });
                }
            }

            // 2. Unbilled dispensed prescriptions not already linked to any BillItem
            var billedPrescriptionIds = _context.BillItems
                .Where(bi => bi.PrescriptionId != null)
                .Select(bi => bi.PrescriptionId!.Value);

            var unbilledPrescriptions = await _context.Prescriptions
                .Include(p => p.PrescriptionItems)
                .Where(p => p.PatientId == admission.PatientId
                    && p.Status == PrescriptionStatus.Dispensed
                    && !p.IsBilled
                    && !billedPrescriptionIds.Contains(p.Id))
                .OrderBy(p => p.CreatedAt)
                .ToListAsync(ct);

            foreach (var pres in unbilledPrescriptions)
            {
                var presTotal = Math.Round(pres.PrescriptionItems.Sum(pi => pi.EffectiveDispensedQuantity * pi.UnitPrice), 2);
                if (presTotal <= 0) continue;

                bill.BillItems.Add(new BillItem
                {
                    Department = DepartmentType.Pharmacy,
                    Description = $"Prescription #{pres.Id} - {HospitalClock.ToHospitalLocal(pres.CreatedAt):MMM dd, yyyy}",
                    Amount = presTotal,
                    PrescriptionId = pres.Id
                });
            }

            // 3. Unbilled surgical operations for this admission not already linked to any BillItem
            var billedOperationIds = _context.BillItems
                .Where(bi => bi.OperationId != null)
                .Select(bi => bi.OperationId!.Value);

            var admissionOps = await _context.Operations
                .Include(o => o.Surgeon)
                .Include(o => o.OperatingTheatre)
                .Where(o => o.PatientId == admission.PatientId
                    && o.Status != OperationStatus.Cancelled
                    && (o.AdmissionId == admission.Id || o.OperationDatetime >= admission.AdmissionDate)
                    && !billedOperationIds.Contains(o.Id))
                .OrderBy(o => o.OperationDatetime)
                .ToListAsync(ct);

            foreach (var op in admissionOps)
            {
                var fee = op.ProcedureFee > 0 ? op.ProcedureFee : DefaultOperationFee;
                var theatreLabel = op.OperatingTheatre?.Code ?? op.OtRoom;
                bill.BillItems.Add(new BillItem
                {
                    Department = DepartmentType.Operation,
                    Description = $"Surgical Procedure ({theatreLabel}) - Dr. {op.Surgeon?.FullName ?? "Surgeon"}",
                    Amount = Math.Round(fee, 2),
                    OperationId = op.Id
                });
            }

            return bill;
        }

        public async Task<Bill?> BuildAppointmentConsultationDraftAsync(int appointmentId, CancellationToken ct = default)
        {
            var appointment = await _context.Appointments
                .AsNoTracking()
                .Include(a => a.Patient)
                .Include(a => a.Doctor)
                .FirstOrDefaultAsync(a => a.Id == appointmentId, ct);

            if (appointment == null || appointment.Patient == null)
            {
                return null;
            }

            var fee = appointment.Doctor != null && appointment.Doctor.ConsultationFee > 0m
                ? Math.Round(appointment.Doctor.ConsultationFee, 2)
                : 500.00m;

            var doctorTitle = appointment.Doctor != null
                ? appointment.Doctor.ToDoctorTitle()
                : "Attending Physician";

            var bill = new Bill
            {
                PatientId = appointment.PatientId,
                Patient = appointment.Patient,
                BillItems = new List<BillItem>
                {
                    new BillItem
                    {
                        Department = DepartmentType.Consultation,
                        Description = $"OPD Consultation - {doctorTitle} (Appt #{appointment.Id})",
                        Amount = fee
                    }
                }
            };

            bill.RecalculateTotals();
            return bill;
        }

        public async Task<BillingResult<Bill>> CreateBillAsync(
            int patientId,
            int? admissionId,
            decimal discountAmount,
            IReadOnlyList<BillItemInput> items,
            int? createdByUserId,
            bool isAdmin,
            CancellationToken ct = default)
        {
            if (items == null || items.Count == 0)
            {
                return BillingResult<Bill>.Fail("At least one billing line item is required.");
            }

            var patientExists = await _context.Patients.AnyAsync(p => p.Id == patientId, ct);
            if (!patientExists)
            {
                return BillingResult<Bill>.NotFound("Selected patient does not exist.");
            }

            if (admissionId.HasValue)
            {
                var admissionValid = await _context.Admissions
                    .AnyAsync(a => a.Id == admissionId.Value && a.PatientId == patientId, ct);
                if (!admissionValid)
                {
                    return BillingResult<Bill>.Fail("The referenced admission does not belong to the selected patient.");
                }
            }

            if (discountAmount < 0)
            {
                return BillingResult<Bill>.Fail("Discount amount cannot be negative.");
            }

            if (discountAmount > 0 && !isAdmin)
            {
                return BillingResult<Bill>.Fail("Discounts require Administrator authorization and cannot be self-approved by receptionists.");
            }

            await using var transaction = await _context.Database.BeginTransactionAsync(ct);
            try
            {
                var resolvedItems = new List<BillItem>();
                var prescriptionsToMarkBilled = new List<Prescription>();
                var seenPrescriptionIds = new HashSet<int>();
                var seenOperationIds = new HashSet<int>();

                foreach (var input in items)
                {
                    if (input.PrescriptionId.HasValue)
                    {
                        var presId = input.PrescriptionId.Value;
                        if (!seenPrescriptionIds.Add(presId))
                        {
                            return BillingResult<Bill>.Fail($"Prescription #{presId} is listed more than once.");
                        }

                        var pres = await _context.Prescriptions
                            .Include(p => p.PrescriptionItems)
                            .FirstOrDefaultAsync(p => p.Id == presId && p.PatientId == patientId, ct);

                        if (pres == null)
                        {
                            return BillingResult<Bill>.Fail($"Prescription #{presId} was not found for this patient.");
                        }
                        if (pres.Status != PrescriptionStatus.Dispensed)
                        {
                            return BillingResult<Bill>.Fail($"Prescription #{presId} cannot be billed because it is not dispensed.");
                        }
                        if (pres.IsBilled || await _context.BillItems.AnyAsync(bi => bi.PrescriptionId == presId, ct))
                        {
                            return BillingResult<Bill>.Fail($"Prescription #{presId} has already been billed.");
                        }

                        // Authoritative server-side price from dispensed PrescriptionItems
                        var authoritativeTotal = Math.Round(pres.PrescriptionItems.Sum(pi => pi.EffectiveDispensedQuantity * pi.UnitPrice), 2);
                        if (authoritativeTotal <= 0)
                        {
                            return BillingResult<Bill>.Fail($"Prescription #{presId} has no billable items.");
                        }

                        resolvedItems.Add(new BillItem
                        {
                            Department = DepartmentType.Pharmacy,
                            Description = string.IsNullOrWhiteSpace(input.Description)
                                ? $"Prescription #{pres.Id} - {HospitalClock.ToHospitalLocal(pres.CreatedAt):MMM dd, yyyy}"
                                : input.Description.Trim(),
                            Amount = authoritativeTotal,
                            PrescriptionId = pres.Id
                        });
                        prescriptionsToMarkBilled.Add(pres);
                    }
                    else if (input.OperationId.HasValue)
                    {
                        var opId = input.OperationId.Value;
                        if (!seenOperationIds.Add(opId))
                        {
                            return BillingResult<Bill>.Fail($"Operation #{opId} is listed more than once.");
                        }

                        var op = await _context.Operations
                            .Include(o => o.Surgeon)
                            .Include(o => o.OperatingTheatre)
                            .FirstOrDefaultAsync(o => o.Id == opId && o.PatientId == patientId, ct);

                        if (op == null)
                        {
                            return BillingResult<Bill>.Fail($"Operation #{opId} was not found for this patient.");
                        }
                        if (op.Status == OperationStatus.Cancelled)
                        {
                            return BillingResult<Bill>.Fail($"Operation #{opId} was cancelled and cannot be billed.");
                        }
                        if (await _context.BillItems.AnyAsync(bi => bi.OperationId == opId, ct))
                        {
                            return BillingResult<Bill>.Fail($"Operation #{opId} has already been billed.");
                        }

                        // Authoritative server-side procedure fee
                        var authoritativeFee = Math.Round(op.ProcedureFee > 0 ? op.ProcedureFee : DefaultOperationFee, 2);
                        var theatreLabel = op.OperatingTheatre?.Code ?? op.OtRoom;

                        resolvedItems.Add(new BillItem
                        {
                            Department = DepartmentType.Operation,
                            Description = string.IsNullOrWhiteSpace(input.Description)
                                ? $"Surgical Procedure ({theatreLabel}) - Dr. {op.Surgeon?.FullName ?? "Surgeon"}"
                                : input.Description.Trim(),
                            Amount = authoritativeFee,
                            OperationId = op.Id
                        });
                    }
                    else if (input.BedTransferId.HasValue)
                    {
                        var transferId = input.BedTransferId.Value;
                        var transfer = await _context.BedTransfers
                            .Include(bt => bt.Bed)
                            .Include(bt => bt.Admission)
                            .FirstOrDefaultAsync(bt => bt.Id == transferId && bt.Admission.PatientId == patientId, ct);

                        if (transfer == null || transfer.Bed == null)
                        {
                            return BillingResult<Bill>.Fail($"Bed transfer #{transferId} was not found for this patient.");
                        }
                        if (admissionId.HasValue && transfer.AdmissionId != admissionId.Value)
                        {
                            return BillingResult<Bill>.Fail($"Bed transfer #{transferId} does not belong to Admission #{admissionId.Value}.");
                        }

                        DateTime fromUtc;
                        DateTime toUtc;
                        int days;
                        if (input.BilledFromDate.HasValue && input.BilledToDate.HasValue)
                        {
                            var fromLocal = HospitalClock.ToHospitalLocal(EnsureUtc(input.BilledFromDate.Value)).Date;
                            var toLocal = HospitalClock.ToHospitalLocal(EnsureUtc(input.BilledToDate.Value)).Date;
                            if (toLocal < fromLocal)
                            {
                                return BillingResult<Bill>.Fail($"Invalid billing date range for Bed {transfer.Bed.BedNumber}.");
                            }
                            days = (toLocal - fromLocal).Days + 1;
                            fromUtc = HospitalClock.GetStartOfDayUtc(fromLocal);
                            toUtc = HospitalClock.GetStartOfDayUtc(toLocal);
                        }
                        else
                        {
                            var fromLocal = HospitalClock.ToHospitalLocal(EnsureUtc(transfer.StartDate)).Date;
                            var toLocal = HospitalClock.ToHospitalLocal(EnsureUtc(transfer.EndDate ?? DateTime.UtcNow)).Date;
                            days = Math.Max(1, (toLocal - fromLocal).Days + 1);
                            fromUtc = HospitalClock.GetStartOfDayUtc(fromLocal);
                            toUtc = HospitalClock.GetStartOfDayUtc(toLocal);
                        }

                        // Authoritative server-side bed rate
                        var authoritativeRent = Math.Round(days * transfer.Bed.DailyRate, 2);
                        resolvedItems.Add(new BillItem
                        {
                            Department = DepartmentType.CabinRent,
                            Description = string.IsNullOrWhiteSpace(input.Description)
                                ? $"Bed {transfer.Bed.BedNumber} ({transfer.Bed.Category}) - {days} Day{(days == 1 ? "" : "s")}"
                                : input.Description.Trim(),
                            Amount = authoritativeRent,
                            BedTransferId = transfer.Id,
                            BilledFromDate = fromUtc,
                            BilledToDate = toUtc
                        });
                    }
                    else
                    {
                        if (input.Amount <= 0 || input.Amount > MaxLineItemAmount)
                        {
                            return BillingResult<Bill>.Fail("All billing line item amounts must be greater than zero.");
                        }
                        if (string.IsNullOrWhiteSpace(input.Description))
                        {
                            return BillingResult<Bill>.Fail("All billing line items require a description.");
                        }

                        resolvedItems.Add(new BillItem
                        {
                            Department = input.Department,
                            Description = input.Description.Trim(),
                            Amount = Math.Round(input.Amount, 2)
                        });
                    }
                }

                var subtotal = resolvedItems.Sum(i => i.Amount);
                if (discountAmount > subtotal)
                {
                    return BillingResult<Bill>.Fail($"Discount amount (৳{discountAmount:0.00}) cannot exceed the subtotal (৳{subtotal:0.00}).");
                }

                var now = DateTime.UtcNow;
                var bill = new Bill
                {
                    PatientId = patientId,
                    AdmissionId = admissionId,
                    DiscountAmount = Math.Round(discountAmount, 2),
                    DiscountApprovedById = discountAmount > 0 ? createdByUserId : null,
                    CreatedAt = now,
                    UpdatedAt = now,
                    BillItems = resolvedItems
                };

                bill.RecalculateTotals();
                _context.Bills.Add(bill);

                foreach (var pres in prescriptionsToMarkBilled)
                {
                    pres.IsBilled = true;
                    pres.UpdatedAt = now;
                }

                await _context.SaveChangesAsync(ct);
                await transaction.CommitAsync(ct);

                _logger.LogInformation("Bill #{BillId} created for Patient #{PatientId} (NetTotal: {NetTotal}, Items: {Count}, Discount: {Discount})",
                    bill.Id, bill.PatientId, bill.NetTotal, bill.BillItems.Count, bill.DiscountAmount);

                return BillingResult<Bill>.Ok(bill);
            }
            catch (DbUpdateException ex)
            {
                await transaction.RollbackAsync(ct);
                _logger.LogWarning(ex, "Database conflict creating bill for Patient #{PatientId}", patientId);
                return BillingResult<Bill>.Fail("One or more selected prescriptions or operations have already been billed. Please reload and try again.");
            }
            catch (Exception ex)
            {
                await transaction.RollbackAsync(ct);
                _logger.LogError(ex, "Unexpected error creating bill for Patient #{PatientId}", patientId);
                return BillingResult<Bill>.Fail("An error occurred while creating the bill. Changes have been rolled back.");
            }
        }

        public async Task<BillingResult<PaymentTransaction>> RecordPaymentAsync(
            int billId,
            decimal amount,
            string paymentMethod,
            int? processedByUserId,
            string? notes = null,
            string? externalTransactionId = null,
            CancellationToken ct = default)
        {
            if (amount <= 0)
            {
                return BillingResult<PaymentTransaction>.Fail("Payment amount must be greater than zero.");
            }

            await using var transaction = await _context.Database.BeginTransactionAsync(ct);
            try
            {
                var bill = await _context.Bills
                    .Include(b => b.BillItems)
                    .Include(b => b.PaymentTransactions)
                    .FirstOrDefaultAsync(b => b.Id == billId, ct);

                if (bill == null)
                {
                    await transaction.RollbackAsync(ct);
                    return BillingResult<PaymentTransaction>.NotFound();
                }

                var currentPaid = bill.PaymentTransactions.Sum(t => t.SignedAmount);
                var balanceDue = bill.NetTotal - currentPaid;

                if (balanceDue <= 0)
                {
                    await transaction.RollbackAsync(ct);
                    return BillingResult<PaymentTransaction>.Fail("This invoice has already been fully paid.");
                }

                if (amount > balanceDue)
                {
                    await transaction.RollbackAsync(ct);
                    return BillingResult<PaymentTransaction>.Fail($"Payment amount (৳{amount:0.00}) exceeds balance due (৳{balanceDue:0.00}).");
                }

                var tx = new PaymentTransaction
                {
                    BillId = bill.Id,
                    Amount = Math.Round(amount, 2),
                    PaymentMethod = string.IsNullOrWhiteSpace(paymentMethod) ? "Cash" : paymentMethod.Trim(),
                    TransactionId = string.IsNullOrWhiteSpace(externalTransactionId) ? null : externalTransactionId.Trim(),
                    ProcessedById = processedByUserId,
                    TransactionType = PaymentTransactionType.Payment,
                    TransactionDate = PaymentTransaction.TruncateToMicrosecondsUtc(DateTime.UtcNow),
                    Notes = string.IsNullOrWhiteSpace(notes) ? null : notes.Trim()
                };

                await _ledgerService.StampTransactionAsync(tx, ct);
                _context.PaymentTransactions.Add(tx);

                bill.UpdatedAt = DateTime.UtcNow;
                bill.RecalculateTotals();

                await _context.SaveChangesAsync(ct);
                await transaction.CommitAsync(ct);

                _logger.LogInformation("Recorded {Method} payment of {Amount} on Bill #{BillId} by User #{UserId}",
                    tx.PaymentMethod, tx.Amount, bill.Id, processedByUserId);

                return BillingResult<PaymentTransaction>.Ok(tx);
            }
            catch (DbUpdateConcurrencyException ex)
            {
                await transaction.RollbackAsync(ct);
                _logger.LogWarning(ex, "Concurrency conflict recording payment on Bill #{BillId}", billId);
                return BillingResult<PaymentTransaction>.ConcurrencyConflict("Another transaction or modification occurred concurrently on this bill. Please review the updated balance.");
            }
            catch (Exception ex)
            {
                await transaction.RollbackAsync(ct);
                _logger.LogError(ex, "Unexpected error recording payment on Bill #{BillId}", billId);
                return BillingResult<PaymentTransaction>.Fail("An error occurred while recording the payment transaction.");
            }
        }

        public async Task<BillingResult<PaymentTransaction>> IssueRefundOrReversalAsync(
            int billId,
            int referenceTransactionId,
            PaymentTransactionType type,
            decimal amount,
            string reason,
            int adminUserId,
            CancellationToken ct = default)
        {
            if (type == PaymentTransactionType.Payment)
            {
                return BillingResult<PaymentTransaction>.Fail("Invalid compensating transaction type. Use Refund or Reversal.");
            }

            if (amount <= 0)
            {
                return BillingResult<PaymentTransaction>.Fail("Refund/reversal amount must be greater than zero.");
            }

            if (string.IsNullOrWhiteSpace(reason))
            {
                return BillingResult<PaymentTransaction>.Fail("A reason is required for every refund or reversal.");
            }

            await using var transaction = await _context.Database.BeginTransactionAsync(ct);
            try
            {
                var bill = await _context.Bills
                    .Include(b => b.BillItems)
                    .Include(b => b.PaymentTransactions)
                    .FirstOrDefaultAsync(b => b.Id == billId, ct);

                if (bill == null)
                {
                    await transaction.RollbackAsync(ct);
                    return BillingResult<PaymentTransaction>.NotFound();
                }

                var originalTx = bill.PaymentTransactions
                    .FirstOrDefault(t => t.Id == referenceTransactionId);

                if (originalTx == null || originalTx.TransactionType != PaymentTransactionType.Payment)
                {
                    await transaction.RollbackAsync(ct);
                    return BillingResult<PaymentTransaction>.Fail("The specified original payment transaction was not found on this bill.");
                }

                var priorRefunded = bill.PaymentTransactions
                    .Where(t => t.ReferenceTransactionId == originalTx.Id && t.TransactionType != PaymentTransactionType.Payment)
                    .Sum(t => t.Amount);

                var refundableRemaining = originalTx.Amount - priorRefunded;
                if (refundableRemaining <= 0)
                {
                    await transaction.RollbackAsync(ct);
                    return BillingResult<PaymentTransaction>.Fail($"Payment #{originalTx.Id} has already been fully refunded or reversed.");
                }

                var roundedAmount = Math.Round(amount, 2);
                if (type == PaymentTransactionType.Reversal && (priorRefunded > 0 || roundedAmount != originalTx.Amount))
                {
                    await transaction.RollbackAsync(ct);
                    return BillingResult<PaymentTransaction>.Fail($"A reversal must match the full original payment amount (৳{originalTx.Amount:0.00}) with no prior partial refunds.");
                }

                if (roundedAmount > refundableRemaining)
                {
                    await transaction.RollbackAsync(ct);
                    return BillingResult<PaymentTransaction>.Fail($"Refund amount (৳{roundedAmount:0.00}) exceeds remaining refundable amount (৳{refundableRemaining:0.00}).");
                }

                var label = type == PaymentTransactionType.Reversal ? "REVERSAL" : "REFUND";
                var formattedNotes = $"[{label} of #{originalTx.Id}] {reason.Trim()}";
                if (formattedNotes.Length > 255)
                {
                    formattedNotes = formattedNotes[..255];
                }

                var compensatingTx = new PaymentTransaction
                {
                    BillId = bill.Id,
                    Amount = roundedAmount,
                    PaymentMethod = originalTx.PaymentMethod,
                    ProcessedById = adminUserId,
                    TransactionType = type,
                    ReferenceTransactionId = originalTx.Id,
                    TransactionDate = PaymentTransaction.TruncateToMicrosecondsUtc(DateTime.UtcNow),
                    Notes = formattedNotes
                };

                await _ledgerService.StampTransactionAsync(compensatingTx, ct);
                _context.PaymentTransactions.Add(compensatingTx);

                bill.UpdatedAt = DateTime.UtcNow;
                bill.RecalculateTotals();

                await _context.SaveChangesAsync(ct);
                await transaction.CommitAsync(ct);

                _logger.LogWarning("Admin #{AdminUserId} issued {Type} of {Amount} on Bill #{BillId} referencing Payment #{RefId}. Reason: {Reason}",
                    adminUserId, type, roundedAmount, bill.Id, originalTx.Id, reason.Trim());

                return BillingResult<PaymentTransaction>.Ok(compensatingTx);
            }
            catch (DbUpdateConcurrencyException ex)
            {
                await transaction.RollbackAsync(ct);
                _logger.LogWarning(ex, "Concurrency conflict issuing {Type} on Bill #{BillId}", type, billId);
                return BillingResult<PaymentTransaction>.ConcurrencyConflict("Another transaction occurred concurrently on this bill. Please reload and try again.");
            }
            catch (Exception ex)
            {
                await transaction.RollbackAsync(ct);
                _logger.LogError(ex, "Unexpected error issuing {Type} on Bill #{BillId}", type, billId);
                return BillingResult<PaymentTransaction>.Fail("An error occurred while issuing the refund/reversal transaction.");
            }
        }

        private static DateTime EnsureUtc(DateTime value)
        {
            return value.Kind switch
            {
                DateTimeKind.Utc => value,
                DateTimeKind.Local => value.ToUniversalTime(),
                _ => DateTime.SpecifyKind(value, DateTimeKind.Utc)
            };
        }
    }
}
