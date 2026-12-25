using System;
using System.Collections.Generic;
using HospitalManagementSystem.Models;

namespace HospitalManagementSystem.Models.ViewModels
{
    public class DischargeSummaryViewModel
    {
        public Admission Admission { get; set; } = null!;
        public int LengthOfStayDays { get; set; }
        public List<MedicalRecord> MedicalRecords { get; set; } = new();
        public List<Operation> Operations { get; set; } = new();
        public List<Prescription> Prescriptions { get; set; } = new();
        public decimal TotalBilled { get; set; }
        public decimal TotalPaid { get; set; }
        public decimal BalanceDue => Math.Max(0m, TotalBilled - TotalPaid);
    }
}
