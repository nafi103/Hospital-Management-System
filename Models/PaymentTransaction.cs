using System;
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Microsoft.EntityFrameworkCore;

namespace HospitalManagementSystem.Models
{
    [Index(nameof(BillId))]
    [Index(nameof(TransactionDate))]
    [Index(nameof(TransactionId))]
    public class PaymentTransaction
    {
        [Key]
        public int Id { get; set; }

        public int BillId { get; set; }
        [ForeignKey("BillId")]
        public Bill? Bill { get; set; }

        [Column(TypeName = "decimal(18,2)")]
        [Range(0.01, 10000000.00)]
        public decimal Amount { get; set; }

        [Required]
        [StringLength(50)]
        public string PaymentMethod { get; set; } = "Cash";

        [StringLength(100)]
        public string? TransactionId { get; set; }

        public int? ProcessedById { get; set; }
        [ForeignKey("ProcessedById")]
        public User? ProcessedBy { get; set; }

        public DateTime TransactionDate { get; set; } = TruncateToMicrosecondsUtc(DateTime.UtcNow);

        [StringLength(255)]
        public string? Notes { get; set; }

        public PaymentTransactionType TransactionType { get; set; } = PaymentTransactionType.Payment;

        public int? ReferenceTransactionId { get; set; }
        [ForeignKey("ReferenceTransactionId")]
        public PaymentTransaction? ReferenceTransaction { get; set; }

        [NotMapped]
        public decimal SignedAmount => TransactionType == PaymentTransactionType.Payment ? Amount : -Amount;

        [StringLength(64)]
        public string? PreviousHash { get; set; }

        [StringLength(64)]
        public string? RowHash { get; set; }

        public static DateTime TruncateToMicrosecondsUtc(DateTime dateTime)
        {
            var utc = dateTime.Kind switch
            {
                DateTimeKind.Utc => dateTime,
                DateTimeKind.Local => dateTime.ToUniversalTime(),
                _ => DateTime.SpecifyKind(dateTime, DateTimeKind.Utc)
            };
            return new DateTime(utc.Ticks - (utc.Ticks % 10), DateTimeKind.Utc);
        }

        public static string ComputeSha256(
            string? previousHash,
            int billId,
            decimal amount,
            string paymentMethod,
            string? transactionId,
            int? processedById,
            DateTime transactionDate,
            string? notes = null,
            PaymentTransactionType transactionType = PaymentTransactionType.Payment,
            int? referenceTransactionId = null)
        {
            var normalizedDate = TruncateToMicrosecondsUtc(transactionDate);
            var canonicalPayload = System.Text.Json.JsonSerializer.Serialize(new object?[]
            {
                previousHash ?? "GENESIS",
                billId,
                amount.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture),
                paymentMethod ?? string.Empty,
                transactionId ?? string.Empty,
                processedById ?? 0,
                normalizedDate.ToString("yyyy-MM-ddTHH:mm:ss.ffffffZ", System.Globalization.CultureInfo.InvariantCulture),
                notes ?? string.Empty,
                (int)transactionType,
                referenceTransactionId ?? 0
            });
            var bytes = System.Text.Encoding.UTF8.GetBytes(canonicalPayload);
            var hashBytes = System.Security.Cryptography.SHA256.HashData(bytes);
            return Convert.ToHexStringLower(hashBytes);
        }

        public string ComputeCurrentHash(string? prevHash = null)
        {
            return ComputeSha256(
                prevHash ?? PreviousHash,
                BillId,
                Amount,
                PaymentMethod,
                TransactionId,
                ProcessedById,
                TransactionDate,
                Notes,
                TransactionType,
                ReferenceTransactionId);
        }
    }
}
