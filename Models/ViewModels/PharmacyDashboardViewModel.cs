using System;
using System.Collections.Generic;

namespace HospitalManagementSystem.Models.ViewModels
{
    public enum PharmacyPaymentState
    {
        Paid,
        PartiallyPaid,
        Unpaid,
        Unbilled
    }

    public class PharmacySalesRowViewModel
    {
        public int PrescriptionId { get; set; }
        public DateTime DispensedAtUtc { get; set; }
        public string PatientName { get; set; } = string.Empty;
        public string PatientUhid { get; set; } = string.Empty;
        public string DoctorName { get; set; } = string.Empty;
        public string DispensedByName { get; set; } = string.Empty;
        public int PrescribedUnits { get; set; }
        public int DispensedUnits { get; set; }
        public bool IsPartial => DispensedUnits < PrescribedUnits;
        public decimal PrescribedAmount { get; set; }
        public decimal SalesAmount { get; set; }
        public PharmacyPaymentState PaymentState { get; set; }
        public int? BillId { get; set; }
        public string? PaymentMethod { get; set; }
        public decimal PaidPortion { get; set; }
        public decimal DuePortion { get; set; }
    }

    public class PendingPrescriptionQueueItem
    {
        public int PrescriptionId { get; set; }
        public DateTime CreatedAtUtc { get; set; }
        public string PatientName { get; set; } = string.Empty;
        public string PatientUhid { get; set; } = string.Empty;
        public string DoctorName { get; set; } = string.Empty;
        public int MedicineCount { get; set; }
        public int TotalUnits { get; set; }
        public decimal EstimatedAmount { get; set; }
        public bool IsInpatient { get; set; }
    }

    public class PharmacyTopMedicineItem
    {
        public string MedicineName { get; set; } = string.Empty;
        public int DispensedUnits { get; set; }
        public decimal Revenue { get; set; }
    }

    public class PharmacyExpiryAlertItem
    {
        public int MedicineId { get; set; }
        public string MedicineName { get; set; } = string.Empty;
        public string BatchNumber { get; set; } = string.Empty;
        public DateTime ExpiryDateUtc { get; set; }
        public int QuantityRemaining { get; set; }
        public int DaysLeft { get; set; }
        public bool IsExpired => DaysLeft <= 0;
    }

    public class PharmacyLowStockItem
    {
        public int MedicineId { get; set; }
        public string MedicineName { get; set; } = string.Empty;
        public string GenericName { get; set; } = string.Empty;
        public int StockQuantity { get; set; }
    }

    public class PharmacyDashboardViewModel
    {
        public string ActiveRange { get; set; } = "30d";
        public string StatusFilter { get; set; } = "all";
        public DateTime FromDateLocal { get; set; }
        public DateTime ToDateLocal { get; set; }

        // Core Sales & Billing KPIs
        public decimal TotalSalesAmount { get; set; }
        public int TotalDispensedCount { get; set; }
        public int PartialFulfillmentCount { get; set; }

        public decimal PaidSalesAmount { get; set; }
        public int PaidCount { get; set; }

        public decimal PartiallyPaidCollectedAmount { get; set; }
        public decimal PartiallyPaidDueAmount { get; set; }
        public int PartiallyPaidCount { get; set; }

        public decimal UnpaidBilledAmount { get; set; }
        public int UnpaidBilledCount { get; set; }

        public decimal UnbilledDispensedAmount { get; set; }
        public int UnbilledDispensedCount { get; set; }

        // Today's quick pulse (always Asia/Dhaka today regardless of filter)
        public decimal TodaySalesAmount { get; set; }
        public int TodayDispensedCount { get; set; }

        // Payment method totals for pharmacy bills in selected range
        public Dictionary<string, decimal> PaymentMethodBreakdown { get; set; } = new();

        // Tables & alerts
        public List<PharmacySalesRowViewModel> SalesRows { get; set; } = new();
        public List<PendingPrescriptionQueueItem> PendingQueue { get; set; } = new();
        public int TotalPendingCount { get; set; }
        public List<PharmacyTopMedicineItem> TopMedicines { get; set; } = new();
        public List<PharmacyExpiryAlertItem> ExpiryAlerts { get; set; } = new();
        public List<PharmacyLowStockItem> LowStockAlerts { get; set; } = new();
    }
}
