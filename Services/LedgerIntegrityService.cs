using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using HospitalManagementSystem.Models;

namespace HospitalManagementSystem.Services
{
    public class LedgerIntegrityService : ILedgerIntegrityService
    {
        private readonly ApplicationDbContext _context;
        private readonly ILogger<LedgerIntegrityService> _logger;

        public const string GenesisHash = "0000000000000000000000000000000000000000000000000000000000000000";
        public const long LedgerLockKey = 994201;

        public LedgerIntegrityService(ApplicationDbContext context, ILogger<LedgerIntegrityService> logger)
        {
            _context = context;
            _logger = logger;
        }

        public async Task StampTransactionAsync(PaymentTransaction transaction, CancellationToken ct = default)
        {
            // Truncate timestamp to UTC microseconds BEFORE hashing so PostgreSQL timestamptz
            // round-trips identically without 100ns tick truncation mismatches.
            transaction.TransactionDate = PaymentTransaction.TruncateToMicrosecondsUtc(transaction.TransactionDate);

            // Serialize hash-chain appends across concurrent payments targeting different bills.
            // Bill.Version (xmin) only conflicts when two transactions hit the same Bill row.
            if (_context.Database.CurrentTransaction != null &&
                _context.Database.ProviderName?.Contains("Npgsql", StringComparison.OrdinalIgnoreCase) == true)
            {
                await _context.Database.ExecuteSqlRawAsync($"SELECT pg_advisory_xact_lock({LedgerLockKey})", ct);
            }

            // Find latest recorded transaction in the chain
            var latest = await _context.PaymentTransactions
                .OrderByDescending(t => t.Id)
                .Select(t => new { t.Id, t.RowHash })
                .FirstOrDefaultAsync(ct);

            var prevHash = latest?.RowHash ?? GenesisHash;
            transaction.PreviousHash = prevHash;
            transaction.RowHash = transaction.ComputeCurrentHash(prevHash);
        }

        public async Task<LedgerIntegrityReport> VerifyLedgerAsync(CancellationToken ct = default)
        {
            var report = new LedgerIntegrityReport
            {
                LastVerifiedAt = DateTime.UtcNow,
                LatestHash = GenesisHash
            };

            string expectedPrevHash = GenesisHash;

            // Stream rows sequentially instead of materializing the entire PaymentTransactions table in RAM.
            await foreach (var tx in _context.PaymentTransactions
                .AsNoTracking()
                .OrderBy(t => t.Id)
                .AsAsyncEnumerable()
                .WithCancellation(ct))
            {
                report.TotalTransactions++;
                report.TotalLedgerAmount += tx.SignedAmount;

                // 1. Verify link continuity with previous block
                var actualPrev = tx.PreviousHash ?? GenesisHash;
                if (!string.Equals(actualPrev, expectedPrevHash, StringComparison.OrdinalIgnoreCase))
                {
                    report.IsValid = false;
                    report.TamperedRowId = tx.Id;
                    report.TamperedTransactionId = tx.TransactionId ?? $"Row#{tx.Id}";
                    report.FailureReason = $"Broken chain link at Transaction #{tx.Id}: PreviousHash mismatch. Expected '{expectedPrevHash}', found '{actualPrev}'.";
                    _logger.LogWarning("Ledger integrity failure: {Reason}", report.FailureReason);
                    return report;
                }

                // 2. Recompute row hash from values
                var computedHash = tx.ComputeCurrentHash(expectedPrevHash);
                if (!string.Equals(computedHash, tx.RowHash, StringComparison.OrdinalIgnoreCase))
                {
                    report.IsValid = false;
                    report.TamperedRowId = tx.Id;
                    report.TamperedTransactionId = tx.TransactionId ?? $"Row#{tx.Id}";
                    report.FailureReason = $"Data tamper detected at Transaction #{tx.Id} (Amount ৳{tx.Amount:0.00}): RowHash mismatch. Row contents have been altered directly in the database!";
                    _logger.LogWarning("Ledger integrity failure: {Reason}", report.FailureReason);
                    return report;
                }

                expectedPrevHash = tx.RowHash!;
                report.VerifiedTransactions++;
            }

            report.LatestHash = expectedPrevHash;
            return report;
        }
    }
}
