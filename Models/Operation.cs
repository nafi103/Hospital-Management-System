using System;
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Microsoft.EntityFrameworkCore;

namespace HospitalManagementSystem.Models
{
    [Index(nameof(CreatedAt))]
    public class Operation
    {
        [Key]
        public int Id { get; set; }

        public int PatientId { get; set; }
        public Patient Patient { get; set; } = null!;

        public int SurgeonId { get; set; }
        [ForeignKey("SurgeonId")]
        public User Surgeon { get; set; } = null!;

        public string OtRoom { get; set; } = string.Empty;
        public int? OperatingTheatreId { get; set; }
        [ForeignKey("OperatingTheatreId")]
        public OperatingTheatre? OperatingTheatre { get; set; }

        public DateTime OperationDatetime { get; set; }
        public DateTime? EndTime { get; set; }

        [Column(TypeName = "decimal(18,2)")]
        public decimal ProcedureFee { get; set; } = 15000.00m;

        public int? AdmissionId { get; set; }
        [ForeignKey("AdmissionId")]
        public Admission? Admission { get; set; }

        public int? ReservedRecoveryBedId { get; set; }
        [ForeignKey("ReservedRecoveryBedId")]
        public Bed? ReservedRecoveryBed { get; set; }

        public string PreparationChecklist { get; set; } = string.Empty;
        public OperationStatus Status { get; set; }

        public DateTime CreatedAt { get; set; }
        public DateTime UpdatedAt { get; set; }
    }
}
