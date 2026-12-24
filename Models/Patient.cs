using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Microsoft.EntityFrameworkCore;

namespace HospitalManagementSystem.Models
{
    [Index(nameof(Uhid), IsUnique = true)]
    [Index(nameof(CreatedAt))]
    public class Patient
    {
        [Key]
        public int Id { get; set; }

        public string Uhid { get; set; } = string.Empty;
        
        public bool IsChild { get; set; }

        [NotMapped]
        public bool IsPediatric => IsChild || (DateOfBirth != default && DateOfBirth.AddYears(18) > (HospitalManagementSystem.Services.HospitalClock.Now));
        
        public string? FullName { get; set; }
        
        [StringLength(20)]
        [RegularExpression(@"^[+]?\d[\d\s\-]{7,18}\d$", ErrorMessage = "Enter a valid phone number (e.g. +8801712345678 or 01712345678).")]
        public string? ContactInfo { get; set; }
        
        public DateTime DateOfBirth { get; set; }
        public string Gender { get; set; } = string.Empty;
        public string BloodGroup { get; set; } = string.Empty;
        public string? EmergencyContactName { get; set; }
        
        [StringLength(20)]
        [RegularExpression(@"^[+]?\d[\d\s\-]{7,18}\d$", ErrorMessage = "Enter a valid phone number (e.g. +8801712345678 or 01712345678).")]
        public string? EmergencyContactPhone { get; set; }

        public DateTime CreatedAt { get; set; }
        public DateTime UpdatedAt { get; set; }

        public bool IsArchived { get; set; }
        public DateTime? ArchivedAt { get; set; }
        
        public int? RegisteredById { get; set; }
        public User? RegisteredBy { get; set; }

        // Links this patient record to their portal login, if the front desk issued one.
        // Nullable because most historical/registered-only patients never get a login.
        public int? UserId { get; set; }
        public User? User { get; set; }

        // Self-referential link for pediatric dependents and family account management
        public int? GuardianPatientId { get; set; }
        public Patient? GuardianPatient { get; set; }

        [MaxLength(50)]
        public string? GuardianRelationship { get; set; }

        public List<Patient> Dependents { get; set; } = new List<Patient>();

        public List<Admission> Admissions { get; set; } = new List<Admission>();
        public List<PatientAllergy> Allergies { get; set; } = new List<PatientAllergy>();
    }
}