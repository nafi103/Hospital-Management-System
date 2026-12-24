using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using HospitalManagementSystem.Controllers;
using HospitalManagementSystem.Models;
using HospitalManagementSystem.Models.ViewModels;
using HospitalManagementSystem.Services;
using HospitalManagementSystem.Tests.Fixtures;
using HospitalManagementSystem.Tests.Helpers;
using Xunit;

namespace HospitalManagementSystem.Tests.Integration
{
    public class PharmacyDispensingIntegrationTests
    {
        private async Task<(ApplicationDbContext Context, PrescriptionsController Controller)> CreateTestSetupAsync()
        {
            var context = await TestDbContextFactory.CreateSeededDbContextAsync();
            var pharmacy = new PharmacyDispenseService(context, new ClinicalAccessService(context), NullLogger<PharmacyDispenseService>.Instance);
            var controller = new PrescriptionsController(context, pharmacy);
            ControllerTestHelper.SetupController(controller, TestPrincipalFactory.CreatePharmacist(pharmacistId: 35));
            return (context, controller);
        }

        [Fact]
        public async Task Dispense_ValidPrescription_DeductsStockAtomicallyAndMarksDispensed()
        {
            // Arrange
            var (context, controller) = await CreateTestSetupAsync();

            var prescription = new Prescription
            {
                PatientId = 100,
                DoctorId = 10,
                Status = PrescriptionStatus.PendingPharmacy,
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow,
                PrescriptionItems = new List<PrescriptionItem>
                {
                    new PrescriptionItem { MedicineId = 1, Quantity = 10, DoseMorning = 1, DoseEvening = 1, DurationDays = 5 }, // Napa (Stock: 100)
                    new PrescriptionItem { MedicineId = 2, Quantity = 5, DoseMorning = 1, DurationDays = 5 }   // Ace (Stock: 50)
                }
            };
            context.Prescriptions.Add(prescription);
            await context.SaveChangesAsync();

            // Act
            var result = await controller.Dispense(prescription.Id);

            // Assert
            var redirectResult = Assert.IsType<RedirectToActionResult>(result);
            Assert.Equal(nameof(PrescriptionsController.Details), redirectResult.ActionName);
            Assert.Equal("Medicines dispensed successfully. Stock has been updated.", controller.TempData["SuccessMessage"]);

            // Reload from context
            var updatedPrescription = await context.Prescriptions.AsNoTracking().FirstOrDefaultAsync(p => p.Id == prescription.Id);
            Assert.NotNull(updatedPrescription);
            Assert.Equal(PrescriptionStatus.Dispensed, updatedPrescription.Status);
            Assert.Equal(35, updatedPrescription.DispensedById);
            Assert.NotNull(updatedPrescription.DispensedAt);

            var med1 = await context.Medicines.AsNoTracking().FirstOrDefaultAsync(m => m.Id == 1);
            var med2 = await context.Medicines.AsNoTracking().FirstOrDefaultAsync(m => m.Id == 2);
            Assert.Equal(90, med1!.StockQuantity); // 100 - 10
            Assert.Equal(45, med2!.StockQuantity); // 50 - 5

            var dbItems = await context.PrescriptionItems.AsNoTracking()
                .Where(pi => pi.PrescriptionId == prescription.Id)
                .OrderBy(pi => pi.MedicineId)
                .ToListAsync();
            Assert.Equal(10, dbItems[0].DispensedQuantity);
            Assert.Equal(5, dbItems[1].DispensedQuantity);
        }

        [Fact]
        public async Task Dispense_PartialByDaysAndSkippedItem_DeductsOnlySelectedQuantitiesAndSetsDispensedQuantity()
        {
            var (context, controller) = await CreateTestSetupAsync();

            var prescription = new Prescription
            {
                PatientId = 100,
                DoctorId = 10,
                Status = PrescriptionStatus.PendingPharmacy,
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow,
                PrescriptionItems = new List<PrescriptionItem>
                {
                    new PrescriptionItem { MedicineId = 1, Quantity = 14, UnitPrice = 2.00m, DoseMorning = 1, DoseEvening = 1, DurationDays = 7 }, // Napa (Stock: 100)
                    new PrescriptionItem { MedicineId = 2, Quantity = 7, UnitPrice = 5.00m, DoseMorning = 1, DurationDays = 7 }                     // Ace (Stock: 50)
                }
            };
            context.Prescriptions.Add(prescription);
            await context.SaveChangesAsync();

            var itemNapa = prescription.PrescriptionItems.First(i => i.MedicineId == 1);
            var itemAce = prescription.PrescriptionItems.First(i => i.MedicineId == 2);

            // Patient buys only 3 days of Napa (6 units) and skips Ace (already has it at home)
            var result = await controller.Dispense(prescription.Id, new List<PrescriptionsController.DispenseItemInput>
            {
                new() { PrescriptionItemId = itemNapa.Id, Selected = true, Quantity = 6 },
                new() { PrescriptionItemId = itemAce.Id, Selected = false, Quantity = 7 }
            });

            var redirectResult = Assert.IsType<RedirectToActionResult>(result);
            Assert.Equal(nameof(PrescriptionsController.Details), redirectResult.ActionName);
            Assert.Contains("partial fulfillment: 6 of 21", controller.TempData["SuccessMessage"]?.ToString());

            var med1 = await context.Medicines.AsNoTracking().FirstAsync(m => m.Id == 1);
            var med2 = await context.Medicines.AsNoTracking().FirstAsync(m => m.Id == 2);
            Assert.Equal(94, med1.StockQuantity); // 100 - 6
            Assert.Equal(50, med2.StockQuantity); // unchanged (skipped)

            var dbNapa = await context.PrescriptionItems.AsNoTracking().FirstAsync(i => i.Id == itemNapa.Id);
            var dbAce = await context.PrescriptionItems.AsNoTracking().FirstAsync(i => i.Id == itemAce.Id);
            Assert.Equal(14, dbNapa.Quantity);           // prescribed unchanged
            Assert.Equal(6, dbNapa.DispensedQuantity);   // partially dispensed
            Assert.Equal(6, dbNapa.EffectiveDispensedQuantity);
            Assert.Equal(7, dbAce.Quantity);             // prescribed unchanged
            Assert.Equal(0, dbAce.DispensedQuantity);    // skipped
            Assert.Equal(0, dbAce.EffectiveDispensedQuantity);
        }

        [Fact]
        public async Task Dispense_PartialPrescription_BillingUsesDispensedQuantityNotPrescribedQuantity()
        {
            var (context, controller) = await CreateTestSetupAsync();

            var prescription = new Prescription
            {
                PatientId = 100,
                DoctorId = 10,
                Status = PrescriptionStatus.PendingPharmacy,
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow,
                PrescriptionItems = new List<PrescriptionItem>
                {
                    new PrescriptionItem { MedicineId = 1, Quantity = 10, UnitPrice = 2.50m, DoseMorning = 1, DoseEvening = 1, DurationDays = 5 }, // full: 25.00
                    new PrescriptionItem { MedicineId = 2, Quantity = 5, UnitPrice = 10.00m, DoseMorning = 1, DurationDays = 5 }                    // full: 50.00
                }
            };
            context.Prescriptions.Add(prescription);
            await context.SaveChangesAsync();

            var itemNapa = prescription.PrescriptionItems.First(i => i.MedicineId == 1);
            var itemAce = prescription.PrescriptionItems.First(i => i.MedicineId == 2);

            await controller.Dispense(prescription.Id, new List<PrescriptionsController.DispenseItemInput>
            {
                new() { PrescriptionItemId = itemNapa.Id, Selected = true, Quantity = 4 },  // 4 * 2.50 = 10.00
                new() { PrescriptionItemId = itemAce.Id, Selected = false, Quantity = 5 }   // skipped = 0.00
            });

            var ledger = new LedgerIntegrityService(context, NullLogger<LedgerIntegrityService>.Instance);
            var billingService = new BillingService(context, ledger, NullLogger<BillingService>.Instance);
            var billResult = await billingService.CreateBillAsync(
                patientId: 100,
                admissionId: null,
                discountAmount: 0m,
                items: new List<BillItemInput>
                {
                    new(DepartmentType.Pharmacy, $"Prescription #{prescription.Id}", 999m, PrescriptionId: prescription.Id)
                },
                createdByUserId: 30,
                isAdmin: false);

            Assert.True(billResult.Succeeded, billResult.ErrorMessage);
            Assert.Equal(10.00m, billResult.Value!.NetTotal);
        }

        [Fact]
        public async Task Dispense_PartialPrescription_PreservesOriginalQuantityAndHmacSignature()
        {
            var (context, controller) = await CreateTestSetupAsync();
            var config = new Microsoft.Extensions.Configuration.ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["PrescriptionSecurity:SecretKey"] = "unit-test-secret-key-at-least-32-bytes-long!!"
                })
                .Build();
            var security = new PrescriptionSecurityService(config);

            var prescription = new Prescription
            {
                PatientId = 100,
                DoctorId = 10,
                Status = PrescriptionStatus.PendingPharmacy,
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow,
                PrescriptionItems = new List<PrescriptionItem>
                {
                    new PrescriptionItem { MedicineId = 1, Quantity = 10, UnitPrice = 2.00m, DoseMorning = 1, DoseEvening = 1, DurationDays = 5 }
                }
            };
            context.Prescriptions.Add(prescription);
            await context.SaveChangesAsync();

            var digestBefore = security.ComputeContentDigest(prescription);
            var sigBefore = security.GenerateSignature(prescription.Id, "PT-100", prescription.CreatedAt, prescription.DoctorId, digestBefore);

            var item = prescription.PrescriptionItems.First();
            await controller.Dispense(prescription.Id, new List<PrescriptionsController.DispenseItemInput>
            {
                new() { PrescriptionItemId = item.Id, Selected = true, Quantity = 4 }
            });

            var reloaded = await context.Prescriptions.AsNoTracking()
                .Include(p => p.PrescriptionItems)
                .FirstAsync(p => p.Id == prescription.Id);
            var digestAfter = security.ComputeContentDigest(reloaded);
            Assert.Equal(digestBefore, digestAfter);
            Assert.True(security.VerifySignature(reloaded.Id, "PT-100", reloaded.CreatedAt, sigBefore, reloaded.DoctorId, digestAfter));
        }

        [Fact]
        public async Task Dispense_AllItemsSkippedOrZero_IsRejectedAndLeavesPrescriptionPending()
        {
            var (context, controller) = await CreateTestSetupAsync();

            var prescription = new Prescription
            {
                PatientId = 100,
                DoctorId = 10,
                Status = PrescriptionStatus.PendingPharmacy,
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow,
                PrescriptionItems = new List<PrescriptionItem>
                {
                    new PrescriptionItem { MedicineId = 1, Quantity = 10, DoseMorning = 1, DoseEvening = 1, DurationDays = 5 }
                }
            };
            context.Prescriptions.Add(prescription);
            await context.SaveChangesAsync();

            var item = prescription.PrescriptionItems.First();
            var result = await controller.Dispense(prescription.Id, new List<PrescriptionsController.DispenseItemInput>
            {
                new() { PrescriptionItemId = item.Id, Selected = false, Quantity = 10 }
            });

            Assert.IsType<RedirectToActionResult>(result);
            Assert.Contains("at least one medicine", controller.TempData["ErrorMessage"]?.ToString());

            var dbRx = await context.Prescriptions.AsNoTracking().FirstAsync(p => p.Id == prescription.Id);
            Assert.Equal(PrescriptionStatus.PendingPharmacy, dbRx.Status);
            var med1 = await context.Medicines.AsNoTracking().FirstAsync(m => m.Id == 1);
            Assert.Equal(100, med1.StockQuantity);
        }

        [Fact]
        public async Task Dispense_QuantityExceedingPrescribed_IsRejectedAndRollsBack()
        {
            var (context, controller) = await CreateTestSetupAsync();

            var prescription = new Prescription
            {
                PatientId = 100,
                DoctorId = 10,
                Status = PrescriptionStatus.PendingPharmacy,
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow,
                PrescriptionItems = new List<PrescriptionItem>
                {
                    new PrescriptionItem { MedicineId = 1, Quantity = 10, DoseMorning = 1, DoseEvening = 1, DurationDays = 5 }
                }
            };
            context.Prescriptions.Add(prescription);
            await context.SaveChangesAsync();

            var item = prescription.PrescriptionItems.First();
            var result = await controller.Dispense(prescription.Id, new List<PrescriptionsController.DispenseItemInput>
            {
                new() { PrescriptionItemId = item.Id, Selected = true, Quantity = 12 }
            });

            Assert.IsType<RedirectToActionResult>(result);
            Assert.Contains("between 0 and 10", controller.TempData["ErrorMessage"]?.ToString());

            var dbRx = await context.Prescriptions.AsNoTracking().FirstAsync(p => p.Id == prescription.Id);
            Assert.Equal(PrescriptionStatus.PendingPharmacy, dbRx.Status);
            var med1 = await context.Medicines.AsNoTracking().FirstAsync(m => m.Id == 1);
            Assert.Equal(100, med1.StockQuantity);
        }

        [Fact]
        public async Task Dispense_OutpatientCounterPayment_CreatesPaidBillAndHashChainedLedgerAtomically()
        {
            var (context, controller) = await CreateTestSetupAsync();

            var prescription = new Prescription
            {
                PatientId = 100,
                DoctorId = 10,
                Status = PrescriptionStatus.PendingPharmacy,
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow,
                PrescriptionItems = new List<PrescriptionItem>
                {
                    new PrescriptionItem { MedicineId = 1, Quantity = 10, UnitPrice = 3.00m, DoseMorning = 1, DoseEvening = 1, DurationDays = 5 },
                    new PrescriptionItem { MedicineId = 2, Quantity = 5, UnitPrice = 10.00m, DoseMorning = 1, DurationDays = 5 }
                }
            };
            context.Prescriptions.Add(prescription);
            await context.SaveChangesAsync();

            var item1 = prescription.PrescriptionItems.First(i => i.MedicineId == 1);
            var item2 = prescription.PrescriptionItems.First(i => i.MedicineId == 2);

            // Patient takes 6 units of item1 (18.00) and skips item2, paying Cash at pharmacy counter
            var result = await controller.Dispense(
                prescription.Id,
                new List<PrescriptionsController.DispenseItemInput>
                {
                    new() { PrescriptionItemId = item1.Id, Selected = true, Quantity = 6 },
                    new() { PrescriptionItemId = item2.Id, Selected = false, Quantity = 5 }
                },
                billingMode: "CounterPayment",
                paymentMethod: "Cash",
                paymentReference: "PHARM-TEST-01");

            Assert.IsType<RedirectToActionResult>(result);
            Assert.Contains("Counter payment (Cash)", controller.TempData["SuccessMessage"]?.ToString());

            var dbRx = await context.Prescriptions.AsNoTracking().FirstAsync(p => p.Id == prescription.Id);
            Assert.Equal(PrescriptionStatus.Dispensed, dbRx.Status);
            Assert.True(dbRx.IsBilled);

            var bill = await context.Bills
                .Include(b => b.BillItems)
                .Include(b => b.PaymentTransactions)
                .FirstOrDefaultAsync(b => b.BillItems.Any(bi => bi.PrescriptionId == prescription.Id));
            Assert.NotNull(bill);
            Assert.Equal(BillStatus.Paid, bill!.Status);
            Assert.Equal(18.00m, bill.NetTotal);
            Assert.Equal(18.00m, bill.PaidAmount);
            Assert.Single(bill.PaymentTransactions);
            Assert.Equal("Cash", bill.PaymentTransactions[0].PaymentMethod);
            Assert.Equal("PHARM-TEST-01", bill.PaymentTransactions[0].TransactionId);
            Assert.Equal(35, bill.PaymentTransactions[0].ProcessedById);

            // Verify cryptographic hash-chain ledger integrity passes
            var ledger = new LedgerIntegrityService(context, NullLogger<LedgerIntegrityService>.Instance);
            var report = await ledger.VerifyLedgerAsync();
            Assert.True(report.IsValid, report.FailureReason);
            Assert.Equal(1, report.VerifiedTransactions);
            Assert.Equal(18.00m, report.TotalLedgerAmount);

            // Stock deducted only for selected units
            var med1 = await context.Medicines.AsNoTracking().FirstAsync(m => m.Id == 1);
            var med2 = await context.Medicines.AsNoTracking().FirstAsync(m => m.Id == 2);
            Assert.Equal(94, med1.StockQuantity);
            Assert.Equal(50, med2.StockQuantity);
        }

        [Fact]
        public async Task Dispense_OutpatientWithChargeAdmissionMode_IsRejected()
        {
            var (context, controller) = await CreateTestSetupAsync();

            var prescription = new Prescription
            {
                PatientId = 100, // not admitted
                DoctorId = 10,
                Status = PrescriptionStatus.PendingPharmacy,
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow,
                PrescriptionItems = new List<PrescriptionItem>
                {
                    new PrescriptionItem { MedicineId = 1, Quantity = 4, UnitPrice = 2.00m, DoseMorning = 1, DurationDays = 4 }
                }
            };
            context.Prescriptions.Add(prescription);
            await context.SaveChangesAsync();

            var item = prescription.PrescriptionItems.First();
            var result = await controller.Dispense(
                prescription.Id,
                new List<PrescriptionsController.DispenseItemInput>
                {
                    new() { PrescriptionItemId = item.Id, Selected = true, Quantity = 4 }
                },
                billingMode: "ChargeAdmission");

            Assert.IsType<RedirectToActionResult>(result);
            Assert.Contains("Cannot defer payment for an outpatient", controller.TempData["ErrorMessage"]?.ToString());

            var dbRx = await context.Prescriptions.AsNoTracking().FirstAsync(p => p.Id == prescription.Id);
            Assert.Equal(PrescriptionStatus.PendingPharmacy, dbRx.Status);
            var med1 = await context.Medicines.AsNoTracking().FirstAsync(m => m.Id == 1);
            Assert.Equal(100, med1.StockQuantity);
        }

        [Fact]
        public async Task Dispense_AdmittedInpatientWithChargeAdmissionMode_DispensesUnbilledForAdmissionBill()
        {
            var (context, controller) = await CreateTestSetupAsync();

            context.Admissions.Add(new Admission
            {
                PatientId = 100,
                AdmittingDoctorId = 10,
                AdmissionDate = DateTime.UtcNow.AddDays(-1),
                DischargeDate = null,
                CreatedAt = DateTime.UtcNow.AddDays(-1),
                UpdatedAt = DateTime.UtcNow.AddDays(-1)
            });

            var prescription = new Prescription
            {
                PatientId = 100,
                DoctorId = 10,
                Status = PrescriptionStatus.PendingPharmacy,
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow,
                PrescriptionItems = new List<PrescriptionItem>
                {
                    new PrescriptionItem { MedicineId = 1, Quantity = 6, UnitPrice = 2.00m, DoseMorning = 1, DurationDays = 6 }
                }
            };
            context.Prescriptions.Add(prescription);
            await context.SaveChangesAsync();

            var item = prescription.PrescriptionItems.First();
            var result = await controller.Dispense(
                prescription.Id,
                new List<PrescriptionsController.DispenseItemInput>
                {
                    new() { PrescriptionItemId = item.Id, Selected = true, Quantity = 6 }
                },
                billingMode: "ChargeAdmission");

            Assert.IsType<RedirectToActionResult>(result);
            Assert.Contains("active admission bill", controller.TempData["SuccessMessage"]?.ToString());

            var dbRx = await context.Prescriptions.AsNoTracking().FirstAsync(p => p.Id == prescription.Id);
            Assert.Equal(PrescriptionStatus.Dispensed, dbRx.Status);
            Assert.False(dbRx.IsBilled); // deferred to admission bill
            Assert.Equal(0, await context.Bills.CountAsync());
        }

        [Fact]
        public async Task PharmacyDashboard_Index_ComputesPaidPartiallyPaidUnpaidAndUnbilledAccurately()
        {
            var context = await TestDbContextFactory.CreateSeededDbContextAsync();
            var now = DateTime.UtcNow;

            // 1. Paid Rx (100.00 via Cash)
            var rxPaid = new Prescription
            {
                PatientId = 100, DoctorId = 10, Status = PrescriptionStatus.Dispensed, IsBilled = true,
                DispensedAt = now, CreatedAt = now, UpdatedAt = now,
                PrescriptionItems = new List<PrescriptionItem>
                {
                    new() { MedicineId = 1, Quantity = 10, DispensedQuantity = 10, UnitPrice = 10.00m }
                }
            };
            // 2. Partially Paid Rx (200.00 total, 80.00 paid via bKash -> 120.00 due)
            var rxPartial = new Prescription
            {
                PatientId = 100, DoctorId = 10, Status = PrescriptionStatus.Dispensed, IsBilled = true,
                DispensedAt = now, CreatedAt = now, UpdatedAt = now,
                PrescriptionItems = new List<PrescriptionItem>
                {
                    new() { MedicineId = 2, Quantity = 10, DispensedQuantity = 10, UnitPrice = 20.00m }
                }
            };
            // 3. Unpaid Billed Rx (50.00 billed, 0 paid)
            var rxUnpaid = new Prescription
            {
                PatientId = 101, DoctorId = 10, Status = PrescriptionStatus.Dispensed, IsBilled = true,
                DispensedAt = now, CreatedAt = now, UpdatedAt = now,
                PrescriptionItems = new List<PrescriptionItem>
                {
                    new() { MedicineId = 1, Quantity = 10, DispensedQuantity = 5, UnitPrice = 10.00m } // partial fulfillment!
                }
            };
            // 4. Unbilled Inpatient Rx (75.00, !IsBilled)
            var rxUnbilled = new Prescription
            {
                PatientId = 101, DoctorId = 10, Status = PrescriptionStatus.Dispensed, IsBilled = false,
                DispensedAt = now, CreatedAt = now, UpdatedAt = now,
                PrescriptionItems = new List<PrescriptionItem>
                {
                    new() { MedicineId = 1, Quantity = 15, DispensedQuantity = 15, UnitPrice = 5.00m }
                }
            };
            // 5. Pending Rx in queue
            var rxPending = new Prescription
            {
                PatientId = 100, DoctorId = 10, Status = PrescriptionStatus.PendingPharmacy,
                CreatedAt = now, UpdatedAt = now,
                PrescriptionItems = new List<PrescriptionItem>
                {
                    new() { MedicineId = 1, Quantity = 4, UnitPrice = 2.00m }
                }
            };
            context.Prescriptions.AddRange(rxPaid, rxPartial, rxUnpaid, rxUnbilled, rxPending);
            await context.SaveChangesAsync();

            context.Bills.AddRange(
                new Bill
                {
                    PatientId = 100, SubtotalAmount = 100m, NetTotal = 100m, PaidAmount = 100m, Status = BillStatus.Paid,
                    CreatedAt = now, UpdatedAt = now,
                    BillItems = new List<BillItem> { new() { Department = DepartmentType.Pharmacy, Description = "Rx Paid", Amount = 100m, PrescriptionId = rxPaid.Id } },
                    PaymentTransactions = new List<PaymentTransaction> { new() { Amount = 100m, PaymentMethod = "Cash", TransactionDate = now, TransactionType = PaymentTransactionType.Payment } }
                },
                new Bill
                {
                    PatientId = 100, SubtotalAmount = 200m, NetTotal = 200m, PaidAmount = 80m, Status = BillStatus.PartiallyPaid,
                    CreatedAt = now, UpdatedAt = now,
                    BillItems = new List<BillItem> { new() { Department = DepartmentType.Pharmacy, Description = "Rx Partial", Amount = 200m, PrescriptionId = rxPartial.Id } },
                    PaymentTransactions = new List<PaymentTransaction> { new() { Amount = 80m, PaymentMethod = "bKash", TransactionDate = now, TransactionType = PaymentTransactionType.Payment } }
                },
                new Bill
                {
                    PatientId = 101, SubtotalAmount = 50m, NetTotal = 50m, PaidAmount = 0m, Status = BillStatus.Unpaid,
                    CreatedAt = now, UpdatedAt = now,
                    BillItems = new List<BillItem> { new() { Department = DepartmentType.Pharmacy, Description = "Rx Unpaid", Amount = 50m, PrescriptionId = rxUnpaid.Id } }
                });
            await context.SaveChangesAsync();

            var dashboard = new PharmacyDashboardController(context);
            ControllerTestHelper.SetupController(dashboard, TestPrincipalFactory.CreatePharmacist(pharmacistId: 35));

            var result = await dashboard.Index(range: "30d", status: "all");
            var view = Assert.IsType<ViewResult>(result);
            var vm = Assert.IsType<PharmacyDashboardViewModel>(view.Model);

            Assert.Equal(4, vm.TotalDispensedCount);
            Assert.Equal(425.00m, vm.TotalSalesAmount); // 100 + 200 + 50 + 75
            Assert.Equal(1, vm.PartialFulfillmentCount);

            Assert.Equal(1, vm.PaidCount);
            Assert.Equal(100.00m, vm.PaidSalesAmount);

            Assert.Equal(1, vm.PartiallyPaidCount);
            Assert.Equal(80.00m, vm.PartiallyPaidCollectedAmount);
            Assert.Equal(120.00m, vm.PartiallyPaidDueAmount);

            Assert.Equal(1, vm.UnpaidBilledCount);
            Assert.Equal(50.00m, vm.UnpaidBilledAmount);

            Assert.Equal(1, vm.UnbilledDispensedCount);
            Assert.Equal(75.00m, vm.UnbilledDispensedAmount);

            Assert.Equal(100.00m, vm.PaymentMethodBreakdown["Cash"]);
            Assert.Equal(80.00m, vm.PaymentMethodBreakdown["bKash"]);
            Assert.Equal(1, vm.TotalPendingCount);

            // Verify status filter tab narrows table rows while preserving KPI totals
            var unpaidResult = await dashboard.Index(range: "30d", status: "unpaid");
            var unpaidVm = Assert.IsType<PharmacyDashboardViewModel>(Assert.IsType<ViewResult>(unpaidResult).Model);
            Assert.Single(unpaidVm.SalesRows);
            Assert.Equal(rxUnpaid.Id, unpaidVm.SalesRows[0].PrescriptionId);
            Assert.Equal(425.00m, unpaidVm.TotalSalesAmount);
        }

        [Fact]
        public async Task Dispense_InsufficientStock_RollsBackEntireTransactionAndLeavesPrescriptionPending()
        {
            // Arrange: Item 1 has sufficient stock, but Item 2 exceeds available stock
            var (context, controller) = await CreateTestSetupAsync();

            var prescription = new Prescription
            {
                PatientId = 100,
                DoctorId = 10,
                Status = PrescriptionStatus.PendingPharmacy,
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow,
                PrescriptionItems = new List<PrescriptionItem>
                {
                    new PrescriptionItem { MedicineId = 1, Quantity = 10, DoseMorning = 1, DoseEvening = 1, DurationDays = 5 },  // Napa (Stock: 100)
                    new PrescriptionItem { MedicineId = 2, Quantity = 999, DoseMorning = 1, DurationDays = 30 } // Ace (Stock: only 50!)
                }
            };
            context.Prescriptions.Add(prescription);
            await context.SaveChangesAsync();

            // Act
            var result = await controller.Dispense(prescription.Id);

            // Assert
            var redirectResult = Assert.IsType<RedirectToActionResult>(result);
            Assert.Equal(nameof(PrescriptionsController.Details), redirectResult.ActionName);
            var error = controller.TempData["ErrorMessage"]?.ToString();
            Assert.NotNull(error);
            Assert.Contains("Insufficient stock", error);

            // Status MUST remain PendingPharmacy
            var dbPrescription = await context.Prescriptions.AsNoTracking().FirstOrDefaultAsync(p => p.Id == prescription.Id);
            Assert.NotNull(dbPrescription);
            Assert.Equal(PrescriptionStatus.PendingPharmacy, dbPrescription.Status);
            Assert.Null(dbPrescription.DispensedAt);

            // Both stocks must be completely unchanged due to rollback
            var med1 = await context.Medicines.AsNoTracking().FirstOrDefaultAsync(m => m.Id == 1);
            var med2 = await context.Medicines.AsNoTracking().FirstOrDefaultAsync(m => m.Id == 2);
            Assert.Equal(100, med1!.StockQuantity);
            Assert.Equal(50, med2!.StockQuantity);
        }

        [Fact]
        public async Task Dispense_AlreadyDispensedPrescription_IsRejected()
        {
            // Arrange: Prescription already Dispensed
            var (context, controller) = await CreateTestSetupAsync();

            var prescription = new Prescription
            {
                PatientId = 100,
                DoctorId = 10,
                Status = PrescriptionStatus.Dispensed,
                DispensedById = 35,
                DispensedAt = DateTime.UtcNow.AddHours(-1),
                CreatedAt = DateTime.UtcNow.AddHours(-2),
                UpdatedAt = DateTime.UtcNow.AddHours(-1),
                PrescriptionItems = new List<PrescriptionItem>
                {
                    new PrescriptionItem { MedicineId = 1, Quantity = 5, DoseMorning = 1, DurationDays = 5 }
                }
            };
            context.Prescriptions.Add(prescription);
            await context.SaveChangesAsync();

            // Act: Attempt to dispense again
            var result = await controller.Dispense(prescription.Id);

            // Assert
            var redirectResult = Assert.IsType<RedirectToActionResult>(result);
            Assert.Equal(nameof(PrescriptionsController.Details), redirectResult.ActionName);
            Assert.Equal("This prescription has already been dispensed.", controller.TempData["ErrorMessage"]);

            // Stock unchanged
            var med1 = await context.Medicines.AsNoTracking().FirstOrDefaultAsync(m => m.Id == 1);
            Assert.Equal(100, med1!.StockQuantity);
        }

        [Fact]
        public async Task Dispense_NonExistentPrescription_ReturnsNotFound()
        {
            // Arrange
            var (context, controller) = await CreateTestSetupAsync();

            // Act
            var result = await controller.Dispense(99999);

            // Assert
            Assert.IsType<NotFoundResult>(result);
        }
    }
}
