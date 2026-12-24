using System;
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Microsoft.EntityFrameworkCore;

namespace HospitalManagementSystem.Models
{
    [Index(nameof(MedicineId), nameof(ExpiryDate))]
    [Index(nameof(ExpiryDate))]
    public class MedicineBatch
    {
        [Key]
        public int Id { get; set; }

        public int MedicineId { get; set; }
        [ForeignKey("MedicineId")]
        public Medicine? Medicine { get; set; }

        [Required]
        [StringLength(50)]
        public string BatchNumber { get; set; } = string.Empty;

        public DateTime ExpiryDate { get; set; }

        public int QuantityRemaining { get; set; }
        public int InitialQuantity { get; set; }

        [NotMapped]
        public bool IsExpired => HospitalManagementSystem.Services.HospitalClock.ToHospitalLocal(ExpiryDate).Date <= HospitalManagementSystem.Services.HospitalClock.Today;

        [NotMapped]
        public bool IsNearExpiry => !IsExpired && HospitalManagementSystem.Services.HospitalClock.ToHospitalLocal(ExpiryDate).Date <= HospitalManagementSystem.Services.HospitalClock.Today.AddDays(30);

        public DateTime CreatedAt { get; set; }
        public DateTime UpdatedAt { get; set; }

        [Timestamp]
        public uint Version { get; set; }
    }
}
