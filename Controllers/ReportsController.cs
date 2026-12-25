using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using HospitalManagementSystem.Models;
using HospitalManagementSystem.Models.ViewModels;
using HospitalManagementSystem.Services;

namespace HospitalManagementSystem.Controllers
{
    // Admin-only analytics over data every other controller already writes: revenue,
    // bed occupancy, appointment volume, triage mix, and AI governance. Nothing here
    // writes to the database - every action is a read-only aggregate.
    [Authorize(Roles = "Admin")]
    public class ReportsController : Controller
    {
        private readonly ApplicationDbContext _context;
        private readonly ILedgerIntegrityService _ledgerService;

        public ReportsController(ApplicationDbContext context, ILedgerIntegrityService ledgerService)
        {
            _context = context;
            _ledgerService = ledgerService;
        }

        // GET: Reports
        public async Task<IActionResult> Index(DateTime? from, DateTime? to)
        {
            var model = await BuildModelAsync(from, to);
            ViewBag.RecentLedgerBlocks = await _context.PaymentTransactions
                .OrderByDescending(t => t.Id)
                .Take(4)
                .ToListAsync();
            ViewBag.PendingReconciliationCount = await _context.PaymentIntents
                .AsNoTracking()
                .CountAsync(pi => pi.Status == PaymentIntentStatus.PendingReconciliation);
            return View(model);
        }

        // POST: Reports/VerifyLedger
        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> VerifyLedger(DateTime? from, DateTime? to)
        {
            var report = await _ledgerService.VerifyLedgerAsync();
            if (report.IsValid)
            {
                var previewHash = report.LatestHash != null && report.LatestHash.Length >= 16 ? report.LatestHash[..16] : report.LatestHash;
                TempData["SuccessMessage"] = $"Cryptographic Ledger Audit PASSED: {report.VerifiedTransactions} of {report.TotalTransactions} transaction blocks verified successfully. Zero database tampering detected. Latest Chain SHA-256: {previewHash}...";
            }
            else
            {
                TempData["ErrorMessage"] = $"LEDGER INTEGRITY FAILURE: {report.FailureReason}";
            }
            return RedirectToAction(nameof(Index), new { from = from?.ToString("yyyy-MM-dd"), to = to?.ToString("yyyy-MM-dd") });
        }

        // GET: Reports/LedgerStatus
        [HttpGet]
        public async Task<IActionResult> LedgerStatus()
        {
            var report = await _ledgerService.VerifyLedgerAsync();
            return Json(report);
        }

        // GET: Reports/ExportAppointmentsCsv?from=...&to=...
        public async Task<IActionResult> ExportAppointmentsCsv(DateTime? from, DateTime? to)
        {
            var (fromDate, toDate, fromDateUtc, toDateExclusiveUtc) = NormalizeDateRange(from, to);

            // Isolated query: fetch only Appointments rather than running the full Reports dashboard aggregate
            var appointmentsInRange = await _context.Appointments
                .AsNoTracking()
                .Where(a => a.AppointmentDatetime >= fromDateUtc && a.AppointmentDatetime < toDateExclusiveUtc)
                .Select(a => new { a.AppointmentDatetime, a.Status })
                .ToListAsync();

            var appointmentsByDate = appointmentsInRange
                .GroupBy(a => HospitalClock.ToHospitalLocal(a.AppointmentDatetime).Date)
                .ToDictionary(g => g.Key, g => g.ToList());

            var csv = new StringBuilder();
            csv.AppendLine("Date,Scheduled,Completed,Cancelled,InConsultation,Total");
            for (var day = fromDate; day <= toDate; day = day.AddDays(1))
            {
                var dayItems = appointmentsByDate.GetValueOrDefault(day);
                var scheduled = dayItems?.Count(x => x.Status == AppointmentStatus.Scheduled) ?? 0;
                var completed = dayItems?.Count(x => x.Status == AppointmentStatus.Completed) ?? 0;
                var cancelled = dayItems?.Count(x => x.Status == AppointmentStatus.Cancelled) ?? 0;
                var inConsult = dayItems?.Count(x => x.Status == AppointmentStatus.InConsultation) ?? 0;
                csv.AppendLine($"{day:yyyy-MM-dd},{scheduled},{completed},{cancelled},{inConsult},{scheduled + completed + cancelled + inConsult}");
            }

            var bytes = Encoding.UTF8.GetBytes(csv.ToString());
            var fileName = $"appointment-volume_{fromDate:yyyyMMdd}-{toDate:yyyyMMdd}.csv";
            return File(bytes, "text/csv", fileName);
        }

        private static (DateTime FromDate, DateTime ToDate, DateTime FromUtc, DateTime ToExclusiveUtc) NormalizeDateRange(DateTime? from, DateTime? to)
        {
            var toDate = (to ?? HospitalClock.Today).Date;
            var fromDate = (from ?? toDate.AddDays(-13)).Date;
            if (fromDate > toDate)
            {
                (fromDate, toDate) = (toDate, fromDate);
            }
            // Hard cap at 366 days to protect DB & memory against unbounded range scans
            if ((toDate - fromDate).TotalDays > 365)
            {
                fromDate = toDate.AddDays(-365);
            }
            return (fromDate, toDate, HospitalClock.GetStartOfDayUtc(fromDate), HospitalClock.GetEndOfDayUtc(toDate));
        }

        private async Task<ReportsViewModel> BuildModelAsync(DateTime? from, DateTime? to)
        {
            var (fromDate, toDate, fromDateUtc, toDateExclusiveUtc) = NormalizeDateRange(from, to);

            var model = new ReportsViewModel { FromDate = fromDate, ToDate = toDate };

            var totalBilled = await _context.Bills
                .AsNoTracking()
                .Where(b => b.CreatedAt >= fromDateUtc && b.CreatedAt < toDateExclusiveUtc)
                .SumAsync(b => (decimal?)b.NetTotal) ?? 0m;

            // Cash-date accounting: net collected strictly by PaymentTransaction.TransactionDate
            // (Payments positive, Refunds/Reversals negative)
            var txInRange = await _context.PaymentTransactions
                .AsNoTracking()
                .Where(t => t.TransactionDate >= fromDateUtc && t.TransactionDate < toDateExclusiveUtc)
                .Select(t => new { t.TransactionType, t.Amount })
                .ToListAsync();

            var totalCollected = txInRange.Sum(t => t.TransactionType == PaymentTransactionType.Payment ? t.Amount : -t.Amount);

            model.TotalBilled = totalBilled;
            model.TotalCollected = totalCollected;
            model.TotalOutstanding = Math.Max(0m, totalBilled - totalCollected);

            var revenueByDepartment = from bi in _context.BillItems
                                       join b in _context.Bills on bi.BillId equals b.Id
                                       where b.CreatedAt >= fromDateUtc && b.CreatedAt < toDateExclusiveUtc
                                       group bi by bi.Department into g
                                       select new { Department = g.Key, Amount = g.Sum(x => x.Amount) };
            model.RevenueByDepartment = (await revenueByDepartment.ToListAsync())
                .Select(x => new DepartmentRevenue(x.Department, x.Amount))
                .OrderByDescending(x => x.Amount)
                .ToList();

            // Bed occupancy is always computed from BedTransfers, never from the
            // [NotMapped] Bed.Status - that property can't be translated to SQL and
            // would force the whole Beds table to load client-side to evaluate it.
            var totalByCategory = await _context.Beds
                .GroupBy(b => b.Category)
                .Select(g => new { Category = g.Key, Total = g.Count() })
                .ToListAsync();
            var occupiedByCategory = (await _context.BedTransfers
                    .Where(bt => bt.EndDate == null)
                    .Select(bt => bt.Bed.Category)
                    .ToListAsync())
                .GroupBy(c => c)
                .ToDictionary(g => g.Key, g => g.Count());
            model.BedOccupancy = totalByCategory
                .Select(t => new BedOccupancyByCategory(t.Category, t.Total, occupiedByCategory.GetValueOrDefault(t.Category)))
                .ToList();

            // Timestamptz values are converted to the hospital operational timezone (Asia/Dhaka)
            // before daily grouping in memory so early morning and late night appointments
            // are not clipped across UTC calendar days.
            var appointmentsInRange = await _context.Appointments
                .Where(a => a.AppointmentDatetime >= fromDateUtc && a.AppointmentDatetime < toDateExclusiveUtc)
                .Select(a => new { a.AppointmentDatetime, a.Status })
                .ToListAsync();
            var appointmentsByDate = appointmentsInRange
                .GroupBy(a => HospitalClock.ToHospitalLocal(a.AppointmentDatetime).Date)
                .ToDictionary(g => g.Key, g => g.ToList());

            for (var day = fromDate; day <= toDate; day = day.AddDays(1))
            {
                var dayItems = appointmentsByDate.GetValueOrDefault(day);
                model.AppointmentVolume.Add(new AppointmentVolumePoint(
                    day,
                    dayItems?.Count(x => x.Status == AppointmentStatus.Scheduled) ?? 0,
                    dayItems?.Count(x => x.Status == AppointmentStatus.Completed) ?? 0,
                    dayItems?.Count(x => x.Status == AppointmentStatus.Cancelled) ?? 0,
                    dayItems?.Count(x => x.Status == AppointmentStatus.InConsultation) ?? 0));
            }

            model.TriageMix = (await _context.PatientVitals
                    .Where(v => v.CreatedAt >= fromDateUtc && v.CreatedAt < toDateExclusiveUtc && v.TriagePriority != null)
                    .GroupBy(v => v.TriagePriority)
                    .Select(g => new { Priority = g.Key!.Value, Count = g.Count() })
                    .ToListAsync())
                .Select(x => new TriageCount(x.Priority, x.Count))
                .OrderBy(x => x.Priority)
                .ToList();

            model.AiVerdicts = (await _context.AiSuggestions
                    .Where(s => s.CreatedAt >= fromDateUtc && s.CreatedAt < toDateExclusiveUtc)
                    .GroupBy(s => s.Verdict)
                    .Select(g => new { Verdict = g.Key, Count = g.Count() })
                    .ToListAsync())
                .Select(x => new AiVerdictCount(x.Verdict, x.Count))
                .OrderBy(x => x.Verdict)
                .ToList();

            var aiTotals = await _context.AiSuggestions
                .Where(s => s.CreatedAt >= fromDateUtc && s.CreatedAt < toDateExclusiveUtc)
                .GroupBy(s => 1)
                .Select(g => new
                {
                    TotalInput = g.Sum(s => s.InputTokens),
                    TotalOutput = g.Sum(s => s.OutputTokens),
                    AvgLatency = g.Average(s => (double)s.LatencyMs)
                })
                .FirstOrDefaultAsync();
            if (aiTotals != null)
            {
                model.AiTotalInputTokens = aiTotals.TotalInput;
                model.AiTotalOutputTokens = aiTotals.TotalOutput;
                model.AiAverageLatencyMs = aiTotals.AvgLatency;
            }

            model.TopMedicines = (await _context.PrescriptionItems
                    .Where(pi => pi.Medicine != null && pi.Prescription != null && pi.Prescription.CreatedAt >= fromDateUtc && pi.Prescription.CreatedAt < toDateExclusiveUtc)
                    .GroupBy(pi => pi.Medicine!.Name)
                    .Select(g => new { Name = g.Key, TotalQuantity = g.Sum(pi => pi.Quantity) })
                    .OrderByDescending(x => x.TotalQuantity)
                    .Take(5)
                    .ToListAsync())
                .Select(x => new TopMedicine(x.Name, x.TotalQuantity))
                .ToList();

            var prescriptionsInRange = await _context.Prescriptions
                .Where(p => p.CreatedAt >= fromDateUtc && p.CreatedAt < toDateExclusiveUtc)
                .Select(p => p.SafetyWarningsJson)
                .ToListAsync();

            PopulateSafetyMetrics(model, prescriptionsInRange);

            // FEFO Pharmacy Batches: Near-expiry and expired alerts using HospitalClock.Today
            var todayLocal = HospitalClock.Today;
            var thirtyDaysFromNowUtc = HospitalClock.GetEndOfDayUtc(todayLocal.AddDays(30));

            var expiringBatches = await _context.MedicineBatches
                .AsNoTracking()
                .Include(b => b.Medicine)
                .Where(b => b.QuantityRemaining > 0 && b.ExpiryDate < thirtyDaysFromNowUtc)
                .OrderBy(b => b.ExpiryDate)
                .ToListAsync();

            model.ExpiredBatchCount = expiringBatches.Count(b => HospitalClock.ToHospitalLocal(b.ExpiryDate).Date <= todayLocal);
            model.NearExpiryBatches = expiringBatches
                .Select(b => new NearExpiryBatchInfo(
                    b.Id,
                    b.Medicine?.Name ?? $"Med #{b.MedicineId}",
                    b.BatchNumber,
                    b.ExpiryDate,
                    b.QuantityRemaining,
                    (HospitalClock.ToHospitalLocal(b.ExpiryDate).Date - todayLocal).Days))
                .ToList();

            return model;
        }

        // Every prescription is checked by PrescriptionSafetyChecker on save; a null
        // SafetyWarningsJson means the check found nothing to flag, not that the check
        // didn't run. Deserializing the exact JSON stored at save time (rather than
        // re-running the checker now) reports what the doctor actually saw and overrode,
        // which is what an audit needs - re-running it against current stock/allergy data
        // would silently rewrite history if either changed since.
        private static void PopulateSafetyMetrics(ReportsViewModel model, List<string?> safetyWarningsJsonPerPrescription)
        {
            model.TotalPrescriptions = safetyWarningsJsonPerPrescription.Count;

            var categoryCounts = new Dictionary<string, int>();
            var overriddenCount = 0;

            foreach (var json in safetyWarningsJsonPerPrescription)
            {
                if (string.IsNullOrWhiteSpace(json))
                {
                    continue;
                }
                overriddenCount++;

                List<Dictionary<string, string>>? warnings;
                try
                {
                    warnings = JsonSerializer.Deserialize<List<Dictionary<string, string>>>(json);
                }
                catch (JsonException)
                {
                    continue;
                }

                foreach (var warning in warnings ?? new List<Dictionary<string, string>>())
                {
                    var category = warning.GetValueOrDefault("Category") ?? "Unknown";
                    categoryCounts[category] = categoryCounts.GetValueOrDefault(category) + 1;
                }
            }

            model.PrescriptionsWithSafetyOverride = overriddenCount;
            model.SafetyWarningsByCategory = categoryCounts
                .Select(kv => new SafetyWarningCategoryCount(kv.Key, kv.Value))
                .OrderByDescending(x => x.Count)
                .ToList();
        }
    }
}
