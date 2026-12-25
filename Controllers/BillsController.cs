using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using HospitalManagementSystem.Models;
using HospitalManagementSystem.Services;

namespace HospitalManagementSystem.Controllers
{
    [Authorize(Roles = "Admin,Receptionist")]
    public class BillsController : Controller
    {
        private readonly ApplicationDbContext _context;
        private readonly IBillingService _billingService;
        private readonly ILogger<BillsController> _logger;
        private readonly IBkashPaymentService? _bkashService;

        public BillsController(
            ApplicationDbContext context,
            IBillingService billingService,
            ILogger<BillsController> logger,
            IBkashPaymentService? bkashService = null)
        {
            _context = context;
            _billingService = billingService;
            _logger = logger;
            _bkashService = bkashService;
        }

        // GET: Bills
        public async Task<IActionResult> Index(int page = 1, int pageSize = 50)
        {
            page = Math.Max(1, page);
            pageSize = Math.Clamp(pageSize, 10, 200);

            var query = _context.Bills.AsNoTracking().Include(b => b.Patient);
            var totalCount = await query.CountAsync();
            var bills = await query
                .OrderByDescending(b => b.CreatedAt)
                .Skip((page - 1) * pageSize)
                .Take(pageSize)
                .ToListAsync();

            ViewBag.CurrentPage = page;
            ViewBag.PageSize = pageSize;
            ViewBag.TotalCount = totalCount;
            ViewBag.TotalPages = (int)Math.Ceiling(totalCount / (double)pageSize);
            if (User.IsInRole("Admin"))
            {
                ViewBag.PendingReconciliationCount = await _context.PaymentIntents
                    .AsNoTracking()
                    .CountAsync(pi => pi.Status == PaymentIntentStatus.PendingReconciliation);
            }

            return View(bills);
        }

        // GET: Bills/Create
        public async Task<IActionResult> Create(int? admissionId, int? appointmentId = null)
        {
            var bill = new Bill();

            if (admissionId.HasValue)
            {
                var draft = await _billingService.BuildAdmissionDraftBillAsync(admissionId.Value);
                if (draft != null)
                {
                    bill = draft;
                    ViewBag.PatientName = draft.Patient.FullName;
                    ViewBag.PatientUhid = draft.Patient.Uhid;
                }
            }
            else if (appointmentId.HasValue)
            {
                var draft = await _billingService.BuildAppointmentConsultationDraftAsync(appointmentId.Value);
                if (draft != null)
                {
                    bill = draft;
                    ViewBag.PatientName = draft.Patient.FullName;
                    ViewBag.PatientUhid = draft.Patient.Uhid;
                    ViewBag.AppointmentId = appointmentId.Value;
                }
            }

            return View(bill);
        }

        // POST: Bills/Create
        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> Create([Bind("PatientId,AdmissionId,DiscountAmount")] Bill bill, List<BillItem> BillItems)
        {
            ModelState.Remove("Patient");
            ModelState.Remove("Admission");
            ModelState.Remove("DiscountApprovedBy");
            ModelState.Remove("BillItems");

            int? userId = null;
            var userIdClaim = User.FindFirst("UserId")?.Value;
            if (int.TryParse(userIdClaim, out int parsedUid))
            {
                userId = parsedUid;
            }

            var itemInputs = (BillItems ?? new List<BillItem>())
                .Select(i => new BillItemInput(
                    i.Department,
                    i.Description,
                    i.Amount,
                    i.PrescriptionId,
                    i.OperationId,
                    i.BedTransferId,
                    i.BilledFromDate,
                    i.BilledToDate))
                .ToList();

            var result = await _billingService.CreateBillAsync(
                bill.PatientId,
                bill.AdmissionId,
                bill.DiscountAmount,
                itemInputs,
                userId,
                User.IsInRole("Admin"));

            if (result.Succeeded && result.Value != null)
            {
                TempData["SuccessMessage"] = "Bill generated successfully.";
                return RedirectToAction(nameof(Details), new { id = result.Value.Id });
            }

            ModelState.AddModelError(string.Empty, result.ErrorMessage ?? "Unable to create bill.");
            bill.BillItems = BillItems ?? new List<BillItem>();

            if (bill.AdmissionId.HasValue)
            {
                var patient = await _context.Patients.FindAsync(bill.PatientId);
                if (patient != null)
                {
                    ViewBag.PatientName = patient.FullName;
                    ViewBag.PatientUhid = patient.Uhid;
                }
            }

            return View(bill);
        }

        // GET: Bills/Details/5
        public async Task<IActionResult> Details(int? id)
        {
            if (id == null) return NotFound();

            var bill = await _context.Bills
                .AsNoTracking()
                .AsSplitQuery()
                .Include(b => b.Patient)
                .Include(b => b.Admission)
                .Include(b => b.BillItems)
                .Include(b => b.DiscountApprovedBy)
                .Include(b => b.PaymentTransactions)
                    .ThenInclude(pt => pt.ProcessedBy)
                .FirstOrDefaultAsync(m => m.Id == id);

            if (bill == null) return NotFound();

            return View(bill);
        }

        // GET: Bills/Payment/5
        public async Task<IActionResult> Payment(int? id)
        {
            if (id == null) return NotFound();

            var bill = await _context.Bills
                .Include(b => b.Patient)
                .Include(b => b.PaymentTransactions)
                .FirstOrDefaultAsync(m => m.Id == id);

            if (bill == null) return NotFound();

            var currentPaid = bill.PaymentTransactions.Sum(t => t.SignedAmount);
            var balanceDue = bill.NetTotal - currentPaid;
            if (balanceDue <= 0)
            {
                TempData["SuccessMessage"] = "This invoice is already fully paid.";
                return RedirectToAction(nameof(Details), new { id });
            }

            return View(bill);
        }

        // POST: Bills/Payment/5
        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> Payment(int id, decimal PaymentAmount, string paymentMethod = "Cash", string? notes = null)
        {
            int? cashierId = null;
            var userIdClaim = User.Claims.FirstOrDefault(c => c.Type == "UserId")?.Value;
            if (int.TryParse(userIdClaim, out int uid))
            {
                cashierId = uid;
            }

            var result = await _billingService.RecordPaymentAsync(id, PaymentAmount, paymentMethod, cashierId, notes);

            if (result.IsNotFound) return NotFound();

            if (result.Succeeded && result.Value != null)
            {
                TempData["SuccessMessage"] = $"Payment of ৳{result.Value.Amount:0.00} via {result.Value.PaymentMethod} recorded successfully.";
                return RedirectToAction(nameof(Details), new { id });
            }

            TempData["ErrorMessage"] = result.ErrorMessage ?? "Unable to record payment.";
            if (result.ErrorMessage?.Contains("already been fully paid", StringComparison.OrdinalIgnoreCase) == true)
            {
                return RedirectToAction(nameof(Details), new { id });
            }

            return RedirectToAction(nameof(Payment), new { id });
        }

        // POST: Bills/Refund
        [HttpPost]
        [Authorize(Roles = "Admin")]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> Refund(
            int billId,
            int referenceTransactionId,
            PaymentTransactionType transactionType,
            decimal amount,
            string reason)
        {
            var userIdClaim = User.FindFirst("UserId")?.Value;
            if (!int.TryParse(userIdClaim, out int adminUserId) || adminUserId <= 0)
            {
                _logger.LogWarning("Refund rejected: missing valid Admin UserId claim.");
                return Forbid();
            }

            var result = await _billingService.IssueRefundOrReversalAsync(
                billId,
                referenceTransactionId,
                transactionType,
                amount,
                reason,
                adminUserId);

            if (result.IsNotFound) return NotFound();

            if (result.Succeeded && result.Value != null)
            {
                TempData["SuccessMessage"] = $"{transactionType} of ৳{result.Value.Amount:0.00} for Transaction #{referenceTransactionId} recorded in the append-only ledger.";
            }
            else
            {
                TempData["ErrorMessage"] = result.ErrorMessage ?? "Unable to process refund/reversal.";
            }

            return RedirectToAction(nameof(Details), new { id = billId });
        }

        // GET: Bills/Reconciliation (Admin only)
        [Authorize(Roles = "Admin")]
        public async Task<IActionResult> Reconciliation()
        {
            var intents = await _context.PaymentIntents
                .AsNoTracking()
                .Include(pi => pi.Bill)
                    .ThenInclude(b => b!.Patient)
                .Include(pi => pi.InitiatedByUser)
                .Where(pi => pi.Status == PaymentIntentStatus.PendingReconciliation
                          || pi.Status == PaymentIntentStatus.Failed
                          || (pi.Status == PaymentIntentStatus.Pending && pi.CreatedAt < DateTime.UtcNow.AddMinutes(-30)))
                .OrderByDescending(pi => pi.Status == PaymentIntentStatus.PendingReconciliation)
                .ThenByDescending(pi => pi.UpdatedAt)
                .Take(100)
                .ToListAsync();

            return View(intents);
        }

        // POST: Bills/RequeryIntent/5 (Admin only)
        [HttpPost]
        [Authorize(Roles = "Admin")]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> RequeryIntent(int id)
        {
            var intent = await _context.PaymentIntents.FirstOrDefaultAsync(pi => pi.Id == id);
            if (intent == null) return NotFound();

            if (_bkashService == null)
            {
                TempData["ErrorMessage"] = "bKash payment service is not configured in this environment.";
                return RedirectToAction(nameof(Reconciliation));
            }

            var queryResponse = await _bkashService.QueryPaymentAsync(intent.PaymentId);
            if (queryResponse == null)
            {
                TempData["ErrorMessage"] = $"bKash query for PaymentID '{intent.PaymentId}' returned no response. Verify gateway connectivity or resolve manually.";
                return RedirectToAction(nameof(Reconciliation));
            }

            if (string.Equals(queryResponse.StatusCode, "0000", StringComparison.Ordinal)
                && string.Equals(queryResponse.TransactionStatus, "Completed", StringComparison.OrdinalIgnoreCase))
            {
                var settledAmount = decimal.TryParse(
                    queryResponse.Amount,
                    System.Globalization.NumberStyles.Number,
                    System.Globalization.CultureInfo.InvariantCulture,
                    out var parsedAmt) && parsedAmt > 0m
                    ? parsedAmt
                    : intent.ExpectedAmount;

                int? adminUserId = int.TryParse(User.FindFirst("UserId")?.Value, out var uid) ? uid : null;
                var trxId = !string.IsNullOrWhiteSpace(queryResponse.TrxID) ? queryResponse.TrxID.Trim() : intent.CompletedTrxId;

                var existingTx = !string.IsNullOrWhiteSpace(trxId)
                    && await _context.PaymentTransactions.AnyAsync(t => t.TransactionId == trxId);

                if (!existingTx)
                {
                    var payResult = await _billingService.RecordPaymentAsync(
                        intent.BillId,
                        settledAmount,
                        "bKash",
                        adminUserId,
                        $"Reconciled via bKash QueryPayment (PaymentID: {intent.PaymentId})",
                        trxId);

                    if (!payResult.Succeeded)
                    {
                        TempData["ErrorMessage"] = $"bKash confirmed Completed (TrxID: {trxId}), but recording failed: {payResult.ErrorMessage}";
                        return RedirectToAction(nameof(Reconciliation));
                    }
                }

                intent.Status = PaymentIntentStatus.Completed;
                intent.CompletedTrxId = trxId;
                intent.UpdatedAt = DateTime.UtcNow;
                await _context.SaveChangesAsync();

                _logger.LogInformation("Admin #{AdminId} reconciled bKash PaymentIntent #{IntentId} (Bill #{BillId}, TrxID: {TrxId}).",
                    adminUserId, intent.Id, intent.BillId, trxId);
                TempData["SuccessMessage"] = $"bKash confirmed Completed (TrxID: {trxId}). Bill #{intent.BillId} settled and intent marked Completed.";
            }
            else
            {
                TempData["ErrorMessage"] = $"bKash reported status '{queryResponse.TransactionStatus ?? "Unknown"}' (Code: {queryResponse.StatusCode}, Message: {queryResponse.StatusMessage ?? "none"}).";
            }

            return RedirectToAction(nameof(Reconciliation));
        }

        // POST: Bills/ResolveIntent/5 (Admin only)
        [HttpPost]
        [Authorize(Roles = "Admin")]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> ResolveIntent(int id, string outcome, string? resolutionNote)
        {
            var intent = await _context.PaymentIntents.FirstOrDefaultAsync(pi => pi.Id == id);
            if (intent == null) return NotFound();

            if (string.IsNullOrWhiteSpace(resolutionNote))
            {
                TempData["ErrorMessage"] = "A reconciliation audit note is required before resolving a payment intent.";
                return RedirectToAction(nameof(Reconciliation));
            }

            PaymentIntentStatus targetStatus;
            if (string.Equals(outcome, "Failed", StringComparison.OrdinalIgnoreCase))
            {
                targetStatus = PaymentIntentStatus.Failed;
            }
            else if (string.Equals(outcome, "Cancelled", StringComparison.OrdinalIgnoreCase))
            {
                targetStatus = PaymentIntentStatus.Cancelled;
            }
            else if (string.Equals(outcome, "Completed", StringComparison.OrdinalIgnoreCase))
            {
                targetStatus = PaymentIntentStatus.Completed;
            }
            else
            {
                TempData["ErrorMessage"] = "Invalid reconciliation resolution outcome.";
                return RedirectToAction(nameof(Reconciliation));
            }

            var adminUserId = User.FindFirst("UserId")?.Value ?? "unknown";
            intent.Status = targetStatus;
            intent.UpdatedAt = DateTime.UtcNow;
            await _context.SaveChangesAsync();

            _logger.LogWarning("Admin #{AdminId} manually resolved PaymentIntent #{IntentId} (PaymentID: {PaymentId}, Bill #{BillId}) -> {Status}. Audit Note: {Note}",
                adminUserId, intent.Id, intent.PaymentId, intent.BillId, targetStatus, resolutionNote.Trim());

            TempData["SuccessMessage"] = $"PaymentIntent #{intent.Id} marked as {targetStatus}. Audit trail logged.";
            return RedirectToAction(nameof(Reconciliation));
        }
    }
}
