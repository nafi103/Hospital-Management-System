using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using HospitalManagementSystem.Models;
using HospitalManagementSystem.Models.ViewModels;
using HospitalManagementSystem.Services;

namespace HospitalManagementSystem.Controllers
{
    [Authorize(Roles = "Pharmacist,Admin")]
    public class PharmacyDashboardController : Controller
    {
        private readonly ApplicationDbContext _context;

        public PharmacyDashboardController(ApplicationDbContext context)
        {
            _context = context;
        }

        // GET: /PharmacyDashboard
        public async Task<IActionResult> Index(
            string range = "30d",
            DateTime? from = null,
            DateTime? to = null,
            string status = "all")
        {
            var todayLocal = HospitalClock.Today;
            DateTime fromLocal;
            DateTime toLocal;
            string activeRange;

            if (from.HasValue || to.HasValue)
            {
                fromLocal = (from ?? todayLocal.AddDays(-29)).Date;
                toLocal = (to ?? todayLocal).Date;
                if (toLocal < fromLocal) (fromLocal, toLocal) = (toLocal, fromLocal);
                if ((toLocal - fromLocal).TotalDays > 366)
                {
                    fromLocal = toLocal.AddDays(-366);
                }
                activeRange = "custom";
            }
            else
            {
                activeRange = (range ?? "30d").Trim().ToLowerInvariant();
                toLocal = todayLocal;
                fromLocal = activeRange switch
                {
                    "today" => todayLocal,
                    "7d" => todayLocal.AddDays(-6),
                    "all" => new DateTime(2020, 1, 1),
                    _ => todayLocal.AddDays(-29)
                };
                if (activeRange != "today" && activeRange != "7d" && activeRange != "all")
                {
                    activeRange = "30d";
                }
            }

            var fromUtc = HospitalClock.GetStartOfDayUtc(fromLocal);
            var toExclusiveUtc = HospitalClock.GetEndOfDayUtc(toLocal);
            var todayStartUtc = HospitalClock.GetStartOfDayUtc(todayLocal);
            var todayEndUtc = HospitalClock.GetEndOfDayUtc(todayLocal);

            // 1. Load dispensed prescriptions in range (and today's pulse)
            var dispensedQuery = _context.Prescriptions
                .AsNoTracking()
                .AsSplitQuery()
                .Include(p => p.Patient)
                .Include(p => p.Doctor)
                .Include(p => p.DispensedBy)
                .Include(p => p.PrescriptionItems)
                    .ThenInclude(pi => pi.Medicine)
                .Where(p => p.Status == PrescriptionStatus.Dispensed);

            var dispensedInRange = activeRange == "all"
                ? await dispensedQuery
                    .OrderByDescending(p => p.DispensedAt ?? p.UpdatedAt)
                    .ToListAsync()
                : await dispensedQuery
                    .Where(p => (p.DispensedAt ?? p.UpdatedAt) >= fromUtc && (p.DispensedAt ?? p.UpdatedAt) < toExclusiveUtc)
                    .OrderByDescending(p => p.DispensedAt ?? p.UpdatedAt)
                    .ToListAsync();

            // Today's quick pulse (reuse in-memory if already covered, else lightweight query)
            List<Prescription> todayDispensed;
            if (fromUtc <= todayStartUtc && toExclusiveUtc >= todayEndUtc)
            {
                todayDispensed = dispensedInRange
                    .Where(p => (p.DispensedAt ?? p.UpdatedAt) >= todayStartUtc && (p.DispensedAt ?? p.UpdatedAt) < todayEndUtc)
                    .ToList();
            }
            else
            {
                todayDispensed = await _context.Prescriptions
                    .AsNoTracking()
                    .Include(p => p.PrescriptionItems)
                    .Where(p => p.Status == PrescriptionStatus.Dispensed
                        && (p.DispensedAt ?? p.UpdatedAt) >= todayStartUtc
                        && (p.DispensedAt ?? p.UpdatedAt) < todayEndUtc)
                    .ToListAsync();
            }

            // 2. Batch-resolve linked Bills & PaymentTransactions (no N+1)
            var rxIds = dispensedInRange.Select(p => p.Id).ToList();
            var typedBillMap = rxIds.Count == 0
                ? new Dictionary<int, Bill>()
                : (await _context.BillItems
                    .AsNoTracking()
                    .Include(bi => bi.Bill)
                        .ThenInclude(b => b!.PaymentTransactions)
                    .Where(bi => bi.PrescriptionId.HasValue && rxIds.Contains(bi.PrescriptionId.Value) && bi.Bill != null)
                    .ToListAsync())
                .GroupBy(bi => bi.PrescriptionId!.Value)
                .ToDictionary(g => g.Key, g => g.OrderByDescending(x => x.Bill!.CreatedAt).First().Bill!);

            // Fallback lookup for legacy/demo-seeded IsBilled prescriptions whose BillItem had PrescriptionId == null
            var legacyBilledPatientIds = dispensedInRange
                .Where(p => p.IsBilled && !typedBillMap.ContainsKey(p.Id))
                .Select(p => p.PatientId)
                .Distinct()
                .ToList();

            var legacyPatientPharmacyBills = legacyBilledPatientIds.Count == 0
                ? new Dictionary<int, Bill>()
                : (await _context.Bills
                    .AsNoTracking()
                    .AsSplitQuery()
                    .Include(b => b.PaymentTransactions)
                    .Include(b => b.BillItems)
                    .Where(b => legacyBilledPatientIds.Contains(b.PatientId)
                        && b.BillItems.Any(bi => bi.Department == DepartmentType.Pharmacy))
                    .ToListAsync())
                .GroupBy(b => b.PatientId)
                .ToDictionary(g => g.Key, g => g.OrderByDescending(b => b.CreatedAt).First());

            var model = new PharmacyDashboardViewModel
            {
                ActiveRange = activeRange,
                StatusFilter = (status ?? "all").Trim().ToLowerInvariant(),
                FromDateLocal = fromLocal,
                ToDateLocal = toLocal,
                TodayDispensedCount = todayDispensed.Count,
                TodaySalesAmount = Math.Round(todayDispensed.Sum(p => p.PrescriptionItems.Sum(i => i.EffectiveDispensedQuantity * i.UnitPrice)), 2)
            };

            var allRows = new List<PharmacySalesRowViewModel>(dispensedInRange.Count);
            var methodTotals = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
            var medAggregates = new Dictionary<string, (int Units, decimal Revenue)>(StringComparer.OrdinalIgnoreCase);

            foreach (var rx in dispensedInRange)
            {
                var prescribedUnits = rx.PrescriptionItems.Sum(i => i.Quantity);
                var dispensedUnits = rx.PrescriptionItems.Sum(i => i.EffectiveDispensedQuantity);
                var prescribedAmount = Math.Round(rx.PrescriptionItems.Sum(i => i.Quantity * i.UnitPrice), 2);
                var salesAmount = Math.Round(rx.PrescriptionItems.Sum(i => i.EffectiveDispensedQuantity * i.UnitPrice), 2);

                foreach (var item in rx.PrescriptionItems)
                {
                    var effQty = item.EffectiveDispensedQuantity;
                    if (effQty <= 0) continue;
                    var medName = item.Medicine?.Name ?? $"Medicine #{item.MedicineId}";
                    var lineRev = Math.Round(effQty * item.UnitPrice, 2);
                    if (medAggregates.TryGetValue(medName, out var existing))
                    {
                        medAggregates[medName] = (existing.Units + effQty, existing.Revenue + lineRev);
                    }
                    else
                    {
                        medAggregates[medName] = (effQty, lineRev);
                    }
                }

                Bill? linkedBill = null;
                if (!typedBillMap.TryGetValue(rx.Id, out linkedBill) && rx.IsBilled)
                {
                    legacyPatientPharmacyBills.TryGetValue(rx.PatientId, out linkedBill);
                }

                PharmacyPaymentState paymentState;
                decimal paidPortion = 0m;
                decimal duePortion = salesAmount;
                string? primaryMethod = null;

                if (linkedBill != null)
                {
                    var netPaid = Math.Max(0m, linkedBill.PaymentTransactions.Sum(t => t.SignedAmount));
                    primaryMethod = linkedBill.PaymentTransactions
                        .Where(t => t.TransactionType == PaymentTransactionType.Payment)
                        .OrderByDescending(t => t.TransactionDate)
                        .Select(t => t.PaymentMethod)
                        .FirstOrDefault();

                    if (linkedBill.Status == BillStatus.Paid || (linkedBill.NetTotal > 0m && netPaid >= linkedBill.NetTotal))
                    {
                        paymentState = PharmacyPaymentState.Paid;
                        paidPortion = salesAmount;
                        duePortion = 0m;
                    }
                    else if (netPaid > 0m)
                    {
                        paymentState = PharmacyPaymentState.PartiallyPaid;
                        var ratio = linkedBill.NetTotal > 0m ? Math.Min(1m, netPaid / linkedBill.NetTotal) : 0m;
                        paidPortion = Math.Round(salesAmount * ratio, 2);
                        duePortion = Math.Max(0m, salesAmount - paidPortion);
                    }
                    else
                    {
                        paymentState = PharmacyPaymentState.Unpaid;
                        paidPortion = 0m;
                        duePortion = salesAmount;
                    }
                }
                else if (rx.IsBilled)
                {
                    paymentState = PharmacyPaymentState.Paid;
                    paidPortion = salesAmount;
                    duePortion = 0m;
                }
                else
                {
                    paymentState = PharmacyPaymentState.Unbilled;
                    paidPortion = 0m;
                    duePortion = salesAmount;
                }

                model.TotalDispensedCount++;
                model.TotalSalesAmount += salesAmount;
                if (dispensedUnits < prescribedUnits) model.PartialFulfillmentCount++;

                switch (paymentState)
                {
                    case PharmacyPaymentState.Paid:
                        model.PaidCount++;
                        model.PaidSalesAmount += paidPortion;
                        break;
                    case PharmacyPaymentState.PartiallyPaid:
                        model.PartiallyPaidCount++;
                        model.PartiallyPaidCollectedAmount += paidPortion;
                        model.PartiallyPaidDueAmount += duePortion;
                        break;
                    case PharmacyPaymentState.Unpaid:
                        model.UnpaidBilledCount++;
                        model.UnpaidBilledAmount += duePortion;
                        break;
                    case PharmacyPaymentState.Unbilled:
                        model.UnbilledDispensedCount++;
                        model.UnbilledDispensedAmount += salesAmount;
                        break;
                }

                if (paidPortion > 0m && !string.IsNullOrWhiteSpace(primaryMethod))
                {
                    methodTotals[primaryMethod] = methodTotals.TryGetValue(primaryMethod, out var cur)
                        ? cur + paidPortion
                        : paidPortion;
                }

                allRows.Add(new PharmacySalesRowViewModel
                {
                    PrescriptionId = rx.Id,
                    DispensedAtUtc = rx.DispensedAt ?? rx.UpdatedAt,
                    PatientName = rx.Patient?.FullName ?? $"Patient #{rx.PatientId}",
                    PatientUhid = rx.Patient?.Uhid ?? "",
                    DoctorName = rx.Doctor?.FullName ?? "Physician",
                    DispensedByName = rx.DispensedBy?.FullName ?? "Pharmacy",
                    PrescribedUnits = prescribedUnits,
                    DispensedUnits = dispensedUnits,
                    PrescribedAmount = prescribedAmount,
                    SalesAmount = salesAmount,
                    PaymentState = paymentState,
                    BillId = linkedBill?.Id,
                    PaymentMethod = primaryMethod,
                    PaidPortion = paidPortion,
                    DuePortion = duePortion
                });
            }

            model.PaymentMethodBreakdown = methodTotals
                .OrderByDescending(kv => kv.Value)
                .ToDictionary(kv => kv.Key, kv => Math.Round(kv.Value, 2));

            model.SalesRows = model.StatusFilter switch
            {
                "paid" => allRows.Where(r => r.PaymentState == PharmacyPaymentState.Paid).ToList(),
                "partial" => allRows.Where(r => r.PaymentState == PharmacyPaymentState.PartiallyPaid).ToList(),
                "unpaid" => allRows.Where(r => r.PaymentState == PharmacyPaymentState.Unpaid).ToList(),
                "unbilled" => allRows.Where(r => r.PaymentState == PharmacyPaymentState.Unbilled).ToList(),
                _ => allRows
            };

            model.TopMedicines = medAggregates
                .OrderByDescending(kv => kv.Value.Revenue)
                .ThenByDescending(kv => kv.Value.Units)
                .Take(6)
                .Select(kv => new PharmacyTopMedicineItem
                {
                    MedicineName = kv.Key,
                    DispensedUnits = kv.Value.Units,
                    Revenue = Math.Round(kv.Value.Revenue, 2)
                })
                .ToList();

            // 3. Pending Pharmacy Queue + active inpatient flags
            var pendingAll = await _context.Prescriptions
                .AsNoTracking()
                .AsSplitQuery()
                .Include(p => p.Patient)
                .Include(p => p.Doctor)
                .Include(p => p.PrescriptionItems)
                .Where(p => p.Status == PrescriptionStatus.PendingPharmacy)
                .OrderBy(p => p.CreatedAt)
                .ToListAsync();

            model.TotalPendingCount = pendingAll.Count;
            var pendingPatientIds = pendingAll.Select(p => p.PatientId).Distinct().ToList();
            var admittedPatientIds = pendingPatientIds.Count == 0
                ? new HashSet<int>()
                : (await _context.Admissions
                    .AsNoTracking()
                    .Where(a => pendingPatientIds.Contains(a.PatientId) && a.DischargeDate == null)
                    .Select(a => a.PatientId)
                    .Distinct()
                    .ToListAsync()).ToHashSet();

            model.PendingQueue = pendingAll
                .Take(10)
                .Select(p => new PendingPrescriptionQueueItem
                {
                    PrescriptionId = p.Id,
                    CreatedAtUtc = p.CreatedAt,
                    PatientName = p.Patient?.FullName ?? $"Patient #{p.PatientId}",
                    PatientUhid = p.Patient?.Uhid ?? "",
                    DoctorName = p.Doctor?.FullName ?? "Physician",
                    MedicineCount = p.PrescriptionItems.Count,
                    TotalUnits = p.PrescriptionItems.Sum(i => i.Quantity),
                    EstimatedAmount = Math.Round(p.PrescriptionItems.Sum(i => i.Quantity * i.UnitPrice), 2),
                    IsInpatient = admittedPatientIds.Contains(p.PatientId)
                })
                .ToList();

            // 4. FEFO Near-Expiry (<= 30 days) & Low-Stock Alerts
            var expiryCutoffUtc = HospitalClock.GetEndOfDayUtc(todayLocal.AddDays(30));
            var nearExpiryBatches = await _context.MedicineBatches
                .AsNoTracking()
                .Include(b => b.Medicine)
                .Where(b => b.QuantityRemaining > 0 && b.ExpiryDate < expiryCutoffUtc)
                .OrderBy(b => b.ExpiryDate)
                .Take(8)
                .ToListAsync();

            model.ExpiryAlerts = nearExpiryBatches
                .Select(b => new PharmacyExpiryAlertItem
                {
                    MedicineId = b.MedicineId,
                    MedicineName = b.Medicine?.Name ?? $"Medicine #{b.MedicineId}",
                    BatchNumber = b.BatchNumber,
                    ExpiryDateUtc = b.ExpiryDate,
                    QuantityRemaining = b.QuantityRemaining,
                    DaysLeft = (HospitalClock.ToHospitalLocal(b.ExpiryDate).Date - todayLocal).Days
                })
                .ToList();

            model.LowStockAlerts = await _context.Medicines
                .AsNoTracking()
                .Where(m => m.StockQuantity <= 20)
                .OrderBy(m => m.StockQuantity)
                .ThenBy(m => m.Name)
                .Take(8)
                .Select(m => new PharmacyLowStockItem
                {
                    MedicineId = m.Id,
                    MedicineName = m.Name,
                    GenericName = m.GenericName,
                    StockQuantity = m.StockQuantity
                })
                .ToListAsync();

            return View(model);
        }
    }
}
