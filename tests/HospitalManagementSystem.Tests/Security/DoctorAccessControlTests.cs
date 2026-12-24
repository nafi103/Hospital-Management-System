using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using HospitalManagementSystem.Controllers;
using HospitalManagementSystem.Hubs;
using HospitalManagementSystem.Models;
using HospitalManagementSystem.Services;
using HospitalManagementSystem.Tests.Fixtures;
using HospitalManagementSystem.Tests.Helpers;
using Xunit;

namespace HospitalManagementSystem.Tests.Security
{
    public class DoctorAccessControlTests
    {
        [Fact]
        public async Task MedicalRecords_Details_DoctorWithoutCareRelationship_ReturnsForbid()
        {
            // Arrange: Dr Alice (Id: 10) creates a record for Patient 100
            var context = await TestDbContextFactory.CreateSeededDbContextAsync();
            var record = new MedicalRecord
            {
                Id = 1,
                PatientId = 100,
                DoctorId = 10,
                Diagnosis = "Acute Bronchitis",
                Treatment = "Treatment",
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow
            };
            context.MedicalRecords.Add(record);
            await context.SaveChangesAsync();

            // Act: Dr Bob (Id: 11) attempts to view Patient 100's record with NO care relationship
            var controller = new MedicalRecordsController(context, new ClinicalAccessService(context));
            ControllerTestHelper.SetupController(controller, TestPrincipalFactory.CreateDoctor(doctorId: 11, username: "dr_bob"));

            var result = await controller.Details(1);

            // Assert: Cross-doctor snooping is strictly blocked
            Assert.IsType<ForbidResult>(result);
        }

        [Fact]
        public async Task MedicalRecords_Details_DoctorWithActiveAppointment_Allowed()
        {
            // Arrange: Record created by Dr Alice, but Dr Bob has an active appointment with the patient
            var context = await TestDbContextFactory.CreateSeededDbContextAsync();
            var record = new MedicalRecord
            {
                Id = 1,
                PatientId = 100,
                DoctorId = 10,
                Diagnosis = "Hypertension",
                Treatment = "Lifestyle modifications",
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow
            };
            var bobsAppointment = new Appointment
            {
                PatientId = 100,
                DoctorId = 11, // Dr Bob
                AppointmentDatetime = DateTime.UtcNow.AddHours(2),
                EndTime = DateTime.UtcNow.AddHours(2).AddMinutes(15),
                Status = AppointmentStatus.Scheduled,
                ReasonForVisit = "Cardio consult",
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow
            };
            context.MedicalRecords.Add(record);
            context.Appointments.Add(bobsAppointment);
            await context.SaveChangesAsync();

            // Act: Dr Bob views the record
            var controller = new MedicalRecordsController(context, new ClinicalAccessService(context));
            ControllerTestHelper.SetupController(controller, TestPrincipalFactory.CreateDoctor(doctorId: 11, username: "dr_bob"));

            var result = await controller.Details(1);

            // Assert: Care relationship verified, access granted
            var viewResult = Assert.IsType<ViewResult>(result);
            var model = Assert.IsType<MedicalRecord>(viewResult.Model);
            Assert.Equal("Hypertension", model.Diagnosis);
        }

        [Fact]
        public async Task MedicalRecords_Details_DoctorWithAdmission_Allowed()
        {
            // Arrange: Record created by Dr Alice, but Dr Bob is the admitting doctor
            var context = await TestDbContextFactory.CreateSeededDbContextAsync();
            var record = new MedicalRecord
            {
                Id = 1,
                PatientId = 100,
                DoctorId = 10,
                Diagnosis = "Appendicitis",
                Treatment = "Surgical consult",
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow
            };
            var bobsAdmission = new Admission
            {
                PatientId = 100,
                AdmittingDoctorId = 11, // Dr Bob
                AdmissionDate = DateTime.UtcNow.AddDays(-1),
                CreatedAt = DateTime.UtcNow.AddDays(-1),
                UpdatedAt = DateTime.UtcNow.AddDays(-1)
            };
            context.MedicalRecords.Add(record);
            context.Admissions.Add(bobsAdmission);
            await context.SaveChangesAsync();

            // Act: Dr Bob views the record
            var controller = new MedicalRecordsController(context, new ClinicalAccessService(context));
            ControllerTestHelper.SetupController(controller, TestPrincipalFactory.CreateDoctor(doctorId: 11, username: "dr_bob"));

            var result = await controller.Details(1);

            // Assert: Access granted through admission care relationship
            var viewResult = Assert.IsType<ViewResult>(result);
            var model = Assert.IsType<MedicalRecord>(viewResult.Model);
            Assert.Equal("Appendicitis", model.Diagnosis);
        }

        [Fact]
        public async Task MedicalRecords_Details_AuthorDoctor_Allowed()
        {
            // Arrange: Dr Alice views her own record
            var context = await TestDbContextFactory.CreateSeededDbContextAsync();
            var record = new MedicalRecord
            {
                Id = 1,
                PatientId = 100,
                DoctorId = 10,
                Diagnosis = "Seasonal Allergies",
                Treatment = "Antihistamines",
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow
            };
            context.MedicalRecords.Add(record);
            await context.SaveChangesAsync();

            var controller = new MedicalRecordsController(context, new ClinicalAccessService(context));
            ControllerTestHelper.SetupController(controller, TestPrincipalFactory.CreateDoctor(doctorId: 10, username: "dr_alice"));

            var result = await controller.Details(1);

            var viewResult = Assert.IsType<ViewResult>(result);
            var model = Assert.IsType<MedicalRecord>(viewResult.Model);
            Assert.Equal("Seasonal Allergies", model.Diagnosis);
        }

        [Fact]
        public async Task DoctorDashboard_Index_OnlyShowsOwnConsultations()
        {
            // Arrange: Setup 2 active consultations
            var context = await TestDbContextFactory.CreateSeededDbContextAsync();
            var aliceAppt = new Appointment
            {
                Id = 101,
                PatientId = 100,
                DoctorId = 10, // Dr Alice
                Status = AppointmentStatus.InConsultation,
                AppointmentDatetime = DateTime.UtcNow.AddHours(-1),
                EndTime = DateTime.UtcNow.AddHours(-1).AddMinutes(15),
                ReasonForVisit = "Alice's Queue Patient",
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow
            };
            var bobAppt = new Appointment
            {
                Id = 102,
                PatientId = 101,
                DoctorId = 11, // Dr Bob
                Status = AppointmentStatus.InConsultation,
                AppointmentDatetime = DateTime.UtcNow.AddHours(-1),
                EndTime = DateTime.UtcNow.AddHours(-1).AddMinutes(15),
                ReasonForVisit = "Bob's Queue Patient",
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow
            };
            context.Appointments.AddRange(aliceAppt, bobAppt);
            await context.SaveChangesAsync();

            var hub = new TestHubContext<NotificationHub>();
            var controller = new DoctorDashboardController(context, hub, new ConsultationService(context, hub, NullLogger<ConsultationService>.Instance));
            ControllerTestHelper.SetupController(controller, TestPrincipalFactory.CreateDoctor(doctorId: 10, username: "dr_alice"));

            // Act: Dr Alice visits dashboard
            var result = await controller.Index();

            // Assert: Dr Alice sees only her own appointment
            var viewResult = Assert.IsType<ViewResult>(result);
            var model = Assert.IsAssignableFrom<IEnumerable<Appointment>>(viewResult.Model);
            var appointments = model.ToList();
            Assert.Single(appointments);
            Assert.Equal(101, appointments[0].Id);
            Assert.Equal(10, appointments[0].DoctorId);
        }

        [Fact]
        public async Task DoctorDashboard_MarkCompleted_CrossDoctorAttempt_ReturnsForbid()
        {
            // Arrange: Dr Alice's appointment is InConsultation
            var context = await TestDbContextFactory.CreateSeededDbContextAsync();
            var aliceAppt = new Appointment
            {
                Id = 101,
                PatientId = 100,
                DoctorId = 10, // Dr Alice
                Status = AppointmentStatus.InConsultation,
                AppointmentDatetime = DateTime.UtcNow.AddHours(-1),
                EndTime = DateTime.UtcNow.AddHours(-1).AddMinutes(15),
                ReasonForVisit = "Consultation",
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow
            };
            context.Appointments.Add(aliceAppt);
            await context.SaveChangesAsync();

            // Act: Dr Bob (Id: 11) attempts to mark Dr Alice's appointment as completed
            var hub = new TestHubContext<NotificationHub>();
            var controller = new DoctorDashboardController(context, hub, new ConsultationService(context, hub, NullLogger<ConsultationService>.Instance));
            ControllerTestHelper.SetupController(controller, TestPrincipalFactory.CreateDoctor(doctorId: 11, username: "dr_bob"));

            var result = await controller.MarkCompleted(101);

            // Assert: Strictly forbidden
            Assert.IsType<ForbidResult>(result);

            // Verify status in DB remains InConsultation
            var dbAppt = await context.Appointments.FindAsync(101);
            Assert.Equal(AppointmentStatus.InConsultation, dbAppt!.Status);
        }

        [Fact]
        public async Task CreateAssistant_WeakPassword_Rejected_ValidPasswordSetsSecurityStamp()
        {
            var context = await TestDbContextFactory.CreateSeededDbContextAsync();
            var hub = new TestHubContext<NotificationHub>();
            using var cache = new MemoryCache(new MemoryCacheOptions());
            var controller = new DoctorDashboardController(context, hub, new ConsultationService(context, hub, NullLogger<ConsultationService>.Instance), cache: cache);
            ControllerTestHelper.SetupController(controller, TestPrincipalFactory.CreateDoctor(doctorId: 10, username: "dr_alice"));

            var weakResult = await controller.CreateAssistant("new_asst", "short", "New Assistant");
            Assert.IsType<RedirectToActionResult>(weakResult);
            Assert.Contains("at least 10 characters", controller.TempData["Error"]?.ToString());
            Assert.False(await context.Users.AnyAsync(u => u.Username == "new_asst"));

            var okResult = await controller.CreateAssistant("new_asst", "StrongPass!2026", "New Assistant");
            Assert.IsType<RedirectToActionResult>(okResult);
            var created = await context.Users.FirstOrDefaultAsync(u => u.Username == "new_asst");
            Assert.NotNull(created);
            Assert.Equal(10, created!.AssignedDoctorId);
            Assert.False(string.IsNullOrEmpty(created.SecurityStamp));
        }

        [Fact]
        public async Task UpdateAssistant_PasswordChange_RotatesSecurityStampAndEvictsCache()
        {
            var context = await TestDbContextFactory.CreateSeededDbContextAsync();
            var hub = new TestHubContext<NotificationHub>();
            using var cache = new MemoryCache(new MemoryCacheOptions());
            var controller = new DoctorDashboardController(context, hub, new ConsultationService(context, hub, NullLogger<ConsultationService>.Instance), cache: cache);
            ControllerTestHelper.SetupController(controller, TestPrincipalFactory.CreateDoctor(doctorId: 10, username: "dr_alice"));

            var assistant = await context.Users.FirstAsync(u => u.Id == 20);
            var oldStamp = assistant.SecurityStamp;
            cache.Set($"user-stamp-{assistant.Id}", oldStamp);

            // Weak password rejected without mutating stamp
            await controller.UpdateAssistant(assistant.Id, assistant.FullName, assistant.Username, "tiny");
            Assert.Contains("at least 10 characters", controller.TempData["Error"]?.ToString());
            Assert.Equal(oldStamp, (await context.Users.AsNoTracking().FirstAsync(u => u.Id == 20)).SecurityStamp);

            // Valid password rotates stamp and evicts cached stamp
            await controller.UpdateAssistant(assistant.Id, assistant.FullName, assistant.Username, "UpdatedStrong!2026");
            var updated = await context.Users.AsNoTracking().FirstAsync(u => u.Id == 20);
            Assert.NotEqual(oldStamp, updated.SecurityStamp);
            Assert.False(cache.TryGetValue($"user-stamp-{assistant.Id}", out _));
        }

        [Fact]
        public async Task FireAssistant_WithRecordedVitals_SoftArchivesInsteadOfDeleting()
        {
            var context = await TestDbContextFactory.CreateSeededDbContextAsync();
            var assistant = await context.Users.FirstAsync(u => u.Id == 20);
            var oldStamp = assistant.SecurityStamp;

            context.PatientVitals.Add(new PatientVital
            {
                PatientId = 100,
                RecordedById = assistant.Id,
                SystolicBp = 120,
                DiastolicBp = 80,
                HeartRate = 75,
                Spo2 = 98,
                Temperature = 36.8m,
                RespiratoryRate = 16,
                Consciousness = ConsciousnessLevel.Alert,
                CreatedAt = DateTime.UtcNow
            });
            await context.SaveChangesAsync();

            var hub = new TestHubContext<NotificationHub>();
            using var cache = new MemoryCache(new MemoryCacheOptions());
            cache.Set($"user-stamp-{assistant.Id}", oldStamp);
            var controller = new DoctorDashboardController(context, hub, new ConsultationService(context, hub, NullLogger<ConsultationService>.Instance), cache: cache);
            ControllerTestHelper.SetupController(controller, TestPrincipalFactory.CreateDoctor(doctorId: 10, username: "dr_alice"));

            var result = await controller.FireAssistant(assistant.Id);
            Assert.IsType<RedirectToActionResult>(result);
            Assert.Contains("archived", controller.TempData["Success"]?.ToString(), StringComparison.OrdinalIgnoreCase);

            var archived = await context.Users.IgnoreQueryFilters().FirstOrDefaultAsync(u => u.Id == assistant.Id);
            Assert.NotNull(archived);
            Assert.True(archived!.IsArchived);
            Assert.NotNull(archived.ArchivedAt);
            Assert.NotEqual(oldStamp, archived.SecurityStamp);
            Assert.False(cache.TryGetValue($"user-stamp-{assistant.Id}", out _));
        }
    }
}
