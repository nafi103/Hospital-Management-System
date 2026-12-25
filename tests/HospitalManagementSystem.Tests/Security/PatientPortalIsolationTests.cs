using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using HospitalManagementSystem.Controllers;
using HospitalManagementSystem.Models;
using HospitalManagementSystem.Models.ViewModels;
using HospitalManagementSystem.Services;
using HospitalManagementSystem.Tests.Fixtures;
using HospitalManagementSystem.Tests.Helpers;
using Xunit;

namespace HospitalManagementSystem.Tests.Security
{
    public class PatientPortalIsolationTests
    {
        private async Task<(ApplicationDbContext Context, Patient PatientA, Patient PatientB)> SetupTwoPatientsAsync()
        {
            var context = await TestDbContextFactory.CreateSeededDbContextAsync();

            // Link patient 100 to user 1000
            var patientA = await context.Patients.FindAsync(100);
            patientA!.UserId = 1000;

            // Link patient 101 to user 1001
            var patientB = await context.Patients.FindAsync(101);
            patientB!.UserId = 1001;

            await context.SaveChangesAsync();
            return (context, patientA, patientB);
        }

        [Fact]
        public async Task Portal_Index_FiltersStrictlyToLoggedInPatient()
        {
            // Arrange
            var (context, patientA, patientB) = await SetupTwoPatientsAsync();

            var apptA = new Appointment
            {
                Id = 301,
                PatientId = patientA.Id,
                DoctorId = 10,
                AppointmentDatetime = DateTime.UtcNow.AddDays(1),
                EndTime = DateTime.UtcNow.AddDays(1).AddMinutes(15),
                Status = AppointmentStatus.Scheduled,
                ReasonForVisit = "Patient A Visit"
            };

            var apptB = new Appointment
            {
                Id = 302,
                PatientId = patientB.Id,
                DoctorId = 10,
                AppointmentDatetime = DateTime.UtcNow.AddDays(1),
                EndTime = DateTime.UtcNow.AddDays(1).AddMinutes(15),
                Status = AppointmentStatus.Scheduled,
                ReasonForVisit = "Patient B Visit"
            };

            context.Appointments.AddRange(apptA, apptB);
            await context.SaveChangesAsync();

            var controller = new PortalController(context, new DoctorScheduleService(context));
            ControllerTestHelper.SetupController(controller, TestPrincipalFactory.CreatePatient(patientUserId: 1000, uhid: patientA.Uhid));

            // Act: Patient A visits portal
            var result = await controller.Index();

            // Assert: View rendered, and only Patient A's appointment is present
            Assert.IsType<ViewResult>(result);
            var upcoming = Assert.IsAssignableFrom<List<Appointment>>(controller.ViewBag.Upcoming);
            Assert.Single(upcoming);
            Assert.Equal(301, upcoming[0].Id);
            Assert.Equal(patientA.Id, upcoming[0].PatientId);
        }

        [Fact]
        public async Task Portal_Records_OnlyReturnsOwnMedicalRecords()
        {
            // Arrange
            var (context, patientA, patientB) = await SetupTwoPatientsAsync();

            var recA = new MedicalRecord
            {
                PatientId = patientA.Id,
                DoctorId = 10,
                Diagnosis = "Flu A",
                Treatment = "Rest",
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow
            };
            var recB = new MedicalRecord
            {
                PatientId = patientB.Id,
                DoctorId = 10,
                Diagnosis = "Flu B",
                Treatment = "Rest",
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow
            };
            context.MedicalRecords.AddRange(recA, recB);
            await context.SaveChangesAsync();

            var controller = new PortalController(context, new DoctorScheduleService(context));
            ControllerTestHelper.SetupController(controller, TestPrincipalFactory.CreatePatient(patientUserId: 1000, uhid: patientA.Uhid));

            // Act
            var result = await controller.Records();

            // Assert
            var viewResult = Assert.IsType<ViewResult>(result);
            var records = Assert.IsAssignableFrom<List<MedicalRecord>>(viewResult.Model);
            Assert.Single(records);
            Assert.Equal("Flu A", records[0].Diagnosis);
            Assert.Equal(patientA.Id, records[0].PatientId);
        }

        [Fact]
        public async Task Portal_Bills_OnlyReturnsOwnBills()
        {
            // Arrange
            var (context, patientA, patientB) = await SetupTwoPatientsAsync();

            var billA = new Bill
            {
                PatientId = patientA.Id,
                SubtotalAmount = 500m,
                NetTotal = 500m,
                Status = BillStatus.Unpaid,
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow
            };
            var billB = new Bill
            {
                PatientId = patientB.Id,
                SubtotalAmount = 1200m,
                NetTotal = 1200m,
                Status = BillStatus.Unpaid,
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow
            };
            context.Bills.AddRange(billA, billB);
            await context.SaveChangesAsync();

            var controller = new PortalController(context, new DoctorScheduleService(context));
            ControllerTestHelper.SetupController(controller, TestPrincipalFactory.CreatePatient(patientUserId: 1000, uhid: patientA.Uhid));

            // Act
            var result = await controller.Bills();

            // Assert
            var viewResult = Assert.IsType<ViewResult>(result);
            var bills = Assert.IsAssignableFrom<List<Bill>>(viewResult.Model);
            Assert.Single(bills);
            Assert.Equal(500m, bills[0].NetTotal);
            Assert.Equal(patientA.Id, bills[0].PatientId);
        }

        [Fact]
        public async Task Prescriptions_Print_CrossPatientAttempt_ReturnsForbid()
        {
            // Arrange: ensure patientB is NOT a dependent of patientA (fixture seeds 101 with GuardianPatientId=100)
            var (context, patientA, patientB) = await SetupTwoPatientsAsync();
            patientB.GuardianPatientId = null;
            await context.SaveChangesAsync();

            var presB = new Prescription
            {
                Id = 501,
                PatientId = patientB.Id,
                DoctorId = 10,
                Status = PrescriptionStatus.Dispensed,
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow,
                PrescriptionItems = new List<PrescriptionItem>
                {
                    new PrescriptionItem { MedicineId = 1, Quantity = 5, DoseMorning = 1, DurationDays = 5 }
                }
            };
            context.Prescriptions.Add(presB);
            await context.SaveChangesAsync();

            var controller = new PrescriptionsController(context, new PharmacyDispenseService(context, new ClinicalAccessService(context), NullLogger<PharmacyDispenseService>.Instance));
            // Patient A is logged in
            ControllerTestHelper.SetupController(controller, TestPrincipalFactory.CreatePatient(patientUserId: 1000, uhid: patientA.Uhid));

            // Act: Patient A attempts to print Patient B's prescription
            var result = await controller.Print(501);

            // Assert: Access is strictly forbidden
            Assert.IsType<ForbidResult>(result);
        }

        [Fact]
        public async Task Prescriptions_Print_OwnPrescription_Allowed()
        {
            // Arrange
            var (context, patientA, _) = await SetupTwoPatientsAsync();

            var presA = new Prescription
            {
                Id = 502,
                PatientId = patientA.Id,
                DoctorId = 10,
                Status = PrescriptionStatus.Dispensed,
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow,
                PrescriptionItems = new List<PrescriptionItem>
                {
                    new PrescriptionItem { MedicineId = 1, Quantity = 5, DoseMorning = 1, DurationDays = 5 }
                }
            };
            context.Prescriptions.Add(presA);
            await context.SaveChangesAsync();

            var controller = new PrescriptionsController(context, new PharmacyDispenseService(context, new ClinicalAccessService(context), NullLogger<PharmacyDispenseService>.Instance));
            ControllerTestHelper.SetupController(controller, TestPrincipalFactory.CreatePatient(patientUserId: 1000, uhid: patientA.Uhid));

            // Act: Patient A prints own prescription
            var result = await controller.Print(502);

            // Assert: Allowed
            var viewResult = Assert.IsType<ViewResult>(result);
            var model = Assert.IsType<Prescription>(viewResult.Model);
            Assert.Equal(502, model.Id);
            Assert.Equal(patientA.Id, model.PatientId);
        }

        [Fact]
        public async Task Prescriptions_Print_GuardianCanPrintDependentPrescription()
        {
            var (context, patientA, _) = await SetupTwoPatientsAsync();
            var child = new Patient
            {
                Id = 901,
                Uhid = "PT-CHILD-901",
                FullName = "Child A",
                IsChild = true,
                GuardianPatientId = patientA.Id,
                Gender = "Male",
                BloodGroup = "O+",
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow
            };
            var childRx = new Prescription
            {
                Id = 503,
                PatientId = child.Id,
                DoctorId = 10,
                Status = PrescriptionStatus.PendingPharmacy,
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow
            };
            context.Patients.Add(child);
            context.Prescriptions.Add(childRx);
            await context.SaveChangesAsync();

            var controller = new PrescriptionsController(context, new PharmacyDispenseService(context, new ClinicalAccessService(context), NullLogger<PharmacyDispenseService>.Instance));
            ControllerTestHelper.SetupController(controller, TestPrincipalFactory.CreatePatient(patientUserId: 1000, uhid: patientA.Uhid));

            var result = await controller.Print(503);
            var viewResult = Assert.IsType<ViewResult>(result);
            var model = Assert.IsType<Prescription>(viewResult.Model);
            Assert.Equal(503, model.Id);
        }

        [Fact]
        public async Task Portal_UnlinkedPatientUser_ReturnsForbid()
        {
            // Arrange: Seeded context, user has role "Patient" but no matching Patient.UserId
            var context = await TestDbContextFactory.CreateSeededDbContextAsync();
            var controller = new PortalController(context, new DoctorScheduleService(context));
            ControllerTestHelper.SetupController(controller, TestPrincipalFactory.CreatePatient(patientUserId: 9999, uhid: "PT-UNKNOWN"));

            // Act
            var result = await controller.Index();

            // Assert: Cannot access portal without linked Patient record
            Assert.IsType<ForbidResult>(result);
        }

        [Fact]
        public async Task Patients_IssueLogin_SetsMustChangePasswordAndSecurityStamp()
        {
            // Arrange
            var context = await TestDbContextFactory.CreateSeededDbContextAsync();
            var patient = new Patient
            {
                Id = 950,
                Uhid = "PT-NEW-950",
                FullName = "New Adult Patient",
                IsChild = false,
                Gender = "Male",
                BloodGroup = "B+",
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow
            };
            context.Patients.Add(patient);
            await context.SaveChangesAsync();

            var controller = new PatientsController(context, new ClinicalAccessService(context));
            ControllerTestHelper.SetupController(controller, TestPrincipalFactory.CreateReceptionist());

            // Act
            var result = await controller.IssueLogin(patient.Id);

            // Assert
            var redirect = Assert.IsType<RedirectToActionResult>(result);
            Assert.Equal("Details", redirect.ActionName);

            var updatedPatient = await context.Patients.FindAsync(patient.Id);
            Assert.NotNull(updatedPatient!.UserId);

            var portalUser = await context.Users.FindAsync(updatedPatient.UserId.Value);
            Assert.NotNull(portalUser);
            Assert.Equal(patient.Uhid, portalUser!.Username);
            Assert.True(portalUser.MustChangePassword);
            Assert.NotNull(portalUser.SecurityStamp);
            Assert.Equal(32, portalUser.SecurityStamp.Length);
        }

        [Fact]
        public async Task Patients_ResetPortalPassword_RotatesStampClearsLockoutSetsMustChangePasswordAndEvictsCache()
        {
            var (context, patientA, _) = await SetupTwoPatientsAsync();
            var portalUser = new User
            {
                Id = 1000,
                RoleId = 6,
                Username = patientA.Uhid,
                PasswordHash = BCrypt.Net.BCrypt.HashPassword("OldPassword123!"),
                FullName = patientA.FullName ?? patientA.Uhid,
                Category = "Patient",
                SecurityStamp = "old-stamp-0000000000000000000000",
                FailedLoginCount = 4,
                LockoutEndUtc = DateTime.UtcNow.AddMinutes(10),
                MustChangePassword = false,
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow
            };
            context.Users.Add(portalUser);
            await context.SaveChangesAsync();

            using var cache = new MemoryCache(new MemoryCacheOptions());
            cache.Set($"user-stamp-{portalUser.Id}", portalUser.SecurityStamp);

            var controller = new PatientsController(context, new ClinicalAccessService(context), cache);
            ControllerTestHelper.SetupController(controller, TestPrincipalFactory.CreateReceptionist());

            var result = await controller.ResetPortalPassword(patientA.Id);

            var redirect = Assert.IsType<RedirectToActionResult>(result);
            Assert.Equal("Details", redirect.ActionName);
            var msg = controller.TempData["SuccessMessage"]?.ToString();
            Assert.NotNull(msg);
            Assert.Contains("new temporary password:", msg);

            var updated = await context.Users.AsNoTracking().FirstAsync(u => u.Id == portalUser.Id);
            Assert.True(updated.MustChangePassword);
            Assert.Equal(0, updated.FailedLoginCount);
            Assert.Null(updated.LockoutEndUtc);
            Assert.NotEqual("old-stamp-0000000000000000000000", updated.SecurityStamp);
            Assert.False(cache.TryGetValue($"user-stamp-{portalUser.Id}", out _));
        }

        [Fact]
        public async Task Patients_RestoreArchivedPatient_RestoresPatientAndLinkedPortalUser()
        {
            var context = await TestDbContextFactory.CreateSeededDbContextAsync();
            var now = DateTime.UtcNow;

            var archivedUser = new User
            {
                Id = 1055,
                RoleId = 6,
                Username = "PT-ARCH-955",
                PasswordHash = BCrypt.Net.BCrypt.HashPassword("TempPass123!"),
                FullName = "Archived Patient",
                Category = "Patient",
                IsArchived = true,
                ArchivedAt = now.AddDays(-2),
                SecurityStamp = "archived-stamp-00000000000000000",
                CreatedAt = now.AddDays(-5),
                UpdatedAt = now.AddDays(-2)
            };
            var archivedPatient = new Patient
            {
                Id = 955,
                Uhid = "PT-ARCH-955",
                FullName = "Archived Patient",
                Gender = "Female",
                BloodGroup = "A+",
                UserId = archivedUser.Id,
                IsArchived = true,
                ArchivedAt = now.AddDays(-2),
                CreatedAt = now.AddDays(-5),
                UpdatedAt = now.AddDays(-2)
            };
            context.Users.Add(archivedUser);
            context.Patients.Add(archivedPatient);
            await context.SaveChangesAsync();

            var controller = new PatientsController(context, new ClinicalAccessService(context));
            ControllerTestHelper.SetupController(controller, TestPrincipalFactory.CreateAdmin());

            // Archived view lists it
            var archivedView = Assert.IsType<ViewResult>(await controller.Archived());
            var archivedList = Assert.IsAssignableFrom<List<Patient>>(archivedView.Model);
            Assert.Contains(archivedList, p => p.Id == archivedPatient.Id);

            // Restore reactivates both Patient and linked portal User
            var restoreResult = await controller.Restore(archivedPatient.Id);
            var redirect = Assert.IsType<RedirectToActionResult>(restoreResult);
            Assert.Equal("Archived", redirect.ActionName);

            var restoredPatient = await context.Patients.FirstOrDefaultAsync(p => p.Id == archivedPatient.Id);
            Assert.NotNull(restoredPatient);
            Assert.False(restoredPatient!.IsArchived);
            Assert.Null(restoredPatient.ArchivedAt);

            var restoredUser = await context.Users.FirstOrDefaultAsync(u => u.Id == archivedUser.Id);
            Assert.NotNull(restoredUser);
            Assert.False(restoredUser!.IsArchived);
            Assert.NotEqual("archived-stamp-00000000000000000", restoredUser.SecurityStamp);
        }

        [Fact]
        public async Task Portal_DischargeSummary_OwnAdmissionAllowed_CrossPatientForbidden()
        {
            var (context, patientA, patientB) = await SetupTwoPatientsAsync();
            patientB.GuardianPatientId = null;
            var now = DateTime.UtcNow;

            var admA = new Admission
            {
                PatientId = patientA.Id,
                AdmittingDoctorId = 10,
                AdmissionDate = now.AddDays(-2),
                DischargeDate = now,
                CreatedAt = now.AddDays(-2),
                UpdatedAt = now
            };
            var admB = new Admission
            {
                PatientId = patientB.Id,
                AdmittingDoctorId = 10,
                AdmissionDate = now.AddDays(-2),
                DischargeDate = now,
                CreatedAt = now.AddDays(-2),
                UpdatedAt = now
            };
            context.Admissions.AddRange(admA, admB);
            await context.SaveChangesAsync();

            var controller = new PortalController(context, new DoctorScheduleService(context));
            ControllerTestHelper.SetupController(controller, TestPrincipalFactory.CreatePatient(patientUserId: 1000, uhid: patientA.Uhid));

            // Own admission summary allowed
            var ownResult = await controller.DischargeSummary(admA.Id);
            var ownView = Assert.IsType<ViewResult>(ownResult);
            var vm = Assert.IsType<DischargeSummaryViewModel>(ownView.Model);
            Assert.Equal(admA.Id, vm.Admission.Id);
            Assert.True(vm.LengthOfStayDays >= 1);

            // Cross-patient admission strictly forbidden
            var crossResult = await controller.DischargeSummary(admB.Id);
            Assert.IsType<ForbidResult>(crossResult);
        }

        [Fact]
        public async Task Admissions_DischargeSummary_ExcludesCancelledOperationsAndIncludesDispensedRx()
        {
            var (context, patientA, _) = await SetupTwoPatientsAsync();
            var now = DateTime.UtcNow;

            var adm = new Admission
            {
                PatientId = patientA.Id,
                AdmittingDoctorId = 10,
                AdmissionDate = now.AddDays(-1),
                DischargeDate = now,
                CreatedAt = now.AddDays(-1),
                UpdatedAt = now
            };
            context.Admissions.Add(adm);
            await context.SaveChangesAsync();

            context.Operations.AddRange(
                new Operation
                {
                    PatientId = patientA.Id, SurgeonId = 10, AdmissionId = adm.Id, OtRoom = "OT-1",
                    OperationDatetime = now.AddHours(-12), EndTime = now.AddHours(-10),
                    Status = OperationStatus.Completed, PreparationChecklist = "Done", CreatedAt = now, UpdatedAt = now
                },
                new Operation
                {
                    PatientId = patientA.Id, SurgeonId = 10, AdmissionId = adm.Id, OtRoom = "OT-2",
                    OperationDatetime = now.AddHours(-6), EndTime = now.AddHours(-4),
                    Status = OperationStatus.Cancelled, PreparationChecklist = "Cancelled", CreatedAt = now, UpdatedAt = now
                });
            context.Prescriptions.Add(new Prescription
            {
                PatientId = patientA.Id, DoctorId = 10, Status = PrescriptionStatus.Dispensed,
                CreatedAt = now.AddHours(-5), UpdatedAt = now.AddHours(-4),
                PrescriptionItems = new List<PrescriptionItem>
                {
                    new() { MedicineId = 1, Quantity = 10, DispensedQuantity = 6, UnitPrice = 2m }
                }
            });
            await context.SaveChangesAsync();

            var ledger = new LedgerIntegrityService(context, NullLogger<LedgerIntegrityService>.Instance);
            var billing = new BillingService(context, ledger, NullLogger<BillingService>.Instance);
            var admService = new AdmissionService(context, billing, NullLogger<AdmissionService>.Instance);
            var controller = new AdmissionsController(context, admService);
            ControllerTestHelper.SetupController(controller, TestPrincipalFactory.CreateDoctor(doctorId: 10));

            var result = await controller.DischargeSummary(adm.Id);
            var view = Assert.IsType<ViewResult>(result);
            var vm = Assert.IsType<DischargeSummaryViewModel>(view.Model);

            Assert.Single(vm.Operations);
            Assert.Equal(OperationStatus.Completed, vm.Operations[0].Status);
            Assert.Single(vm.Prescriptions);
            Assert.Equal(6, vm.Prescriptions[0].PrescriptionItems[0].EffectiveDispensedQuantity);
        }
    }
}
