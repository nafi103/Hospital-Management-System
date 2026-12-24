using System;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using HospitalManagementSystem.Controllers;
using HospitalManagementSystem.Models;
using HospitalManagementSystem.Services;
using HospitalManagementSystem.Tests.Fixtures;
using HospitalManagementSystem.Tests.Helpers;
using Xunit;

namespace HospitalManagementSystem.Tests.Security
{
    public class AiReviewSecurityTests
    {
        private class DummyClinicalAiService : IClinicalAiService
        {
            public Task<AiSuggestion> GenerateCaseSummaryAsync(int patientId, int requestedByUserId, string streamId, CancellationToken ct = default) =>
                Task.FromResult(new AiSuggestion { Id = 999, PatientId = patientId });

            public Task<AiSuggestion> GeneratePatientInstructionsAsync(int prescriptionId, int requestedByUserId, string streamId, CancellationToken ct = default) =>
                Task.FromResult(new AiSuggestion { Id = 999, PatientId = 100 });
        }

        private async Task<(ApplicationDbContext Context, AiReviewController Controller)> CreateTestSetupAsync(ClaimsPrincipal user, bool grantCareRelationshipForDoctor10 = true)
        {
            var context = await TestDbContextFactory.CreateSeededDbContextAsync();
            if (grantCareRelationshipForDoctor10)
            {
                context.Appointments.Add(new Appointment
                {
                    PatientId = 100,
                    DoctorId = 10,
                    AppointmentDatetime = DateTime.UtcNow.AddHours(-1),
                    EndTime = DateTime.UtcNow.AddMinutes(-45),
                    ReasonForVisit = "Follow-up",
                    Status = AppointmentStatus.InConsultation,
                    CreatedAt = DateTime.UtcNow,
                    UpdatedAt = DateTime.UtcNow
                });
                await context.SaveChangesAsync();
            }

            var controller = new AiReviewController(context, new DummyClinicalAiService(), new ClinicalAccessService(context));
            ControllerTestHelper.SetupController(controller, user);
            return (context, controller);
        }

        [Fact]
        public async Task Accept_ValidPendingSuggestion_TransitionsToAccepted()
        {
            // Arrange
            var (context, controller) = await CreateTestSetupAsync(TestPrincipalFactory.CreateDoctor(doctorId: 10, username: "dr_alice"));

            var suggestion = new AiSuggestion
            {
                Id = 10,
                PatientId = 100,
                SuggestionType = AiSuggestionType.CaseSummary,
                PayloadJson = "{\"summary\": \"Initial draft\"}",
                Verdict = AiSuggestionVerdict.Pending,
                CreatedAt = DateTime.UtcNow
            };
            context.AiSuggestions.Add(suggestion);
            await context.SaveChangesAsync();

            // Act
            var result = await controller.Accept(10, returnUrl: null);

            // Assert
            var redirectResult = Assert.IsType<RedirectToActionResult>(result);
            Assert.Equal("Details", redirectResult.ActionName);
            Assert.Equal("Patients", redirectResult.ControllerName);
            Assert.Equal("AI suggestion accepted.", controller.TempData["SuccessMessage"]);

            var updated = await context.AiSuggestions.FindAsync(10);
            Assert.NotNull(updated);
            Assert.Equal(AiSuggestionVerdict.Accepted, updated.Verdict);
            Assert.Equal(10, updated.ReviewedById);
            Assert.NotNull(updated.ReviewedAt);
        }

        [Fact]
        public async Task Reject_ValidPendingSuggestion_TransitionsToRejected()
        {
            // Arrange
            var (context, controller) = await CreateTestSetupAsync(TestPrincipalFactory.CreateDoctor(doctorId: 10, username: "dr_alice"));

            var suggestion = new AiSuggestion
            {
                Id = 11,
                PatientId = 100,
                SuggestionType = AiSuggestionType.CaseSummary,
                PayloadJson = "{\"summary\": \"Inaccurate draft\"}",
                Verdict = AiSuggestionVerdict.Pending,
                CreatedAt = DateTime.UtcNow
            };
            context.AiSuggestions.Add(suggestion);
            await context.SaveChangesAsync();

            // Act
            var result = await controller.Reject(11, returnUrl: null);

            // Assert
            var redirectResult = Assert.IsType<RedirectToActionResult>(result);
            Assert.Equal("AI suggestion rejected.", controller.TempData["SuccessMessage"]);

            var updated = await context.AiSuggestions.FindAsync(11);
            Assert.NotNull(updated);
            Assert.Equal(AiSuggestionVerdict.Rejected, updated.Verdict);
            Assert.Equal(10, updated.ReviewedById);
            Assert.NotNull(updated.ReviewedAt);
        }

        [Fact]
        public async Task Edit_ValidPendingSuggestion_TransitionsToEdited_AndRendersEditedPayload()
        {
            // Arrange
            var (context, controller) = await CreateTestSetupAsync(TestPrincipalFactory.CreateDoctor(doctorId: 10, username: "dr_alice"));

            var suggestion = new AiSuggestion
            {
                Id = 12,
                PatientId = 100,
                SuggestionType = AiSuggestionType.CaseSummary,
                PayloadJson = "{\"narrativeText\":\"**Original AI Draft**\\n- Old bullet [[rec:1]]\",\"citedRecordIds\":[1]}",
                SourceRecordIds = "[1]",
                Verdict = AiSuggestionVerdict.Pending,
                CreatedAt = DateTime.UtcNow
            };
            context.AiSuggestions.Add(suggestion);
            await context.SaveChangesAsync();

            // Act: Doctor edits narrative and tries adding a valid citation [1] and a forged citation [999]
            var editedJson = "{\"narrativeText\":\"**Doctor Corrected**\\n- Verified fact [[rec:1]] [[rec:999]]\",\"citedRecordIds\":[1,999]}";
            var result = await controller.Edit(12, editedJson, returnUrl: null);

            // Assert
            Assert.IsType<RedirectToActionResult>(result);
            Assert.Equal("Edited AI suggestion saved.", controller.TempData["SuccessMessage"]);

            var updated = await context.AiSuggestions.FindAsync(12);
            Assert.NotNull(updated);
            Assert.Equal(AiSuggestionVerdict.Edited, updated.Verdict);
            Assert.Contains("Doctor Corrected", updated.EditedPayloadJson);
            Assert.DoesNotContain("[[rec:999]]", updated.EditedPayloadJson);
            Assert.Equal(10, updated.ReviewedById);
            Assert.NotNull(updated.ReviewedAt);

            var rendered = AiNarrativeRenderer.RenderCitedNarrative(updated)?.ToString();
            Assert.NotNull(rendered);
            Assert.Contains("Doctor Corrected", rendered);
            Assert.DoesNotContain("Original AI Draft", rendered);
        }

        [Fact]
        public async Task Edit_InvalidJson_IsRejectedWithoutChangingVerdict()
        {
            var (context, controller) = await CreateTestSetupAsync(TestPrincipalFactory.CreateDoctor(doctorId: 10, username: "dr_alice"));
            context.AiSuggestions.Add(new AiSuggestion
            {
                Id = 16,
                PatientId = 100,
                SuggestionType = AiSuggestionType.CaseSummary,
                PayloadJson = "{\"NarrativeText\":\"Draft\",\"CitedRecordIds\":[]}",
                Verdict = AiSuggestionVerdict.Pending,
                CreatedAt = DateTime.UtcNow
            });
            await context.SaveChangesAsync();

            await controller.Edit(16, "{not-valid-json", returnUrl: null);

            Assert.Contains("Invalid JSON", controller.TempData["ErrorMessage"]?.ToString());
            Assert.Equal(AiSuggestionVerdict.Pending, (await context.AiSuggestions.FindAsync(16))!.Verdict);
        }

        [Fact]
        public async Task Edit_EmptyPayload_IsRejectedWithErrorMessage()
        {
            // Arrange
            var (context, controller) = await CreateTestSetupAsync(TestPrincipalFactory.CreateDoctor(doctorId: 10, username: "dr_alice"));

            var suggestion = new AiSuggestion
            {
                Id = 13,
                PatientId = 100,
                SuggestionType = AiSuggestionType.CaseSummary,
                PayloadJson = "{\"summary\": \"Draft\"}",
                Verdict = AiSuggestionVerdict.Pending,
                CreatedAt = DateTime.UtcNow
            };
            context.AiSuggestions.Add(suggestion);
            await context.SaveChangesAsync();

            // Act: Submit empty string
            var result = await controller.Edit(13, "   ", returnUrl: null);

            // Assert
            var redirectResult = Assert.IsType<RedirectToActionResult>(result);
            Assert.Equal("Edited payload content cannot be empty.", controller.TempData["ErrorMessage"]);

            var dbRow = await context.AiSuggestions.FindAsync(13);
            Assert.NotNull(dbRow);
            Assert.Equal(AiSuggestionVerdict.Pending, dbRow.Verdict);
        }

        [Fact]
        public async Task Accept_AlreadyAcceptedSuggestion_IsRejectedByStateMachine()
        {
            // Arrange: Suggestion is already Accepted
            var (context, controller) = await CreateTestSetupAsync(TestPrincipalFactory.CreateDoctor(doctorId: 10, username: "dr_alice"));

            var suggestion = new AiSuggestion
            {
                Id = 14,
                PatientId = 100,
                SuggestionType = AiSuggestionType.CaseSummary,
                PayloadJson = "{\"summary\": \"Accepted draft\"}",
                Verdict = AiSuggestionVerdict.Accepted,
                ReviewedById = 10,
                ReviewedAt = DateTime.UtcNow.AddMinutes(-30),
                CreatedAt = DateTime.UtcNow.AddHours(-1)
            };
            context.AiSuggestions.Add(suggestion);
            await context.SaveChangesAsync();

            // Act: Try to accept again
            var result = await controller.Accept(14, returnUrl: null);

            // Assert: Rejected by state machine
            var redirectResult = Assert.IsType<RedirectToActionResult>(result);
            var error = controller.TempData["ErrorMessage"]?.ToString();
            Assert.NotNull(error);
            Assert.Contains("already been reviewed (Accepted) and cannot be modified", error);
        }

        [Fact]
        public async Task Reject_AlreadyRejectedSuggestion_IsRejectedByStateMachine()
        {
            // Arrange: Suggestion is already Rejected
            var (context, controller) = await CreateTestSetupAsync(TestPrincipalFactory.CreateDoctor(doctorId: 10, username: "dr_alice"));

            var suggestion = new AiSuggestion
            {
                Id = 15,
                PatientId = 100,
                SuggestionType = AiSuggestionType.CaseSummary,
                PayloadJson = "{\"summary\": \"Rejected draft\"}",
                Verdict = AiSuggestionVerdict.Rejected,
                ReviewedById = 10,
                ReviewedAt = DateTime.UtcNow.AddMinutes(-30),
                CreatedAt = DateTime.UtcNow.AddHours(-1)
            };
            context.AiSuggestions.Add(suggestion);
            await context.SaveChangesAsync();

            // Act: Try to reject again
            var result = await controller.Reject(15, returnUrl: null);

            // Assert: Rejected by state machine
            var redirectResult = Assert.IsType<RedirectToActionResult>(result);
            var error = controller.TempData["ErrorMessage"]?.ToString();
            Assert.NotNull(error);
            Assert.Contains("already been reviewed (Rejected) and cannot be modified", error);
        }

        [Fact]
        public async Task Accept_CallerWithoutUserIdClaim_ReturnsForbid()
        {
            // Arrange: Principal without UserId claim
            var claims = new[] { new Claim(ClaimTypes.Name, "invalid_user"), new Claim(ClaimTypes.Role, "Doctor") };
            var principal = new ClaimsPrincipal(new ClaimsIdentity(claims, "TestAuth"));

            var (context, controller) = await CreateTestSetupAsync(principal);

            // Act
            var result = await controller.Accept(1, returnUrl: null);

            // Assert
            Assert.IsType<ForbidResult>(result);
        }

        [Fact]
        public async Task Accept_And_RenderSuggestion_DoctorWithoutCareRelationship_ReturnsForbid()
        {
            // Arrange: Dr Alice (10) has care relationship with Patient 100; Dr Bob (11) does not.
            var (context, _) = await CreateTestSetupAsync(TestPrincipalFactory.CreateDoctor(doctorId: 10, username: "dr_alice"));
            var suggestion = new AiSuggestion
            {
                Id = 99,
                PatientId = 100,
                SuggestionType = AiSuggestionType.CaseSummary,
                PayloadJson = "{\"summary\": \"Sensitive draft\"}",
                Verdict = AiSuggestionVerdict.Pending,
                CreatedAt = DateTime.UtcNow
            };
            context.AiSuggestions.Add(suggestion);
            await context.SaveChangesAsync();

            var bobController = new AiReviewController(context, new DummyClinicalAiService(), new ClinicalAccessService(context));
            ControllerTestHelper.SetupController(bobController, TestPrincipalFactory.CreateDoctor(doctorId: 11, username: "dr_bob"));

            Assert.IsType<ForbidResult>(await bobController.GenerateCaseSummary(100, "stream-1"));
            Assert.IsType<ForbidResult>(await bobController.RenderSuggestion(99));
            Assert.IsType<ForbidResult>(await bobController.Accept(99, returnUrl: null));
            Assert.IsType<ForbidResult>(await bobController.Reject(99, returnUrl: null));
            Assert.IsType<ForbidResult>(await bobController.Edit(99, "{\"summary\":\"tampered\"}", returnUrl: null));

            var unchanged = await context.AiSuggestions.FindAsync(99);
            Assert.Equal(AiSuggestionVerdict.Pending, unchanged!.Verdict);
        }

        [Fact]
        public async Task PatientAllergies_CrossDoctor_ReturnsForbid()
        {
            var context = await TestDbContextFactory.CreateSeededDbContextAsync();
            var allergy = new PatientAllergy
            {
                Id = 50,
                PatientId = 100,
                Substance = "Penicillin",
                Severity = AllergySeverity.Severe,
                RecordedById = 10,
                CreatedAt = DateTime.UtcNow
            };
            context.PatientAllergies.Add(allergy);
            await context.SaveChangesAsync();

            var bobAllergyController = new PatientAllergiesController(context, new ClinicalAccessService(context));
            ControllerTestHelper.SetupController(bobAllergyController, TestPrincipalFactory.CreateDoctor(doctorId: 11, username: "dr_bob"));

            Assert.IsType<ForbidResult>(await bobAllergyController.Create(100, "Aspirin", "Rash", AllergySeverity.Mild, null));
            Assert.IsType<ForbidResult>(await bobAllergyController.Delete(50));
            Assert.NotNull(await context.PatientAllergies.FindAsync(50));
        }
    }
}
