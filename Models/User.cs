using System;
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Microsoft.EntityFrameworkCore;

namespace HospitalManagementSystem.Models
{
    [Index(nameof(Username), IsUnique = true)]
    [Index(nameof(CreatedAt))]
    public class User
    {
        [Key]
        public int Id { get; set; }

        public int RoleId { get; set; }
        public Role Role { get; set; } = null!;

        public string Username { get; set; } = string.Empty;

        // Form-binding only; never persisted. Hashed into PasswordHash before save.
        [NotMapped]
        public string Password { get; set; } = string.Empty;

        public string PasswordHash { get; set; } = string.Empty;

        public string FullName { get; set; } = string.Empty;
        public string Category { get; set; } = string.Empty;

        [Column(TypeName = "decimal(18,2)")]
        [Range(0, 100000.00, ErrorMessage = "Consultation fee must be between 0 and 100,000.")]
        public decimal ConsultationFee { get; set; } = 500.00m;

        public DateTime CreatedAt { get; set; }
        public DateTime UpdatedAt { get; set; }

        public bool IsArchived { get; set; }
        public DateTime? ArchivedAt { get; set; }

        [StringLength(64)]
        public string SecurityStamp { get; set; } = Guid.NewGuid().ToString("N");

        public int FailedLoginCount { get; set; }
        public DateTime? LockoutEndUtc { get; set; }
        public bool MustChangePassword { get; set; }

        public int? AssignedDoctorId { get; set; }
        public User? AssignedDoctor { get; set; }
    }
}