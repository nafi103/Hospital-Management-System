using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using System.Globalization;
using Microsoft.EntityFrameworkCore;

namespace HospitalManagementSystem.Models
{
    public class PrescriptionItem
    {
        [Key]
        public int Id { get; set; }

        public int PrescriptionId { get; set; }
        public Prescription? Prescription { get; set; }

        public int MedicineId { get; set; }
        public Medicine? Medicine { get; set; }

        [Range(1, 10000, ErrorMessage = "Quantity must be between 1 and 10,000.")]
        public int Quantity { get; set; }

        // Actual quantity dispensed by the pharmacy (nullable for pending/legacy full dispenses).
        // 0 means the patient skipped this medicine (e.g. already has it at home).
        // Quantity stays untouched as the doctor's original prescribed amount so HMAC QR verification never breaks.
        [Range(0, 10000, ErrorMessage = "Dispensed quantity must be between 0 and 10,000.")]
        public int? DispensedQuantity { get; set; }

        public decimal UnitPrice { get; set; }

        // Structured dose, replacing the old free-text "1 + 0 + 1" convention.
        public decimal DoseMorning { get; set; }
        public decimal DoseAfternoon { get; set; }
        public decimal DoseEvening { get; set; }
        public DoseUnit DoseUnit { get; set; } = DoseUnit.Tablet;
        public int? DurationDays { get; set; }
        public MedicationRoute Route { get; set; } = MedicationRoute.Oral;

        public string? Instructions { get; set; }

        [NotMapped]
        public int EffectiveDispensedQuantity => DispensedQuantity ?? Quantity;

        [NotMapped]
        public decimal DailyDoseTotal => DoseMorning + DoseAfternoon + DoseEvening;

        /// <summary>
        /// Computes total dispense units from the structured dosing schedule and duration.
        /// Countable solid units (Tablet, Capsule) compute ceil(dailyDose * days);
        /// liquid, topical, drop, and inhaler formulations default to 1 bottle/tube/inhaler pack.
        /// </summary>
        public static int CalculateQuantity(
            decimal doseMorning,
            decimal doseAfternoon,
            decimal doseEvening,
            int? durationDays,
            DoseUnit doseUnit)
        {
            if (doseUnit != DoseUnit.Tablet && doseUnit != DoseUnit.Capsule)
            {
                return 1;
            }

            var dailyDose = Math.Max(0m, doseMorning) + Math.Max(0m, doseAfternoon) + Math.Max(0m, doseEvening);
            var days = durationDays.HasValue && durationDays.Value > 0 ? durationDays.Value : 1;

            if (dailyDose <= 0m)
            {
                return Math.Clamp(days, 1, 10000);
            }

            return Math.Clamp((int)Math.Ceiling(dailyDose * days), 1, 10000);
        }

        [NotMapped]
        public string DoseDisplay =>
            $"{DoseMorning.ToString("0.##", CultureInfo.InvariantCulture)}+{DoseAfternoon.ToString("0.##", CultureInfo.InvariantCulture)}+{DoseEvening.ToString("0.##", CultureInfo.InvariantCulture)} {DoseUnit}";
    }
}
