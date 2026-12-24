using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Npgsql;
using HospitalManagementSystem.Models;
using HospitalManagementSystem.Services;

namespace HospitalManagementSystem.Controllers
{
    [Authorize(Roles = "Patient,Admin")]
    public class BkashController : Controller
    {
        private readonly ApplicationDbContext _context;
        private readonly IBkashPaymentService _bkashService;
        private readonly ILogger<BkashController> _logger;
        private readonly ILedgerIntegrityService _ledgerService;
        private readonly string? _publicBaseUrl;

        public BkashController(
            ApplicationDbContext context,
            IBkashPaymentService bkashService,
            ILogger<BkashController> logger,
            ILedgerIntegrityService ledgerService,
            IConfiguration? configuration = null)
        {
            _context = context;
            _bkashService = bkashService;
            _logger = logger;
            _ledgerService = ledgerService;
            _publicBaseUrl = configuration?["App:PublicBaseUrl"];
        }

        private int? GetCurrentUserId()
        {
            var claim = User.FindFirst("UserId")?.Value;
            return int.TryParse(claim, out int userId) && userId > 0 ? userId : null;
        }

        private async Task<(Patient? PrimaryPatient, List<Patient> Dependents)> GetPatientContextAsync()
        {
            var userId = GetCurrentUserId() ?? 0;
            var uhid = User.Identity?.Name;

            var primaryPatient = await _context.Patients
                .FirstOrDefaultAsync(p => (userId > 0 && p.UserId == userId) || (!string.IsNullOrEmpty(uhid) && p.Uhid == uhid));

            if (primaryPatient == null)
            {
                return (null, new List<Patient>());
            }

            var dependents = await _context.Patients
                .Where(p => p.GuardianPatientId == primaryPatient.Id)
                .ToListAsync();

            return (primaryPatient, dependents);
        }

        private async Task<bool> CanAccessBillAsync(Bill bill)
        {
            if (User.IsInRole("Admin")) return true;

            var (primaryPatient, dependents) = await GetPatientContextAsync();
            if (primaryPatient == null) return false;

            var allowedIds = dependents.Select(d => d.Id).Append(primaryPatient.Id).ToHashSet();
            return allowedIds.Contains(bill.PatientId);
        }

        // POST: Bkash/Pay?billId=5
        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> Pay(int billId)
        {
            var bill = await _context.Bills
                .Include(b => b.Patient)
                .Include(b => b.PaymentTransactions)
                .FirstOrDefaultAsync(b => b.Id == billId);

            if (bill == null) return NotFound();

            // IDOR Protection: Verify ownership (self or linked dependent)
            if (!await CanAccessBillAsync(bill))
            {
                _logger.LogWarning("IDOR attempt: User {User} attempted to pay Bill #{BillId} for unlinked Patient #{PatientId}",
                    User.Identity?.Name, bill.Id, bill.PatientId);
                return Forbid();
            }

            var currentPaid = bill.PaymentTransactions.Sum(t => t.SignedAmount);
            var balanceDue = bill.NetTotal - currentPaid;

            if (balanceDue <= 0 || bill.Status == BillStatus.Paid)
            {
                TempData["ErrorMessage"] = "This invoice has already been fully paid.";
                return RedirectToAction("Bills", "Portal");
            }

            var callbackUrl = !string.IsNullOrWhiteSpace(_publicBaseUrl)
                ? $"{_publicBaseUrl.TrimEnd('/')}/Bkash/Callback"
                : ((Url != null && Request != null ? Url.Action(nameof(Callback), "Bkash", null, Request.Scheme) : null) ?? "/Bkash/Callback");

            var payerReference = bill.Patient?.Uhid ?? "HOSPITAL-PATIENT";

            _logger.LogInformation("Initiating bKash payment for Bill #{BillId}, amount ৳{Amount}", bill.Id, balanceDue);

            var createResponse = await _bkashService.CreatePaymentAsync(bill.Id, balanceDue, payerReference, callbackUrl);

            if (createResponse == null || string.IsNullOrEmpty(createResponse.BkashURL) || string.IsNullOrEmpty(createResponse.PaymentID))
            {
                _logger.LogError("Failed to initiate bKash payment for Bill #{BillId}: {StatusMessage}",
                    bill.Id, createResponse?.StatusMessage);
                TempData["ErrorMessage"] = $"Unable to initiate bKash payment: {createResponse?.StatusMessage ?? "Connection error"}. Please try again.";
                return RedirectToAction("Bills", "Portal");
            }

            // Persist PaymentIntent BEFORE redirecting so Callback can enforce pre-capture IDOR & amount checks
            var now = DateTime.UtcNow;
            var intent = new PaymentIntent
            {
                PaymentId = createResponse.PaymentID,
                BillId = bill.Id,
                InitiatedByUserId = GetCurrentUserId() ?? 0,
                ExpectedAmount = Math.Round(balanceDue, 2),
                Currency = "BDT",
                Status = PaymentIntentStatus.Pending,
                CreatedAt = now,
                UpdatedAt = now
            };
            _context.PaymentIntents.Add(intent);
            await _context.SaveChangesAsync();

            return Redirect(createResponse.BkashURL);
        }

        // GET: Bkash/Callback?paymentID=...&status=...
        [HttpGet]
        public async Task<IActionResult> Callback(string? paymentID, string? status)
        {
            _logger.LogInformation("bKash callback received: PaymentID={PaymentId}, Status={Status}", paymentID, status);

            if (string.IsNullOrWhiteSpace(paymentID))
            {
                TempData["ErrorMessage"] = "Invalid payment callback response received from bKash.";
                return RedirectToAction("Bills", "Portal");
            }

            // 1. Pre-capture lookup & IDOR authorization BEFORE ever calling ExecutePaymentAsync!
            var intent = await _context.PaymentIntents
                .Include(pi => pi.Bill)
                .FirstOrDefaultAsync(pi => pi.PaymentId == paymentID);

            if (intent != null && intent.Bill != null && !await CanAccessBillAsync(intent.Bill))
            {
                _logger.LogWarning("Pre-capture IDOR blocked in callback: User {User} attempted to finalize PaymentID {PaymentId} on Bill #{BillId}",
                    User.Identity?.Name, paymentID, intent.BillId);
                return Forbid();
            }

            if (string.Equals(status, "cancel", StringComparison.OrdinalIgnoreCase))
            {
                if (intent != null && intent.Status == PaymentIntentStatus.Pending)
                {
                    intent.Status = PaymentIntentStatus.Cancelled;
                    intent.UpdatedAt = DateTime.UtcNow;
                    await _context.SaveChangesAsync();
                }
                TempData["WarningMessage"] = "bKash checkout was cancelled. No charges were made to your account.";
                return RedirectToAction("Bills", "Portal");
            }

            if (string.Equals(status, "failure", StringComparison.OrdinalIgnoreCase))
            {
                if (intent != null && intent.Status == PaymentIntentStatus.Pending)
                {
                    intent.Status = PaymentIntentStatus.Failed;
                    intent.UpdatedAt = DateTime.UtcNow;
                    await _context.SaveChangesAsync();
                }
                TempData["ErrorMessage"] = "bKash payment failed or was declined by the provider. Please try again.";
                return RedirectToAction("Bills", "Portal");
            }

            if (!string.Equals(status, "success", StringComparison.OrdinalIgnoreCase))
            {
                TempData["ErrorMessage"] = "Invalid payment callback response received from bKash.";
                return RedirectToAction("Bills", "Portal");
            }

            if (intent == null)
            {
                _logger.LogWarning("Rejected uninitiated bKash callback: no PaymentIntent found for PaymentID {PaymentId}", paymentID);
                TempData["ErrorMessage"] = "This payment session could not be verified. No funds were captured.";
                return RedirectToAction("Bills", "Portal");
            }

            if (intent.Status == PaymentIntentStatus.Completed)
            {
                TempData["SuccessMessage"] = $"Payment via bKash was already recorded. TrxID: {intent.CompletedTrxId ?? paymentID}";
                return RedirectToAction("Bills", "Portal");
            }

            if (intent.Status == PaymentIntentStatus.PendingReconciliation)
            {
                TempData["WarningMessage"] = $"Payment was already captured (TrxID: {intent.CompletedTrxId ?? paymentID}) and is queued for billing reconciliation.";
                return RedirectToAction("Bills", "Portal");
            }

            if (intent.Status != PaymentIntentStatus.Pending)
            {
                TempData["ErrorMessage"] = "This payment session is no longer active.";
                return RedirectToAction("Bills", "Portal");
            }

            // 2. Execute capture ONLY after intent existence, ownership, and Pending state are verified
            var executeResponse = await _bkashService.ExecutePaymentAsync(paymentID);

            if (executeResponse == null || executeResponse.StatusCode != "0000" ||
                !string.Equals(executeResponse.TransactionStatus, "Completed", StringComparison.OrdinalIgnoreCase))
            {
                intent.Status = PaymentIntentStatus.Failed;
                intent.UpdatedAt = DateTime.UtcNow;
                await _context.SaveChangesAsync();

                _logger.LogError("bKash execution failed for PaymentID {PaymentId}: Status={Status}, Message={Message}",
                    paymentID, executeResponse?.TransactionStatus, executeResponse?.StatusMessage);
                TempData["ErrorMessage"] = $"bKash payment execution was not successful: {executeResponse?.StatusMessage ?? "Provider error"}.";
                return RedirectToAction("Bills", "Portal");
            }

            // 3. Validate gateway response integrity (currency, intent, invoice, amount)
            var expectedInvoice = $"BILL-{intent.BillId}";
            if (!string.IsNullOrEmpty(executeResponse.MerchantInvoiceNumber) &&
                !string.Equals(executeResponse.MerchantInvoiceNumber, expectedInvoice, StringComparison.OrdinalIgnoreCase))
            {
                await FlagForReconciliationAsync(intent, executeResponse.TrxID ?? paymentID, "Invoice number mismatch");
                TempData["ErrorMessage"] = "Payment invoice mismatch detected. Captured transaction has been flagged for reconciliation.";
                return RedirectToAction("Bills", "Portal");
            }

            if (!string.IsNullOrEmpty(executeResponse.Currency) &&
                !string.Equals(executeResponse.Currency, intent.Currency, StringComparison.OrdinalIgnoreCase))
            {
                await FlagForReconciliationAsync(intent, executeResponse.TrxID ?? paymentID, $"Currency mismatch ({executeResponse.Currency})");
                TempData["ErrorMessage"] = "Payment currency mismatch detected. Captured transaction has been flagged for reconciliation.";
                return RedirectToAction("Bills", "Portal");
            }

            if (!string.IsNullOrEmpty(executeResponse.Intent) &&
                !string.Equals(executeResponse.Intent, "sale", StringComparison.OrdinalIgnoreCase))
            {
                await FlagForReconciliationAsync(intent, executeResponse.TrxID ?? paymentID, $"Unexpected intent ({executeResponse.Intent})");
                TempData["ErrorMessage"] = "Unexpected payment intent detected. Captured transaction has been flagged for reconciliation.";
                return RedirectToAction("Bills", "Portal");
            }

            if (!decimal.TryParse(executeResponse.Amount, NumberStyles.Number, CultureInfo.InvariantCulture, out var paidAmount) || paidAmount <= 0)
            {
                await FlagForReconciliationAsync(intent, executeResponse.TrxID ?? paymentID, "Invalid captured amount");
                TempData["ErrorMessage"] = "Invalid payment amount received from bKash. Flagged for reconciliation.";
                return RedirectToAction("Bills", "Portal");
            }

            var trxId = executeResponse.TrxID ?? paymentID;

            // 4. Atomic ledger write: load Bill INSIDE the DB transaction
            await using var transaction = await _context.Database.BeginTransactionAsync();
            try
            {
                var existingTx = await _context.PaymentTransactions
                    .FirstOrDefaultAsync(t => t.TransactionId == trxId);

                if (existingTx != null)
                {
                    intent.Status = PaymentIntentStatus.Completed;
                    intent.CompletedTrxId = trxId;
                    intent.UpdatedAt = DateTime.UtcNow;
                    await _context.SaveChangesAsync();
                    await transaction.CommitAsync();

                    _logger.LogInformation("Idempotent callback ignored: TrxID {TrxId} already recorded on Bill #{BillId}", trxId, intent.BillId);
                    TempData["SuccessMessage"] = $"Payment of ৳{existingTx.Amount:0.00} via bKash was already recorded. TrxID: {trxId}";
                    return RedirectToAction("Bills", "Portal");
                }

                var bill = await _context.Bills
                    .Include(b => b.BillItems)
                    .Include(b => b.PaymentTransactions)
                    .FirstOrDefaultAsync(b => b.Id == intent.BillId);

                if (bill == null)
                {
                    await transaction.RollbackAsync();
                    await FlagForReconciliationAsync(intent, trxId, "Bill missing post-capture");
                    TempData["ErrorMessage"] = $"Invoice not found after payment capture. Please contact support with TrxID: {trxId}";
                    return RedirectToAction("Bills", "Portal");
                }

                var currentPaid = bill.PaymentTransactions.Sum(t => t.SignedAmount);
                var balanceDue = bill.NetTotal - currentPaid;

                // Never discard or over-apply already-captured funds if the balance changed concurrently
                if (paidAmount > balanceDue + 0.01m || Math.Abs(paidAmount - intent.ExpectedAmount) > 0.01m)
                {
                    await transaction.RollbackAsync();
                    await FlagForReconciliationAsync(intent, trxId, $"Amount/balance mismatch: captured {paidAmount:0.00}, expected {intent.ExpectedAmount:0.00}, balanceDue {balanceDue:0.00}");
                    TempData["WarningMessage"] = $"Payment of ৳{paidAmount:0.00} was captured (TrxID: {trxId}), but the bill balance changed concurrently. It has been flagged for immediate reconciliation/refund.";
                    return RedirectToAction("Bills", "Portal");
                }

                var paymentTx = new PaymentTransaction
                {
                    BillId = bill.Id,
                    Amount = paidAmount,
                    PaymentMethod = "bKash",
                    TransactionId = trxId,
                    TransactionDate = PaymentTransaction.TruncateToMicrosecondsUtc(DateTime.UtcNow),
                    Notes = $"bKash Tokenized Checkout | PaymentID: {executeResponse.PaymentID} | TrxID: {trxId} | Payer: {executeResponse.CustomerMsisdn ?? executeResponse.PayerReference ?? "N/A"}"
                };

                await _ledgerService.StampTransactionAsync(paymentTx);
                _context.PaymentTransactions.Add(paymentTx);

                bill.UpdatedAt = DateTime.UtcNow;
                bill.RecalculateTotals();
                _context.Update(bill);

                intent.Status = PaymentIntentStatus.Completed;
                intent.CompletedTrxId = trxId;
                intent.UpdatedAt = DateTime.UtcNow;

                await _context.SaveChangesAsync();
                await transaction.CommitAsync();

                _logger.LogInformation("bKash payment recorded successfully: Bill #{BillId}, TrxID {TrxId}, Amount ৳{Amount}",
                    bill.Id, trxId, paidAmount);

                TempData["SuccessMessage"] = $"Payment of ৳{paidAmount:0.00} via bKash completed successfully! Transaction ID: {trxId}";
                return RedirectToAction("Bills", "Portal");
            }
            catch (DbUpdateConcurrencyException ex)
            {
                await transaction.RollbackAsync();
                _logger.LogCritical(ex, "Concurrency conflict post-capture on Bill #{BillId}, TrxID {TrxId} - flagging for reconciliation", intent.BillId, trxId);
                await FlagForReconciliationAsync(intent, trxId, "DbUpdateConcurrencyException post-capture");
                TempData["WarningMessage"] = $"Your bKash payment (TrxID: {trxId}) was captured while another update occurred on this bill. It has been safely flagged for immediate reconciliation.";
                return RedirectToAction("Bills", "Portal");
            }
            catch (DbUpdateException ex) when (
                ex.InnerException is PostgresException pg &&
                pg.SqlState == PostgresErrorCodes.UniqueViolation &&
                pg.ConstraintName == "ix_payment_transactions_transaction_id")
            {
                await transaction.RollbackAsync();
                _logger.LogInformation(ex, "Unique constraint idempotency hit on ix_payment_transactions_transaction_id for TrxID {TrxId}", trxId);
                TempData["SuccessMessage"] = $"Payment via bKash was already recorded. Transaction ID: {trxId}";
                return RedirectToAction("Bills", "Portal");
            }
            catch (Exception ex)
            {
                await transaction.RollbackAsync();
                _logger.LogCritical(ex, "Unexpected error recording captured bKash transaction {TrxId} for Bill #{BillId}", trxId, intent.BillId);
                await FlagForReconciliationAsync(intent, trxId, "Unexpected exception post-capture");
                TempData["ErrorMessage"] = $"An error occurred while recording your captured payment. Please contact support with TrxID: {trxId}";
                return RedirectToAction("Bills", "Portal");
            }
        }

        private async Task FlagForReconciliationAsync(PaymentIntent intent, string trxId, string reason)
        {
            try
            {
                // Detach potentially stale tracked entities before updating intent state cleanly
                var dbIntent = await _context.PaymentIntents.FirstOrDefaultAsync(pi => pi.Id == intent.Id);
                if (dbIntent != null)
                {
                    dbIntent.Status = PaymentIntentStatus.PendingReconciliation;
                    dbIntent.CompletedTrxId = trxId;
                    dbIntent.UpdatedAt = DateTime.UtcNow;
                    await _context.SaveChangesAsync();
                }
                _logger.LogCritical("bKash PaymentIntent #{IntentId} (Bill #{BillId}, TrxID {TrxId}) flagged PendingReconciliation: {Reason}",
                    intent.Id, intent.BillId, trxId, reason);
            }
            catch (Exception ex)
            {
                _logger.LogCritical(ex, "FAILED to persist PendingReconciliation flag for PaymentIntent #{IntentId}, TrxID {TrxId}", intent.Id, trxId);
            }
        }
    }
}
