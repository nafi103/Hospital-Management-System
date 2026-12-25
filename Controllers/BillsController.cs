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

        public BillsController(
            ApplicationDbContext context,
            IBillingService billingService,
            ILogger<BillsController> logger)
        {
            _context = context;
            _billingService = billingService;
            _logger = logger;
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

            return View(bills);
        }

        // GET: Bills/Create
        public async Task<IActionResult> Create(int? admissionId)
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
    }
}
