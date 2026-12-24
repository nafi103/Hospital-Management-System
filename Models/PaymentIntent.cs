using System;
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Microsoft.EntityFrameworkCore;

namespace HospitalManagementSystem.Models
{
    public enum PaymentIntentStatus
    {
        Pending = 0,
        Completed = 1,
        Cancelled = 2,
        Failed = 3,
        PendingReconciliation = 4
    }

    /// <summary>
    /// Persistent record created before redirecting to an external payment gateway (e.g. bKash).
    /// Binds paymentID ownership, expected amount, and lifecycle state so callbacks cannot
    /// execute unowned payments or silently lose captured funds on concurrency conflicts.
    /// </summary>
    [Index(nameof(PaymentId), IsUnique = true)]
    [Index(nameof(BillId), nameof(Status))]
    public class PaymentIntent
    {
        [Key]
        public int Id { get; set; }

        [Required]
        [StringLength(100)]
        public string PaymentId { get; set; } = string.Empty;

        public int BillId { get; set; }
        [ForeignKey("BillId")]
        public Bill? Bill { get; set; }

        public int InitiatedByUserId { get; set; }
        [ForeignKey("InitiatedByUserId")]
        public User? InitiatedByUser { get; set; }

        [Column(TypeName = "decimal(18,2)")]
        [Range(0.01, 10000000.00)]
        public decimal ExpectedAmount { get; set; }

        [Required]
        [StringLength(10)]
        public string Currency { get; set; } = "BDT";

        public PaymentIntentStatus Status { get; set; } = PaymentIntentStatus.Pending;

        [StringLength(100)]
        public string? CompletedTrxId { get; set; }

        public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
        public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
    }
}
