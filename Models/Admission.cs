using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Microsoft.EntityFrameworkCore;

namespace HospitalManagementSystem.Models
{
    [Index(nameof(CreatedAt))]
    [Index(nameof(PatientId), nameof(DischargeDate))]
    public class Admission
    {
        [Key]
        public int Id { get; set; }

        public int PatientId { get; set; }
        public Patient Patient { get; set; } = null!;

        public int AdmittingDoctorId { get; set; }
        [ForeignKey("AdmittingDoctorId")]
        public User AdmittingDoctor { get; set; } = null!;

        public DateTime AdmissionDate { get; set; }
        public DateTime? DischargeDate { get; set; }

        public DateTime CreatedAt { get; set; }
        public DateTime UpdatedAt { get; set; }

        public List<BedTransfer> BedTransfers { get; set; } = new List<BedTransfer>();
    }
}