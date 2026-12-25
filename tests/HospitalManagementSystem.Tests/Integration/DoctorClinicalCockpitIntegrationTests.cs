using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using HospitalManagementSystem.Controllers;
using HospitalManagementSystem.Hubs;
using HospitalManagementSystem.Models;
using HospitalManagementSystem.Models.ViewModels;
using HospitalManagementSystem.Services;
using HospitalManagementSystem.Tests.Fixtures;
using HospitalManagementSystem.Tests.Helpers;
using Xunit;

namespace HospitalManagementSystem.Tests.Integration
{
    public class DoctorClinicalCockpitIntegrationTests
    {
        private async Task<(ApplicationDbContext Context, DoctorDashboardController DashboardCtrl, PrescriptionsController PrescriptionsCtrl)> CreateSetupAsync(int doctorId)
        {
            var context = await TestDbContextFactory.CreateSeededDbContextAsync();
            var hubContext = new TestHubContext<NotificationHub>();

            var consultation = new ConsultationService(context, hubContext, NullLogger<ConsultationService>.Instance);
            var dashboardCtrl = new DoctorDashboardController(context, hubContext, consultation);
            ControllerTestHelper.SetupController(dashboardCtrl, TestPrincipalFactory.CreateDoctor(doctorId));

            var pharmacy = new PharmacyDispenseService(context, new ClinicalAccessService(context), NullLogger<PharmacyDispenseService>.Instance);
            var prescriptionsCtrl = new PrescriptionsController(context, pharmacy);
            ControllerTestHelper.SetupController(prescriptionsCtrl, TestPrincipalFactory.CreateDoctor(doctorId));

            return (context, dashboardCtrl, prescriptionsCtrl);
        }

        [Fact]
        public async Task Cockpit_LoadsCorrectly_WithAllergiesVitalsAndNEWS2()
        {
            var (context, dashboardCtrl, _) = await CreateSetupAsync(10); // Dr Alice

            // Setup a patient in consultation
            var patient = await context.Patients.FirstAsync(p => p.Id == 100);
            patient.IsChild = false;

            // Add allergy
            context.PatientAllergies.Add(new PatientAllergy
            {
                PatientId = 100,
                Substance = "Penicillin",
                AllergenGenericName = "Amoxicillin",
                Severity = AllergySeverity.Severe,
                ReactionType = "Anaphylaxis",
                RecordedById = 10,
                CreatedAt = DateTime.UtcNow
            });

            var appt = new Appointment
            {
                PatientId = 100,
                DoctorId = 10,
                AppointmentDatetime = DateTime.UtcNow,
                EndTime = DateTime.UtcNow.AddMinutes(15),
                Status = AppointmentStatus.InConsultation,
                ReasonForVisit = "High fever and cough",
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow
            };
            context.Appointments.Add(appt);
            await context.SaveChangesAsync();

            // Add vitals with high NEWS2 (HR 135, RR 26, SpO2 90%)
            context.PatientVitals.Add(new PatientVital
            {
                PatientId = 100,
                AppointmentId = appt.Id,
                SystolicBp = 85, // 3 pts
                DiastolicBp = 55,
                HeartRate = 135, // 3 pts
                Spo2 = 90, // 3 pts
                Temperature = 39.5m, // 2 pts
                RespiratoryRate = 26, // 3 pts
                Consciousness = ConsciousnessLevel.Alert,
                OnSupplementalOxygen = false,
                WeightKg = 72.5m,
                TriagePriority = TriagePriority.Emergency,
                RecordedById = 10,
                CreatedAt = DateTime.UtcNow
            });
            await context.SaveChangesAsync();

            // Act: Load Cockpit
            var result = await dashboardCtrl.Cockpit(appt.Id);

            // Assert
            var viewResult = Assert.IsType<ViewResult>(result);
            var model = Assert.IsType<ClinicalCockpitViewModel>(viewResult.Model);

            Assert.Equal(appt.Id, model.Appointment.Id);
            Assert.Equal("Penicillin", model.Allergies.First().Substance);
            Assert.NotNull(model.LatestVitals);
            Assert.Equal(72.5m, model.LatestVitals.WeightKg);
            Assert.NotNull(model.News2Result);
            Assert.True(model.News2Result.Value.Score >= 7);
            Assert.Equal(TriagePriority.Emergency, model.News2Result.Value.Priority);
        }

        [Fact]
        public async Task CompleteConsultation_AtomicallyPersists_MedicalRecordAndPrescription_WithAppointmentId()
        {
            var (context, dashboardCtrl, _) = await CreateSetupAsync(10); // Dr Alice

            var appt = new Appointment
            {
                PatientId = 100,
                DoctorId = 10,
                AppointmentDatetime = DateTime.UtcNow,
                EndTime = DateTime.UtcNow.AddMinutes(15),
                Status = AppointmentStatus.InConsultation,
                ReasonForVisit = "Sore throat and fever",
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow
            };
            context.Appointments.Add(appt);
            await context.SaveChangesAsync();

            var submitModel = new ClinicalCockpitSubmitModel
            {
                AppointmentId = appt.Id,
                PatientId = 100,
                ChiefComplaint = "Severe sore throat for 3 days",
                Diagnosis = "Acute Streptococcal Pharyngitis",
                Treatment = "Oral antibiotics, plenty of warm fluids, rest",
                PrescriptionItems = new List<CockpitPrescriptionItemInput>
                {
                    new()
                    {
                        MedicineId = 1, // Napa / Paracetamol
                        Quantity = 10,
                        DoseMorning = 1,
                        DoseAfternoon = 0,
                        DoseEvening = 1,
                        DoseUnit = DoseUnit.Tablet,
                        DurationDays = 5,
                        Instructions = "Take after food"
                    }
                }
            };

            // Act
            var result = await dashboardCtrl.CompleteConsultation(submitModel);

            // Assert: Redirects to Index
            var redirect = Assert.IsType<RedirectToActionResult>(result);
            Assert.Equal("Index", redirect.ActionName);

            // Verify Appointment is Completed
            var updatedAppt = await context.Appointments.FindAsync(appt.Id);
            Assert.NotNull(updatedAppt);
            Assert.Equal(AppointmentStatus.Completed, updatedAppt.Status);

            // Verify MedicalRecord exists with AppointmentId
            var medRecord = await context.MedicalRecords.FirstOrDefaultAsync(r => r.AppointmentId == appt.Id);
            Assert.NotNull(medRecord);
            Assert.Equal("Acute Streptococcal Pharyngitis", medRecord.Diagnosis);
            Assert.Equal(10, medRecord.DoctorId);

            // Verify Prescription exists with AppointmentId
            var prescription = await context.Prescriptions
                .Include(p => p.PrescriptionItems)
                .FirstOrDefaultAsync(p => p.AppointmentId == appt.Id);
            Assert.NotNull(prescription);
            Assert.Equal(PrescriptionStatus.PendingPharmacy, prescription.Status);
            Assert.Single(prescription.PrescriptionItems);
            Assert.Equal(1, prescription.PrescriptionItems.First().MedicineId);
            Assert.Equal(10, prescription.PrescriptionItems.First().Quantity);
        }

        [Fact]
        public async Task CompleteConsultation_DuplicateMedicine_RejectedWithError()
        {
            var (context, dashboardCtrl, _) = await CreateSetupAsync(10);

            var appt = new Appointment
            {
                PatientId = 100,
                DoctorId = 10,
                AppointmentDatetime = DateTime.UtcNow,
                EndTime = DateTime.UtcNow.AddMinutes(15),
                Status = AppointmentStatus.InConsultation,
                ReasonForVisit = "Checkup",
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow
            };
            context.Appointments.Add(appt);
            await context.SaveChangesAsync();

            var submitModel = new ClinicalCockpitSubmitModel
            {
                AppointmentId = appt.Id,
                PatientId = 100,
                Diagnosis = "Common Cold",
                PrescriptionItems = new List<CockpitPrescriptionItemInput>
                {
                    new() { MedicineId = 1, Quantity = 5, DoseUnit = DoseUnit.Tablet },
                    new() { MedicineId = 1, Quantity = 10, DoseUnit = DoseUnit.Tablet } // Duplicate!
                }
            };

            // Act
            var result = await dashboardCtrl.CompleteConsultation(submitModel);

            // Assert: Redirects to Cockpit with error
            var redirect = Assert.IsType<RedirectToActionResult>(result);
            Assert.Equal("Cockpit", redirect.ActionName);
            Assert.NotNull(dashboardCtrl.TempData["ErrorMessage"]);

            // Verify Appointment did NOT complete
            var unchangedAppt = await context.Appointments.FindAsync(appt.Id);
            Assert.Equal(AppointmentStatus.InConsultation, unchangedAppt!.Status);
        }

        [Fact]
        public async Task ReturnToWaitingRoom_RevertsAppointmentToScheduled()
        {
            var (context, dashboardCtrl, _) = await CreateSetupAsync(10);

            var appt = new Appointment
            {
                PatientId = 100,
                DoctorId = 10,
                AppointmentDatetime = DateTime.UtcNow,
                EndTime = DateTime.UtcNow.AddMinutes(15),
                Status = AppointmentStatus.InConsultation,
                ReasonForVisit = "Routine follow-up",
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow
            };
            context.Appointments.Add(appt);
            await context.SaveChangesAsync();

            // Act
            var result = await dashboardCtrl.ReturnToWaitingRoom(appt.Id);

            // Assert
            var redirect = Assert.IsType<RedirectToActionResult>(result);
            Assert.Equal("Index", redirect.ActionName);

            var updatedAppt = await context.Appointments.FindAsync(appt.Id);
            Assert.Equal(AppointmentStatus.Scheduled, updatedAppt!.Status);
        }

        [Fact]
        public async Task CancelConsultation_TransitionsToCancelled_WithReason()
        {
            var (context, dashboardCtrl, _) = await CreateSetupAsync(10);

            var appt = new Appointment
            {
                PatientId = 100,
                DoctorId = 10,
                AppointmentDatetime = DateTime.UtcNow,
                EndTime = DateTime.UtcNow.AddMinutes(15),
                Status = AppointmentStatus.InConsultation,
                ReasonForVisit = "Consultation",
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow
            };
            context.Appointments.Add(appt);
            await context.SaveChangesAsync();

            // Act
            var result = await dashboardCtrl.CancelConsultation(appt.Id, "Patient left chamber");

            // Assert
            var redirect = Assert.IsType<RedirectToActionResult>(result);
            Assert.Equal("Index", redirect.ActionName);

            var updatedAppt = await context.Appointments.FindAsync(appt.Id);
            Assert.Equal(AppointmentStatus.Cancelled, updatedAppt!.Status);
            Assert.Contains("Cancelled: Patient left chamber", updatedAppt.ReasonForVisit);
        }

        [Fact]
        public async Task CancelPrescription_PendingPrescription_SuccessfullyCancelled_AndBlocksDispense()
        {
            var (context, _, prescriptionsCtrl) = await CreateSetupAsync(10);

            var prescription = new Prescription
            {
                PatientId = 100,
                DoctorId = 10,
                Status = PrescriptionStatus.PendingPharmacy,
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow,
                PrescriptionItems = new List<PrescriptionItem>
                {
                    new() { MedicineId = 1, Quantity = 10, UnitPrice = 2.5m }
                }
            };
            context.Prescriptions.Add(prescription);
            await context.SaveChangesAsync();

            // Act: Cancel Prescription
            var cancelResult = await prescriptionsCtrl.Cancel(prescription.Id, "Doctor adjusted dosing plan");

            // Assert
            var updatedPrescription = await context.Prescriptions.FindAsync(prescription.Id);
            Assert.NotNull(updatedPrescription);
            Assert.Equal(PrescriptionStatus.Cancelled, updatedPrescription.Status);
            Assert.Equal("Doctor adjusted dosing plan", updatedPrescription.DiscontinuationReason);

            // Act: Pharmacist tries to dispense cancelled prescription
            ControllerTestHelper.SetupController(prescriptionsCtrl, TestPrincipalFactory.CreatePharmacist(35));
            var dispenseResult = await prescriptionsCtrl.Dispense(prescription.Id);

            // Assert
            Assert.Equal(PrescriptionStatus.Cancelled, updatedPrescription.Status);
            Assert.NotNull(prescriptionsCtrl.TempData["ErrorMessage"]);
        }

        [Fact]
        public async Task DiscontinuePrescription_DispensedPrescription_SuccessfullyDiscontinued()
        {
            var (context, _, prescriptionsCtrl) = await CreateSetupAsync(10);

            var prescription = new Prescription
            {
                PatientId = 100,
                DoctorId = 10,
                Status = PrescriptionStatus.Dispensed,
                DispensedAt = DateTime.UtcNow.AddDays(-1),
                CreatedAt = DateTime.UtcNow.AddDays(-1),
                UpdatedAt = DateTime.UtcNow.AddDays(-1),
                PrescriptionItems = new List<PrescriptionItem>
                {
                    new() { MedicineId = 1, Quantity = 10, UnitPrice = 2.5m, DurationDays = 30 }
                }
            };
            context.Prescriptions.Add(prescription);
            await context.SaveChangesAsync();

            // Act: Discontinue therapy
            var result = await prescriptionsCtrl.Discontinue(prescription.Id, "Patient developed skin rash");

            // Assert
            var updated = await context.Prescriptions.FindAsync(prescription.Id);
            Assert.NotNull(updated);
            Assert.Equal(PrescriptionStatus.Discontinued, updated.Status);
            Assert.Equal("Patient developed skin rash", updated.DiscontinuationReason);
        }

        [Fact]
        public async Task DoctorDashboard_Index_ExcludesStaleConsultationsOlderThan24Hours()
        {
            var (context, dashboardCtrl, _) = await CreateSetupAsync(10);

            // Active visit from 30 mins ago
            var freshAppt = new Appointment
            {
                PatientId = 100,
                DoctorId = 10,
                AppointmentDatetime = DateTime.UtcNow,
                EndTime = DateTime.UtcNow.AddMinutes(15),
                Status = AppointmentStatus.InConsultation,
                ReasonForVisit = "Active visit",
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow.AddMinutes(-30)
            };

            // Stale visit from 3 days ago
            var staleAppt = new Appointment
            {
                PatientId = 101,
                DoctorId = 10,
                AppointmentDatetime = DateTime.UtcNow.AddDays(-3),
                EndTime = DateTime.UtcNow.AddDays(-3).AddMinutes(15),
                Status = AppointmentStatus.InConsultation,
                ReasonForVisit = "Old visit",
                CreatedAt = DateTime.UtcNow.AddDays(-3),
                UpdatedAt = DateTime.UtcNow.AddDays(-3)
            };

            context.Appointments.AddRange(freshAppt, staleAppt);
            await context.SaveChangesAsync();

            // Act
            var result = await dashboardCtrl.Index();

            // Assert
            var viewResult = Assert.IsType<ViewResult>(result);
            var model = Assert.IsAssignableFrom<IEnumerable<Appointment>>(viewResult.Model).ToList();

            Assert.Contains(model, a => a.Id == freshAppt.Id);
            Assert.DoesNotContain(model, a => a.Id == staleAppt.Id);
        }

        [Fact]
        public async Task CompleteConsultation_WithPrescriptionItems_PersistsBothRecordsAndCompletesAppointment()
        {
            var (context, dashboardCtrl, _) = await CreateSetupAsync(10);

            var appt = new Appointment
            {
                PatientId = 100,
                DoctorId = 10,
                AppointmentDatetime = DateTime.UtcNow,
                EndTime = DateTime.UtcNow.AddMinutes(15),
                Status = AppointmentStatus.InConsultation,
                ReasonForVisit = "Follow-up",
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow
            };
            context.Appointments.Add(appt);
            await context.SaveChangesAsync();

            var submitModel = new ClinicalCockpitSubmitModel
            {
                AppointmentId = appt.Id,
                PatientId = 100,
                Diagnosis = "Essential Hypertension",
                ChiefComplaint = "Headache",
                Treatment = "Rest and medication",
                PrescriptionItems = new List<CockpitPrescriptionItemInput>
                {
                    new() { MedicineId = 1, Quantity = 10, DoseMorning = 1, DoseAfternoon = 0, DoseEvening = 1, DoseUnit = DoseUnit.Tablet, DurationDays = 5 }
                }
            };

            var result = await dashboardCtrl.CompleteConsultation(submitModel);

            var redirect = Assert.IsType<RedirectToActionResult>(result);
            Assert.Equal("Index", redirect.ActionName);

            var updatedAppt = await context.Appointments.FindAsync(appt.Id);
            Assert.Equal(AppointmentStatus.Completed, updatedAppt!.Status);

            var record = await context.MedicalRecords.FirstOrDefaultAsync(r => r.AppointmentId == appt.Id);
            Assert.NotNull(record);
            Assert.Equal("Essential Hypertension", record.Diagnosis);

            var prescription = await context.Prescriptions
                .Include(p => p.PrescriptionItems)
                .FirstOrDefaultAsync(p => p.AppointmentId == appt.Id);
            Assert.NotNull(prescription);
            Assert.Single(prescription.PrescriptionItems);
            Assert.Equal(1, prescription.PrescriptionItems.First().MedicineId);
        }

        [Fact]
        public async Task CompleteConsultation_RawFormMedicineMismatch_RejectsAndReturnsWarning()
        {
            var (context, dashboardCtrl, _) = await CreateSetupAsync(10);

            var appt = new Appointment
            {
                PatientId = 100,
                DoctorId = 10,
                AppointmentDatetime = DateTime.UtcNow,
                EndTime = DateTime.UtcNow.AddMinutes(15),
                Status = AppointmentStatus.InConsultation,
                ReasonForVisit = "Consultation",
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow
            };
            context.Appointments.Add(appt);
            await context.SaveChangesAsync();

            // Simulate raw form having medicine inputs, but model binding resulted in empty PrescriptionItems
            var httpContext = dashboardCtrl.ControllerContext.HttpContext;
            httpContext.Request.ContentType = "application/x-www-form-urlencoded";
            httpContext.Request.Form = new Microsoft.AspNetCore.Http.FormCollection(new Dictionary<string, Microsoft.Extensions.Primitives.StringValues>
            {
                ["PrescriptionItems[0].MedicineId"] = "1"
            });

            var submitModel = new ClinicalCockpitSubmitModel
            {
                AppointmentId = appt.Id,
                PatientId = 100,
                Diagnosis = "Mild Fever",
                PrescriptionItems = new List<CockpitPrescriptionItemInput>() // Empty due to binding drop
            };

            var result = await dashboardCtrl.CompleteConsultation(submitModel);

            var redirect = Assert.IsType<RedirectToActionResult>(result);
            Assert.Equal("Cockpit", redirect.ActionName);
            Assert.NotNull(dashboardCtrl.TempData["ErrorMessage"]);
            Assert.Contains("error occurred while binding prescription items", dashboardCtrl.TempData["ErrorMessage"]!.ToString()!);
        }

        [Fact]
        public async Task Discontinue_FromCockpitWithReturnUrl_RedirectsBackToCockpitAndCancelsPendingOrDiscontinuesDispensed()
        {
            var (context, _, prescriptionsCtrl) = await CreateSetupAsync(10);

            var pendingRx = new Prescription
            {
                PatientId = 100,
                DoctorId = 10,
                Status = PrescriptionStatus.PendingPharmacy,
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow,
                PrescriptionItems = new List<PrescriptionItem>
                {
                    new() { MedicineId = 1, Quantity = 10, UnitPrice = 2m, DurationDays = 5 }
                }
            };
            var dispensedRx = new Prescription
            {
                PatientId = 100,
                DoctorId = 10,
                Status = PrescriptionStatus.Dispensed,
                DispensedAt = DateTime.UtcNow.AddDays(-1),
                CreatedAt = DateTime.UtcNow.AddDays(-1),
                UpdatedAt = DateTime.UtcNow.AddDays(-1),
                PrescriptionItems = new List<PrescriptionItem>
                {
                    new() { MedicineId = 2, Quantity = 6, UnitPrice = 3m, DurationDays = 5 }
                }
            };
            context.Prescriptions.AddRange(pendingRx, dispensedRx);
            await context.SaveChangesAsync();

            // Minimal IUrlHelper stub that validates local URLs cleanly
            prescriptionsCtrl.Url = new SimpleLocalUrlHelper();

            var cockpitUrl = "/DoctorDashboard/Cockpit/42";

            // Pending active regimen -> cancelled and redirected straight back to Cockpit
            var r1 = await prescriptionsCtrl.Discontinue(pendingRx.Id, "Discontinued during consultation", cockpitUrl);
            var local1 = Assert.IsType<LocalRedirectResult>(r1);
            Assert.Equal(cockpitUrl, local1.Url);
            Assert.Equal(PrescriptionStatus.Cancelled, (await context.Prescriptions.AsNoTracking().FirstAsync(p => p.Id == pendingRx.Id)).Status);

            // Dispensed active regimen -> discontinued and redirected straight back to Cockpit
            var r2 = await prescriptionsCtrl.Discontinue(dispensedRx.Id, "Discontinued during consultation", cockpitUrl);
            var local2 = Assert.IsType<LocalRedirectResult>(r2);
            Assert.Equal(cockpitUrl, local2.Url);
            Assert.Equal(PrescriptionStatus.Discontinued, (await context.Prescriptions.AsNoTracking().FirstAsync(p => p.Id == dispensedRx.Id)).Status);

            // AJAX request from Cockpit returns JSON without full-page redirect (preserves unsaved form inputs)
            var ajaxRx = new Prescription
            {
                PatientId = 100,
                DoctorId = 10,
                Status = PrescriptionStatus.Dispensed,
                DispensedAt = DateTime.UtcNow.AddDays(-1),
                CreatedAt = DateTime.UtcNow.AddDays(-1),
                UpdatedAt = DateTime.UtcNow.AddDays(-1),
                PrescriptionItems = new List<PrescriptionItem>
                {
                    new() { MedicineId = 1, Quantity = 6, UnitPrice = 2m, DurationDays = 5 }
                }
            };
            context.Prescriptions.Add(ajaxRx);
            await context.SaveChangesAsync();

            prescriptionsCtrl.ControllerContext.HttpContext.Request.Headers["X-Requested-With"] = "XMLHttpRequest";
            var ajaxResult = await prescriptionsCtrl.Discontinue(ajaxRx.Id, "Discontinued via AJAX", cockpitUrl);
            var jsonResult = Assert.IsType<JsonResult>(ajaxResult);
            var jsonText = System.Text.Json.JsonSerializer.Serialize(jsonResult.Value);
            Assert.Contains("\"ok\":true", jsonText);
            Assert.Equal(PrescriptionStatus.Discontinued, (await context.Prescriptions.AsNoTracking().FirstAsync(p => p.Id == ajaxRx.Id)).Status);
        }

        [Fact]
        public async Task DoctorPrescribing_OutOfStockMedicine_DoesNotExposeStockWarningToDoctor()
        {
            var (context, _, prescriptionsCtrl) = await CreateSetupAsync(10);

            var zeroStockMed = new Medicine
            {
                Id = 99,
                Name = "ZeroStockMed 500mg",
                GenericName = "UniqueGeneric",
                Strength = "500mg",
                UnitPrice = 10m,
                StockQuantity = 0,
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow
            };
            context.Medicines.Add(zeroStockMed);
            await context.SaveChangesAsync();

            var json = System.Text.Json.JsonSerializer.Serialize(new[]
            {
                new { medicineId = 99, quantity = 10, doseUnit = "Tablet" }
            });
            var result = await prescriptionsCtrl.CheckSafety(100, json);
            var jsonResult = Assert.IsType<JsonResult>(result);
            var serialized = System.Text.Json.JsonSerializer.Serialize(jsonResult.Value);
            Assert.DoesNotContain("Insufficient Stock", serialized);
        }

        [Fact]
        public async Task CompleteConsultation_AutoCalculatesQuantityFromScheduleAndDuration()
        {
            var (context, dashboardCtrl, _) = await CreateSetupAsync(10);

            var syrupMed = new Medicine
            {
                Id = 98,
                Name = "Ambrox Syrup",
                GenericName = "Ambroxol",
                Strength = "15mg/5ml",
                UnitPrice = 60m,
                StockQuantity = 30,
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow
            };
            context.Medicines.Add(syrupMed);

            var appt = new Appointment
            {
                PatientId = 100,
                DoctorId = 10,
                AppointmentDatetime = DateTime.UtcNow,
                EndTime = DateTime.UtcNow.AddMinutes(15),
                Status = AppointmentStatus.InConsultation,
                ReasonForVisit = "Fever",
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow
            };
            context.Appointments.Add(appt);
            await context.SaveChangesAsync();

            var submitModel = new ClinicalCockpitSubmitModel
            {
                AppointmentId = appt.Id,
                PatientId = 100,
                Diagnosis = "Viral Fever",
                PrescriptionItems = new List<CockpitPrescriptionItemInput>
                {
                    // 1+1+1 Tablet x 5 days -> auto 15 (even if Quantity passed as 0)
                    new() { MedicineId = 1, Quantity = 0, DoseMorning = 1m, DoseAfternoon = 1m, DoseEvening = 1m, DoseUnit = DoseUnit.Tablet, DurationDays = 5, Route = MedicationRoute.Oral },
                    // 5+0+5 Ml (syrup) x 5 days -> auto 1 bottle/pack
                    new() { MedicineId = syrupMed.Id, Quantity = 0, DoseMorning = 5m, DoseAfternoon = 0m, DoseEvening = 5m, DoseUnit = DoseUnit.Ml, DurationDays = 5, Route = MedicationRoute.Oral }
                }
            };

            var result = await dashboardCtrl.CompleteConsultation(submitModel);
            var redirect = Assert.IsType<RedirectToActionResult>(result);
            Assert.Equal("Index", redirect.ActionName);

            var rx = await context.Prescriptions
                .AsNoTracking()
                .Include(p => p.PrescriptionItems)
                .FirstAsync(p => p.AppointmentId == appt.Id);

            var solidItem = rx.PrescriptionItems.First(i => i.MedicineId == 1);
            var liquidItem = rx.PrescriptionItems.First(i => i.MedicineId == syrupMed.Id);
            Assert.Equal(15, solidItem.Quantity);
            Assert.Equal(1, liquidItem.Quantity);
            Assert.Equal(2, PrescriptionItem.CalculateQuantity(0.5m, 0m, 0m, 3, DoseUnit.Tablet)); // ceil(1.5) = 2
        }

        private sealed class SimpleLocalUrlHelper : Microsoft.AspNetCore.Mvc.IUrlHelper
        {
            public ActionContext ActionContext => new();
            public string? Action(Microsoft.AspNetCore.Mvc.Routing.UrlActionContext actionContext) => null;
            public string? Content(string? contentPath) => contentPath;
            public bool IsLocalUrl(string? url) => !string.IsNullOrEmpty(url) && url.StartsWith("/") && !url.StartsWith("//");
            public string? Link(string? routeName, object? values) => null;
            public string? RouteUrl(Microsoft.AspNetCore.Mvc.Routing.UrlRouteContext routeContext) => null;
        }
    }
}
