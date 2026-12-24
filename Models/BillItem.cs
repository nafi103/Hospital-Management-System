using System;
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Microsoft.EntityFrameworkCore;

namespace HospitalManagementSystem.Models
{
    public class BillItem
    {
        [Key]
        public int Id { get; set; }

        public int BillId { get; set; }
        // Nullable so posting a bare List<BillItem> from Bills/Create doesn't trip
        // ASP.NET Core's implicit-required validation for non-nullable reference types -
        // the form can never populate this nav property, only BillId. Mirrors
        // PrescriptionItem.Prescription, which already uses this same pattern.
        public Bill? Bill { get; set; }

        public DepartmentType Department { get; set; }
        public string Description { get; set; } = string.Empty;
        [Range(0.01, 10000000.00, ErrorMessage = "Billing item amount must be greater than zero.")]
        public decimal Amount { get; set; }

        // Typed source foreign keys (replacing fragile regex parsing of Description)
        public int? PrescriptionId { get; set; }
        [ForeignKey("PrescriptionId")]
        public Prescription? Prescription { get; set; }

        public int? OperationId { get; set; }
        [ForeignKey("OperationId")]
        public Operation? Operation { get; set; }

        public int? BedTransferId { get; set; }
        [ForeignKey("BedTransferId")]
        public BedTransfer? BedTransfer { get; set; }

        public DateTime? BilledFromDate { get; set; }
        public DateTime? BilledToDate { get; set; }
    }
}
