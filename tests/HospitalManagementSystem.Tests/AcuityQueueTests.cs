using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using HospitalManagementSystem.Hubs;
using HospitalManagementSystem.Models;
using HospitalManagementSystem.Services;
using HospitalManagementSystem.Tests.Helpers;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace HospitalManagementSystem.Tests
{
    public class AcuityQueueTests
    {
        private readonly IHubContext<NotificationHub> _hubContext = new TestHubContext<NotificationHub>();

        [Fact]
        public void CalculatePriorityScore_AppliesAcuityAndAgingFormula()
        {
            var options = new DbContextOptionsBuilder<ApplicationDbContext>()
                .UseInMemoryDatabase(databaseName: Guid.NewGuid().ToString())
                .Options;

            using var context = new ApplicationDbContext(options);
            var service = new AcuityQueueService(context, _hubContext);

            // NEWS2 = 5, MinutesWaited = 40
            // Score = (10.0 * 5) + (0.5 * 40) = 50 + 20 = 70.0
            double score = service.CalculatePriorityScore(5, 40);
            Assert.Equal(70.0, score);
        }

        [Fact]
        public void StarvationPrevention_AgedNormalPatientSurpassesNewArrivalWithMildAcuity()
        {
            var options = new DbContextOptionsBuilder<ApplicationDbContext>()
                .UseInMemoryDatabase(databaseName: Guid.NewGuid().ToString())
                .Options;

            using var context = new ApplicationDbContext(options);
            var service = new AcuityQueueService(context, _hubContext);

            // Patient A: Normal acuity (NEWS2 = 0), has waited 80 minutes
            // Score A = (10 * 0) + (0.5 * 80) = 40.0
            double scoreA = service.CalculatePriorityScore(0, 80);

            // Patient B: Walk-in low acuity (NEWS2 = 3), just arrived (0 minutes)
            // Score B = (10 * 3) + (0.5 * 0) = 30.0
            double scoreB = service.CalculatePriorityScore(3, 0);

            // Patient A's aging term prevents indefinite starvation by walk-ins
            Assert.True(scoreA > scoreB);
        }

        [Fact]
        public void DeltaNews2_FlagsAcuteDeterioration_WhenScoreIncreasesByTwoOrMoreWithinTwelveHours()
        {
            var options = new DbContextOptionsBuilder<ApplicationDbContext>()
                .UseInMemoryDatabase(databaseName: Guid.NewGuid().ToString())
                .Options;

            using var context = new ApplicationDbContext(options);
            var service = new AcuityQueueService(context, _hubContext);

            var now = DateTime.UtcNow;

            // Previous vital 4 hours ago: Normal parameters (Score ~ 0)
            var prevVital = new PatientVital
            {
                Id = 1,
                PatientId = 10,
                RespiratoryRate = 16,
                Spo2 = 98,
                OnSupplementalOxygen = false,
                Temperature = 37.0m,
                SystolicBp = 120,
                HeartRate = 72,
                Consciousness = ConsciousnessLevel.Alert,
                CreatedAt = now.AddHours(-4)
            };

            // Current vital: Tachypneic (RR 24 -> +2) and Tachycardic (HR 100 -> +1) (Score >= 3)
            var currVital = new PatientVital
            {
                Id = 2,
                PatientId = 10,
                RespiratoryRate = 24,
                Spo2 = 94,
                OnSupplementalOxygen = false,
                Temperature = 38.5m,
                SystolicBp = 120,
                HeartRate = 105,
                Consciousness = ConsciousnessLevel.Alert,
                CreatedAt = now
            };

            var delta = service.ComputeDeltaNews2(currVital, new[] { prevVital });

            Assert.True(delta.IsRapidDeterioration);
            Assert.True(delta.Delta >= 2);
            Assert.Contains("ACUTE PHYSIOLOGICAL DETERIORATION", delta.Message);
        }

        [Fact]
        public void DeltaNews2_ReportsStable_WhenScoreChangeIsBelowTwo()
        {
            var options = new DbContextOptionsBuilder<ApplicationDbContext>()
                .UseInMemoryDatabase(databaseName: Guid.NewGuid().ToString())
                .Options;

            using var context = new ApplicationDbContext(options);
            var service = new AcuityQueueService(context, _hubContext);

            var now = DateTime.UtcNow;
            var prevVital = new PatientVital
            {
                Id = 1,
                PatientId = 10,
                RespiratoryRate = 16,
                Spo2 = 98,
                OnSupplementalOxygen = false,
                Temperature = 37.0m,
                SystolicBp = 120,
                HeartRate = 72,
                Consciousness = ConsciousnessLevel.Alert,
                CreatedAt = now.AddHours(-2)
            };

            var currVital = new PatientVital
            {
                Id = 2,
                PatientId = 10,
                RespiratoryRate = 18,
                Spo2 = 97,
                OnSupplementalOxygen = false,
                Temperature = 37.2m,
                SystolicBp = 122,
                HeartRate = 76,
                Consciousness = ConsciousnessLevel.Alert,
                CreatedAt = now
            };

            var delta = service.ComputeDeltaNews2(currVital, new[] { prevVital });

            Assert.False(delta.IsRapidDeterioration);
            Assert.Contains("stable", delta.Message, StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public async Task GetDoctorQueueAsync_ExcludesInConsultationAndAppliesIsPediatricGate()
        {
            var options = new DbContextOptionsBuilder<ApplicationDbContext>()
                .UseInMemoryDatabase(databaseName: Guid.NewGuid().ToString())
                .Options;

            using var context = new ApplicationDbContext(options);
            var service = new AcuityQueueService(context, _hubContext);

            var minor = new Patient
            {
                Id = 1,
                Uhid = "PT-MIN",
                FullName = "Minor Patient",
                Gender = "M",
                BloodGroup = "O+",
                DateOfBirth = HospitalClock.Today.AddYears(-12),
                IsChild = false, // IsPediatric must still return true based on DOB!
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow
            };
            var adult = new Patient
            {
                Id = 2,
                Uhid = "PT-AD",
                FullName = "Adult Patient",
                Gender = "F",
                BloodGroup = "A+",
                DateOfBirth = HospitalClock.Today.AddYears(-40),
                IsChild = false,
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow
            };
            context.Patients.AddRange(minor, adult);

            var slotUtc = HospitalClock.GetStartOfDayUtc(HospitalClock.Today).AddHours(10);
            context.Appointments.AddRange(
                new Appointment
                {
                    Id = 10,
                    PatientId = minor.Id,
                    DoctorId = 5,
                    AppointmentDatetime = slotUtc,
                    EndTime = slotUtc.AddMinutes(15),
                    Status = AppointmentStatus.Scheduled,
                    ReasonForVisit = "Fever",
                    CreatedAt = slotUtc,
                    UpdatedAt = slotUtc
                },
                new Appointment
                {
                    Id = 11,
                    PatientId = adult.Id,
                    DoctorId = 5,
                    AppointmentDatetime = slotUtc.AddMinutes(15),
                    EndTime = slotUtc.AddMinutes(30),
                    Status = AppointmentStatus.InConsultation, // Must be excluded from waiting queue!
                    ReasonForVisit = "Active visit",
                    CreatedAt = slotUtc,
                    UpdatedAt = slotUtc
                });

            context.PatientVitals.Add(new PatientVital
            {
                PatientId = minor.Id,
                AppointmentId = 10,
                RespiratoryRate = 30, // high adult NEWS2 if gate failed
                Spo2 = 90,
                Temperature = 39.5m,
                SystolicBp = 85,
                HeartRate = 135,
                Consciousness = ConsciousnessLevel.Alert,
                CreatedAt = DateTime.UtcNow
            });
            await context.SaveChangesAsync();

            var queue = await service.GetDoctorQueueAsync(5);

            var single = Assert.Single(queue);
            Assert.Equal(10, single.AppointmentId);
            Assert.Equal(1, single.QueueRank);
            Assert.Equal(0, single.EstimatedWaitMinutes);
            Assert.Equal(0, single.News2Score); // IsPediatric gated adult NEWS2!
        }
    }
}
