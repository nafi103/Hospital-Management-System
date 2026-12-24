using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using HospitalManagementSystem.Models;

namespace HospitalManagementSystem.Services
{
    public class PharmacyDispenseService : IPharmacyDispenseService
    {
        private readonly ApplicationDbContext _context;
        private readonly IClinicalAccessService _clinicalAccess;
        private readonly ILogger<PharmacyDispenseService> _logger;
        private readonly ILedgerIntegrityService _ledgerService;

        private static readonly HashSet<string> AllowedCounterPaymentMethods = new(StringComparer.OrdinalIgnoreCase)
        {
            "Cash", "Card", "bKash"
        };

        public PharmacyDispenseService(
            ApplicationDbContext context,
            IClinicalAccessService clinicalAccess,
            ILogger<PharmacyDispenseService> logger,
            ILedgerIntegrityService? ledgerService = null)
        {
            _context = context;
            _clinicalAccess = clinicalAccess;
            _logger = logger;
            _ledgerService = ledgerService ?? new LedgerIntegrityService(context, Microsoft.Extensions.Logging.Abstractions.NullLogger<LedgerIntegrityService>.Instance);
        }

        private bool IsNpgsql => _context.Database.ProviderName?.Contains("Npgsql", StringComparison.OrdinalIgnoreCase) == true;
        private bool IsRelational => _context.Database.IsRelational();

        public async Task<PharmacyResult<Prescription>> DispenseAsync(
            int prescriptionId,
            int? pharmacistUserId,
            IReadOnlyDictionary<int, int>? customDispenseQuantities = null,
            PharmacyCounterPayment? counterPayment = null,
            CancellationToken ct = default)
        {
            string? normalizedPaymentMethod = null;
            if (counterPayment != null)
            {
                var trimmedMethod = counterPayment.PaymentMethod?.Trim() ?? string.Empty;
                if (!AllowedCounterPaymentMethods.Contains(trimmedMethod))
                {
                    return PharmacyResult<Prescription>.Fail("Invalid pharmacy counter payment method. Use Cash, Card, or bKash.");
                }
                normalizedPaymentMethod = trimmedMethod.Equals("bkash", StringComparison.OrdinalIgnoreCase)
                    ? "bKash"
                    : char.ToUpperInvariant(trimmedMethod[0]) + trimmedMethod[1..].ToLowerInvariant();
            }

            await using var transaction = await _context.Database.BeginTransactionAsync(ct);
            try
            {
                var nowUtc = DateTime.UtcNow;
                var today = HospitalClock.Today;

                // Load items up front so custom dispense quantities are validated cleanly before status transition
                var items = await _context.PrescriptionItems
                    .Include(pi => pi.Medicine)
                    .Where(pi => pi.PrescriptionId == prescriptionId)
                    .OrderBy(pi => pi.MedicineId) // consistent lock ordering avoids deadlocks
                    .ToListAsync(ct);

                var targetQuantities = new Dictionary<int, int>(items.Count);
                int totalToDispense = 0;
                foreach (var item in items)
                {
                    var medName = item.Medicine?.Name ?? $"Medicine #{item.MedicineId}";
                    int targetQty;
                    if (customDispenseQuantities == null)
                    {
                        targetQty = item.Quantity;
                    }
                    else
                    {
                        targetQty = customDispenseQuantities.TryGetValue(item.Id, out var requested) ? requested : 0;
                        if (targetQty < 0 || targetQty > item.Quantity)
                        {
                            await transaction.RollbackAsync(ct);
                            return PharmacyResult<Prescription>.Fail(
                                $"Dispensed quantity for {medName} must be between 0 and {item.Quantity} (prescribed).");
                        }
                    }

                    targetQuantities[item.Id] = targetQty;
                    totalToDispense += targetQty;
                }

                if (customDispenseQuantities != null && items.Count > 0 && totalToDispense <= 0)
                {
                    await transaction.RollbackAsync(ct);
                    return PharmacyResult<Prescription>.Fail(
                        "Select at least one medicine with quantity greater than 0 to dispense.");
                }

                // 1. Atomic status transition PendingPharmacy -> Dispensed (guards double-dispense races)
                var markBilled = counterPayment != null;
                Prescription? prescription;
                if (IsRelational)
                {
                    var rowsAffected = await _context.Prescriptions
                        .Where(p => p.Id == prescriptionId && p.Status == PrescriptionStatus.PendingPharmacy)
                        .ExecuteUpdateAsync(s => s
                            .SetProperty(p => p.Status, PrescriptionStatus.Dispensed)
                            .SetProperty(p => p.IsBilled, p => markBilled ? true : p.IsBilled)
                            .SetProperty(p => p.DispensedById, pharmacistUserId)
                            .SetProperty(p => p.DispensedAt, nowUtc)
                            .SetProperty(p => p.UpdatedAt, nowUtc), ct);

                    if (rowsAffected == 0)
                    {
                        await transaction.RollbackAsync(ct);
                        var existing = await _context.Prescriptions.AsNoTracking().FirstOrDefaultAsync(p => p.Id == prescriptionId, ct);
                        return BuildNonPendingResult(existing);
                    }

                    prescription = await _context.Prescriptions.FirstOrDefaultAsync(p => p.Id == prescriptionId, ct);
                }
                else
                {
                    prescription = await _context.Prescriptions.FirstOrDefaultAsync(p => p.Id == prescriptionId, ct);
                    if (prescription == null || prescription.Status != PrescriptionStatus.PendingPharmacy)
                    {
                        await transaction.RollbackAsync(ct);
                        return BuildNonPendingResult(prescription);
                    }
                }

                // 2. Unified FEFO batch allocation + stock decrement (skipped items keep DispensedQuantity = 0)
                var medicineDeltas = new Dictionary<int, (int Qty, string Name)>();
                foreach (var item in items)
                {
                    var targetQty = targetQuantities[item.Id];
                    item.DispensedQuantity = targetQty;

                    if (targetQty == 0)
                    {
                        continue; // Patient opted out of this medicine (e.g. already has it at home)
                    }

                    var medicine = item.Medicine ?? await _context.Medicines.FindAsync(new object[] { item.MedicineId }, ct);
                    var medName = medicine?.Name ?? $"Medicine #{item.MedicineId}";

                    // Lock batches FOR UPDATE on PostgreSQL to prevent FEFO lost updates
                    List<MedicineBatch> batches;
                    if (IsNpgsql)
                    {
                        batches = await _context.MedicineBatches
                            .FromSqlRaw(
                                "SELECT \"Id\", \"MedicineId\", \"BatchNumber\", \"ExpiryDate\", \"QuantityRemaining\", \"InitialQuantity\", \"CreatedAt\", \"UpdatedAt\", xmin FROM \"MedicineBatches\" WHERE \"MedicineId\" = {0} AND \"QuantityRemaining\" > 0 ORDER BY \"ExpiryDate\", \"Id\" FOR UPDATE",
                                item.MedicineId)
                            .ToListAsync(ct);
                    }
                    else
                    {
                        batches = await _context.MedicineBatches
                            .Where(b => b.MedicineId == item.MedicineId && b.QuantityRemaining > 0)
                            .OrderBy(b => b.ExpiryDate)
                            .ThenBy(b => b.Id)
                            .ToListAsync(ct);
                    }

                    if (batches.Count > 0)
                    {
                        var nonExpiredBatches = batches
                            .Where(b => HospitalClock.ToHospitalLocal(b.ExpiryDate).Date > today)
                            .ToList();

                        var nonExpiredStock = nonExpiredBatches.Sum(b => b.QuantityRemaining);
                        if (nonExpiredStock < targetQty)
                        {
                            await transaction.RollbackAsync(ct);
                            return PharmacyResult<Prescription>.Fail(
                                $"FEFO Inventory Lock: Cannot dispense {medName}. Non-expired batch stock is {nonExpiredStock}, but {targetQty} was requested. Expired batches are blocked from dispensing.");
                        }

                        var needed = targetQty;
                        foreach (var batch in nonExpiredBatches)
                        {
                            var deduct = Math.Min(needed, batch.QuantityRemaining);
                            batch.QuantityRemaining -= deduct;
                            batch.UpdatedAt = nowUtc;
                            needed -= deduct;
                            if (needed == 0) break;
                        }
                    }

                    if (medicine == null || medicine.StockQuantity < targetQty)
                    {
                        await transaction.RollbackAsync(ct);
                        var currentStock = medicine?.StockQuantity ?? 0;
                        return PharmacyResult<Prescription>.Fail(
                            $"Insufficient stock for {medName}. Requested: {targetQty}, Available: {currentStock}. Dispensing cancelled.");
                    }

                    if (medicineDeltas.TryGetValue(item.MedicineId, out var existingDelta))
                    {
                        medicineDeltas[item.MedicineId] = (existingDelta.Qty + targetQty, medName);
                    }
                    else
                    {
                        medicineDeltas[item.MedicineId] = (targetQty, medName);
                    }
                }

                // 3. Apply stock decrements atomically (relational) or on tracked entities (InMemory)
                if (IsRelational)
                {
                    await _context.SaveChangesAsync(ct); // persists DispensedQuantity & locked FEFO batch deductions with xmin safety

                    foreach (var (medId, info) in medicineDeltas)
                    {
                        var updated = await _context.Medicines
                            .Where(m => m.Id == medId && m.StockQuantity >= info.Qty)
                            .ExecuteUpdateAsync(m => m
                                .SetProperty(x => x.StockQuantity, x => x.StockQuantity - info.Qty)
                                .SetProperty(x => x.UpdatedAt, nowUtc), ct);

                        if (updated == 0)
                        {
                            await transaction.RollbackAsync(ct);
                            var currentStock = await _context.Medicines
                                .Where(m => m.Id == medId)
                                .Select(m => m.StockQuantity)
                                .FirstOrDefaultAsync(ct);
                            return PharmacyResult<Prescription>.Fail(
                                $"Insufficient stock for {info.Name}. Requested: {info.Qty}, Available: {currentStock}. Dispensing cancelled.");
                        }
                    }
                }
                else
                {
                    prescription!.Status = PrescriptionStatus.Dispensed;
                    if (markBilled)
                    {
                        prescription.IsBilled = true;
                    }
                    prescription.DispensedById = pharmacistUserId;
                    prescription.DispensedAt = nowUtc;
                    prescription.UpdatedAt = nowUtc;

                    foreach (var (medId, info) in medicineDeltas)
                    {
                        var med = await _context.Medicines.FindAsync(new object[] { medId }, ct);
                        if (med != null)
                        {
                            med.StockQuantity -= info.Qty;
                            med.UpdatedAt = nowUtc;
                        }
                    }

                    await _context.SaveChangesAsync(ct);
                }

                // 4. Optional Pharmacy Counter POS: create Paid Bill + hash-chained PaymentTransaction atomically
                if (counterPayment != null && normalizedPaymentMethod != null)
                {
                    var billTotal = Math.Round(items.Sum(i => i.EffectiveDispensedQuantity * i.UnitPrice), 2);
                    if (billTotal > 0m)
                    {
                        var isPartialFulfillment = items.Any(i => i.DispensedQuantity.HasValue && i.DispensedQuantity.Value < i.Quantity);
                        var bill = new Bill
                        {
                            PatientId = prescription!.PatientId,
                            AdmissionId = null,
                            SubtotalAmount = billTotal,
                            DiscountAmount = 0m,
                            NetTotal = billTotal,
                            PaidAmount = billTotal,
                            Status = BillStatus.Paid,
                            CreatedAt = nowUtc,
                            UpdatedAt = nowUtc,
                            BillItems = new List<BillItem>
                            {
                                new BillItem
                                {
                                    Department = DepartmentType.Pharmacy,
                                    Description = isPartialFulfillment
                                        ? $"Pharmacy Counter Sale (Partial) — Prescription #{prescription.Id}"
                                        : $"Pharmacy Counter Sale — Prescription #{prescription.Id}",
                                    Amount = billTotal,
                                    PrescriptionId = prescription.Id
                                }
                            }
                        };
                        _context.Bills.Add(bill);
                        await _context.SaveChangesAsync(ct); // obtain Bill.Id before hashing PaymentTransaction

                        var refCode = string.IsNullOrWhiteSpace(counterPayment.ExternalTransactionId)
                            ? $"PHARM-{normalizedPaymentMethod.ToUpperInvariant()}-{Guid.NewGuid().ToString("N")[..8].ToUpperInvariant()}"
                            : counterPayment.ExternalTransactionId.Trim();

                        var tx = new PaymentTransaction
                        {
                            BillId = bill.Id,
                            Amount = billTotal,
                            PaymentMethod = normalizedPaymentMethod,
                            TransactionId = refCode,
                            ProcessedById = pharmacistUserId,
                            TransactionDate = PaymentTransaction.TruncateToMicrosecondsUtc(nowUtc),
                            TransactionType = PaymentTransactionType.Payment,
                            Notes = string.IsNullOrWhiteSpace(counterPayment.Notes)
                                ? $"Pharmacy counter POS payment (Prescription #{prescription.Id})"
                                : counterPayment.Notes.Trim()
                        };

                        await _ledgerService.StampTransactionAsync(tx, ct);
                        _context.PaymentTransactions.Add(tx);
                        await _context.SaveChangesAsync(ct);

                        _logger.LogInformation("Pharmacy Counter POS Bill #{BillId} (৳{Amount:0.00}, {Method}) settled atomically for Prescription #{PrescriptionId}.",
                            bill.Id, billTotal, normalizedPaymentMethod, prescriptionId);
                    }
                }

                await transaction.CommitAsync(ct);
                _logger.LogInformation("Prescription #{PrescriptionId} dispensed by Pharmacist #{PharmacistId} ({TotalUnits} units across {DispensedCount}/{ItemCount} line items).",
                    prescriptionId, pharmacistUserId, totalToDispense, medicineDeltas.Count, items.Count);

                return PharmacyResult<Prescription>.Ok(prescription!);
            }
            catch (DbUpdateConcurrencyException ex)
            {
                await transaction.RollbackAsync(ct);
                _logger.LogWarning(ex, "Concurrency conflict dispensing Prescription #{PrescriptionId}", prescriptionId);
                return PharmacyResult<Prescription>.ConcurrencyConflict("Stock or prescription status changed concurrently. Please reload and try again.");
            }
            catch (Exception ex)
            {
                await transaction.RollbackAsync(ct);
                _logger.LogError(ex, "Unexpected error dispensing Prescription #{PrescriptionId}", prescriptionId);
                return PharmacyResult<Prescription>.Fail("An error occurred while dispensing medications.");
            }
        }

        public async Task<PharmacyResult<Prescription>> CancelAsync(
            int prescriptionId,
            ClaimsPrincipal user,
            string? reason,
            CancellationToken ct = default)
        {
            var userIdClaim = user.FindFirst("UserId")?.Value;
            int.TryParse(userIdClaim, out int currentUserId);
            var isAdmin = user.IsInRole("Admin");

            var existing = await _context.Prescriptions.AsNoTracking().FirstOrDefaultAsync(p => p.Id == prescriptionId, ct);
            if (existing == null) return PharmacyResult<Prescription>.NotFound();

            if (!isAdmin && existing.DoctorId != currentUserId)
            {
                return PharmacyResult<Prescription>.Forbidden("Only the prescribing physician or an administrator can cancel this prescription.");
            }

            if (existing.Status != PrescriptionStatus.PendingPharmacy)
            {
                return PharmacyResult<Prescription>.Fail($"Cannot cancel a prescription with status '{existing.Status}'. Only pending prescriptions can be cancelled.");
            }

            var finalReason = string.IsNullOrWhiteSpace(reason) ? "Cancelled by physician" : reason.Trim();
            var nowUtc = DateTime.UtcNow;

            try
            {
                if (IsRelational)
                {
                    var rows = await _context.Prescriptions
                        .Where(p => p.Id == prescriptionId && p.Status == PrescriptionStatus.PendingPharmacy)
                        .ExecuteUpdateAsync(s => s
                            .SetProperty(p => p.Status, PrescriptionStatus.Cancelled)
                            .SetProperty(p => p.DiscontinuationReason, finalReason)
                            .SetProperty(p => p.DiscontinuedById, currentUserId > 0 ? currentUserId : (int?)null)
                            .SetProperty(p => p.DiscontinuedAt, nowUtc)
                            .SetProperty(p => p.UpdatedAt, nowUtc), ct);

                    if (rows == 0)
                    {
                        var latest = await _context.Prescriptions.AsNoTracking().FirstOrDefaultAsync(p => p.Id == prescriptionId, ct);
                        return PharmacyResult<Prescription>.ConcurrencyConflict(
                            $"Cannot cancel prescription because its status changed concurrently to '{latest?.Status}'.");
                    }

                    var updated = await _context.Prescriptions.AsNoTracking().FirstAsync(p => p.Id == prescriptionId, ct);
                    return PharmacyResult<Prescription>.Ok(updated);
                }

                var tracked = await _context.Prescriptions.FirstAsync(p => p.Id == prescriptionId, ct);
                if (tracked.Status != PrescriptionStatus.PendingPharmacy)
                {
                    return PharmacyResult<Prescription>.Fail($"Cannot cancel a prescription with status '{tracked.Status}'. Only pending prescriptions can be cancelled.");
                }
                tracked.Status = PrescriptionStatus.Cancelled;
                tracked.DiscontinuationReason = finalReason;
                tracked.DiscontinuedById = currentUserId > 0 ? currentUserId : null;
                tracked.DiscontinuedAt = nowUtc;
                tracked.UpdatedAt = nowUtc;
                await _context.SaveChangesAsync(ct);

                _logger.LogInformation("Prescription #{PrescriptionId} cancelled by User #{UserId}.", prescriptionId, currentUserId);
                return PharmacyResult<Prescription>.Ok(tracked);
            }
            catch (DbUpdateConcurrencyException ex)
            {
                _logger.LogWarning(ex, "Concurrency conflict cancelling Prescription #{PrescriptionId}", prescriptionId);
                return PharmacyResult<Prescription>.ConcurrencyConflict("Prescription status changed concurrently. Please reload and try again.");
            }
        }

        public async Task<PharmacyResult<Prescription>> DiscontinueAsync(
            int prescriptionId,
            ClaimsPrincipal user,
            string? reason,
            CancellationToken ct = default)
        {
            var userIdClaim = user.FindFirst("UserId")?.Value;
            int.TryParse(userIdClaim, out int currentUserId);
            var isAdmin = user.IsInRole("Admin");

            var existing = await _context.Prescriptions.AsNoTracking().FirstOrDefaultAsync(p => p.Id == prescriptionId, ct);
            if (existing == null) return PharmacyResult<Prescription>.NotFound();

            // Care-team authorization: only Admin, prescribing doctor, or a doctor with a care relationship to the patient
            if (!isAdmin && existing.DoctorId != currentUserId && !await _clinicalAccess.CanAccessPatientAsync(user, existing.PatientId, ct))
            {
                _logger.LogWarning("Unauthorized Discontinue attempt on Prescription #{PrescriptionId} (Patient #{PatientId}) by User #{UserId}",
                    prescriptionId, existing.PatientId, currentUserId);
                return PharmacyResult<Prescription>.Forbidden("Only a physician on this patient's care team or an administrator can discontinue this prescription.");
            }

            if (existing.Status != PrescriptionStatus.Dispensed)
            {
                return PharmacyResult<Prescription>.Fail($"Only dispensed prescriptions can be discontinued. Current status: '{existing.Status}'.");
            }

            var finalReason = string.IsNullOrWhiteSpace(reason) ? "Discontinued by physician" : reason.Trim();
            var nowUtc = DateTime.UtcNow;

            try
            {
                if (IsRelational)
                {
                    var rows = await _context.Prescriptions
                        .Where(p => p.Id == prescriptionId && p.Status == PrescriptionStatus.Dispensed)
                        .ExecuteUpdateAsync(s => s
                            .SetProperty(p => p.Status, PrescriptionStatus.Discontinued)
                            .SetProperty(p => p.DiscontinuationReason, finalReason)
                            .SetProperty(p => p.DiscontinuedById, currentUserId > 0 ? currentUserId : (int?)null)
                            .SetProperty(p => p.DiscontinuedAt, nowUtc)
                            .SetProperty(p => p.UpdatedAt, nowUtc), ct);

                    if (rows == 0)
                    {
                        var latest = await _context.Prescriptions.AsNoTracking().FirstOrDefaultAsync(p => p.Id == prescriptionId, ct);
                        return PharmacyResult<Prescription>.ConcurrencyConflict(
                            $"Cannot discontinue prescription because its status changed concurrently to '{latest?.Status}'.");
                    }

                    var updated = await _context.Prescriptions.AsNoTracking().FirstAsync(p => p.Id == prescriptionId, ct);
                    return PharmacyResult<Prescription>.Ok(updated);
                }

                var tracked = await _context.Prescriptions.FirstAsync(p => p.Id == prescriptionId, ct);
                if (tracked.Status != PrescriptionStatus.Dispensed)
                {
                    return PharmacyResult<Prescription>.Fail($"Only dispensed prescriptions can be discontinued. Current status: '{tracked.Status}'.");
                }
                tracked.Status = PrescriptionStatus.Discontinued;
                tracked.DiscontinuationReason = finalReason;
                tracked.DiscontinuedById = currentUserId > 0 ? currentUserId : null;
                tracked.DiscontinuedAt = nowUtc;
                tracked.UpdatedAt = nowUtc;
                await _context.SaveChangesAsync(ct);

                _logger.LogInformation("Prescription #{PrescriptionId} discontinued by User #{UserId}.", prescriptionId, currentUserId);
                return PharmacyResult<Prescription>.Ok(tracked);
            }
            catch (DbUpdateConcurrencyException ex)
            {
                _logger.LogWarning(ex, "Concurrency conflict discontinuing Prescription #{PrescriptionId}", prescriptionId);
                return PharmacyResult<Prescription>.ConcurrencyConflict("Prescription status changed concurrently. Please reload and try again.");
            }
        }

        public async Task<PharmacyResult<MedicineBatch>> ReceiveBatchAsync(
            int medicineId,
            string batchNumber,
            DateTime expiryDate,
            int quantity,
            CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(batchNumber))
            {
                return PharmacyResult<MedicineBatch>.Fail("Batch number is required.");
            }
            if (quantity <= 0)
            {
                return PharmacyResult<MedicineBatch>.Fail("Received batch quantity must be greater than zero.");
            }

            var expiryUtc = expiryDate.Kind == DateTimeKind.Utc
                ? expiryDate
                : DateTime.SpecifyKind(expiryDate.Date, DateTimeKind.Utc);

            if (HospitalClock.ToHospitalLocal(expiryUtc).Date <= HospitalClock.Today)
            {
                return PharmacyResult<MedicineBatch>.Fail("Cannot receive a batch that is already expired or expires today.");
            }

            var trimmedBatch = batchNumber.Trim();

            await using var transaction = await _context.Database.BeginTransactionAsync(ct);
            try
            {
                var medicine = await _context.Medicines.FirstOrDefaultAsync(m => m.Id == medicineId, ct);
                if (medicine == null)
                {
                    await transaction.RollbackAsync(ct);
                    return PharmacyResult<MedicineBatch>.NotFound("Medicine not found.");
                }

                var duplicate = await _context.MedicineBatches
                    .AnyAsync(b => b.MedicineId == medicineId && b.BatchNumber == trimmedBatch, ct);
                if (duplicate)
                {
                    await transaction.RollbackAsync(ct);
                    return PharmacyResult<MedicineBatch>.Fail($"Batch '{trimmedBatch}' already exists for {medicine.Name}.");
                }

                var nowUtc = DateTime.UtcNow;
                var batch = new MedicineBatch
                {
                    MedicineId = medicineId,
                    BatchNumber = trimmedBatch,
                    ExpiryDate = expiryUtc,
                    InitialQuantity = quantity,
                    QuantityRemaining = quantity,
                    CreatedAt = nowUtc,
                    UpdatedAt = nowUtc
                };

                _context.MedicineBatches.Add(batch);
                medicine.StockQuantity += quantity;
                medicine.UpdatedAt = nowUtc;

                await _context.SaveChangesAsync(ct);
                await transaction.CommitAsync(ct);

                _logger.LogInformation("Received batch {BatchNumber} (+{Qty}) for Medicine #{MedicineId}. New stock: {Stock}",
                    trimmedBatch, quantity, medicineId, medicine.StockQuantity);
                return PharmacyResult<MedicineBatch>.Ok(batch);
            }
            catch (DbUpdateException ex)
            {
                await transaction.RollbackAsync(ct);
                _logger.LogWarning(ex, "Conflict receiving batch {BatchNumber} for Medicine #{MedicineId}", trimmedBatch, medicineId);
                return PharmacyResult<MedicineBatch>.Fail($"Batch '{trimmedBatch}' could not be saved (it may already exist).");
            }
        }

        public async Task<PharmacyResult<MedicineBatch>> AdjustBatchAsync(
            int batchId,
            int newQuantityRemaining,
            string reason,
            CancellationToken ct = default)
        {
            if (newQuantityRemaining < 0)
            {
                return PharmacyResult<MedicineBatch>.Fail("Adjusted quantity cannot be negative.");
            }
            if (string.IsNullOrWhiteSpace(reason))
            {
                return PharmacyResult<MedicineBatch>.Fail("A reason is required for stock adjustments.");
            }

            await using var transaction = await _context.Database.BeginTransactionAsync(ct);
            try
            {
                var batch = await _context.MedicineBatches
                    .Include(b => b.Medicine)
                    .FirstOrDefaultAsync(b => b.Id == batchId, ct);

                if (batch == null || batch.Medicine == null)
                {
                    await transaction.RollbackAsync(ct);
                    return PharmacyResult<MedicineBatch>.NotFound("Batch not found.");
                }

                if (newQuantityRemaining > batch.InitialQuantity)
                {
                    await transaction.RollbackAsync(ct);
                    return PharmacyResult<MedicineBatch>.Fail(
                        $"Adjusted quantity ({newQuantityRemaining}) cannot exceed the batch's initial received quantity ({batch.InitialQuantity}). Receive a new batch instead.");
                }

                var delta = newQuantityRemaining - batch.QuantityRemaining;
                var nowUtc = DateTime.UtcNow;

                batch.QuantityRemaining = newQuantityRemaining;
                batch.UpdatedAt = nowUtc;
                batch.Medicine.StockQuantity = Math.Max(0, batch.Medicine.StockQuantity + delta);
                batch.Medicine.UpdatedAt = nowUtc;

                await _context.SaveChangesAsync(ct);
                await transaction.CommitAsync(ct);

                _logger.LogWarning("Batch {BatchNumber} (#{BatchId}) adjusted by {Delta} (remaining: {Remaining}). Reason: {Reason}",
                    batch.BatchNumber, batch.Id, delta, newQuantityRemaining, reason.Trim());

                return PharmacyResult<MedicineBatch>.Ok(batch);
            }
            catch (DbUpdateConcurrencyException ex)
            {
                await transaction.RollbackAsync(ct);
                _logger.LogWarning(ex, "Concurrency conflict adjusting Batch #{BatchId}", batchId);
                return PharmacyResult<MedicineBatch>.ConcurrencyConflict("Batch quantity changed concurrently. Please reload and try again.");
            }
        }

        private static PharmacyResult<Prescription> BuildNonPendingResult(Prescription? existing)
        {
            if (existing == null)
            {
                return PharmacyResult<Prescription>.NotFound();
            }

            return existing.Status switch
            {
                PrescriptionStatus.Dispensed => PharmacyResult<Prescription>.Fail("This prescription has already been dispensed."),
                PrescriptionStatus.Cancelled => PharmacyResult<Prescription>.Fail("This prescription was cancelled by the physician and cannot be dispensed."),
                PrescriptionStatus.Discontinued => PharmacyResult<Prescription>.Fail("This prescription was discontinued and cannot be dispensed."),
                _ => PharmacyResult<Prescription>.Fail("Prescription is not ready for pharmacy fulfillment.")
            };
        }
    }
}
