using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using HospitalManagementSystem.Models;
using HospitalManagementSystem.Services;
using HospitalManagementSystem.Tests.Fixtures;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace HospitalManagementSystem.Tests
{
    public class BillingServiceTests
    {
        private static (BillingService Billing, LedgerIntegrityService Ledger) CreateServices(ApplicationDbContext context)
        {
            var ledger = new LedgerIntegrityService(context, NullLogger<LedgerIntegrityService>.Instance);
            var billing = new BillingService(context, ledger, NullLogger<BillingService>.Instance);
            return (billing, ledger);
        }

        [Fact]
        public async Task CalculateAdmissionCabinRent_MidDayMultipleTransfers_DoesNotTripleBillSingleDay()
        {
            var context = await TestDbContextFactory.CreateSeededDbContextAsync();
            var (billing, _) = CreateServices(context);

            var bedWard = new Bed { BedNumber = "WD-TEST", Category = BedCategory.GeneralWard, DailyRate = 1000m, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
            var bedCabin = new Bed { BedNumber = "CAB-TEST", Category = BedCategory.Cabin, DailyRate = 3500m, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
            var bedIcu = new Bed { BedNumber = "ICU-TEST", Category = BedCategory.ICU, DailyRate = 5000m, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
            context.Beds.AddRange(bedWard, bedCabin, bedIcu);
            await context.SaveChangesAsync();

            var dayStartUtc = HospitalClock.GetStartOfDayUtc(new DateTime(2026, 12, 20));
            var admission = new Admission
            {
                PatientId = 100,
                AdmittingDoctorId = 10,
                AdmissionDate = dayStartUtc.AddHours(8),
                DischargeDate = dayStartUtc.AddHours(20),
                CreatedAt = dayStartUtc.AddHours(8),
                UpdatedAt = dayStartUtc.AddHours(20),
                BedTransfers = new List<BedTransfer>
                {
                    new() { Id = 1, BedId = bedWard.Id, Bed = bedWard, StartDate = dayStartUtc.AddHours(8), EndDate = dayStartUtc.AddHours(10) },   // 2h
                    new() { Id = 2, BedId = bedCabin.Id, Bed = bedCabin, StartDate = dayStartUtc.AddHours(10), EndDate = dayStartUtc.AddHours(18) }, // 8h (winner!)
                    new() { Id = 3, BedId = bedIcu.Id, Bed = bedIcu, StartDate = dayStartUtc.AddHours(18), EndDate = dayStartUtc.AddHours(20) }     // 2h
                }
            };
            context.Admissions.Add(admission);
            await context.SaveChangesAsync();

            var calc = await billing.CalculateAdmissionCabinRentAsync(admission, asOfUtc: dayStartUtc.AddHours(20));

            Assert.Equal(1, calc.TotalDays);
            Assert.Equal(3500m, calc.TotalAccrued);
            Assert.Equal(3500m, calc.TotalUnbilled);
            var line = Assert.Single(calc.Lines);
            Assert.Equal(bedCabin.BedNumber, line.BedNumber);
            Assert.Equal(1, line.Days);
        }

        [Fact]
        public async Task CreateBillAsync_TypedPrescriptionAndOperationFks_EnforceServerPricesAndMarkBilled()
        {
            var context = await TestDbContextFactory.CreateSeededDbContextAsync();
            var (billing, _) = CreateServices(context);

            var medicine = await context.Medicines.FirstAsync(m => m.Id == 1);
            var pres = new Prescription
            {
                PatientId = 100,
                DoctorId = 10,
                Status = PrescriptionStatus.Dispensed,
                IsBilled = false,
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow,
                PrescriptionItems = new List<PrescriptionItem>
                {
                    new() { MedicineId = medicine.Id, Quantity = 10, UnitPrice = 25m }
                }
            };
            context.Prescriptions.Add(pres);

            var op = new Operation
            {
                PatientId = 100,
                SurgeonId = 10,
                OtRoom = "OT-1",
                PreparationChecklist = "Pre-op vitals cleared",
                ProcedureFee = 22000m,
                OperationDatetime = DateTime.UtcNow,
                Status = OperationStatus.Completed,
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow
            };
            context.Operations.Add(op);
            await context.SaveChangesAsync();

            // Client attempts to tamper amounts down to 1.00 each
            var result = await billing.CreateBillAsync(
                patientId: 100,
                admissionId: null,
                discountAmount: 0m,
                items: new[]
                {
                    new BillItemInput(DepartmentType.Pharmacy, "Tampered Rx label", Amount: 1.00m, PrescriptionId: pres.Id),
                    new BillItemInput(DepartmentType.Operation, "Tampered Op label", Amount: 1.00m, OperationId: op.Id)
                },
                createdByUserId: 1,
                isAdmin: true);

            Assert.True(result.Succeeded);
            var bill = result.Value!;
            Assert.Equal(22250m, bill.SubtotalAmount); // 250 + 22000 server-authoritative!
            Assert.Equal(22250m, bill.NetTotal);
            Assert.True((await context.Prescriptions.FindAsync(pres.Id))!.IsBilled);
            Assert.Contains(bill.BillItems, i => i.PrescriptionId == pres.Id && i.Amount == 250m);
            Assert.Contains(bill.BillItems, i => i.OperationId == op.Id && i.Amount == 22000m);
        }

        [Fact]
        public async Task IssueRefundOrReversal_AppendOnlyChainRemainsValidAndUpdatesBillStatus()
        {
            var context = await TestDbContextFactory.CreateSeededDbContextAsync();
            var (billing, ledger) = CreateServices(context);

            var created = await billing.CreateBillAsync(
                patientId: 100,
                admissionId: null,
                discountAmount: 0m,
                items: new[] { new BillItemInput(DepartmentType.Consultation, "Specialist Consult", 1000m) },
                createdByUserId: 1,
                isAdmin: true);
            Assert.True(created.Succeeded);
            var billId = created.Value!.Id;

            var pay = await billing.RecordPaymentAsync(billId, 1000m, "Cash", processedByUserId: 30, notes: "Initial payment");
            Assert.True(pay.Succeeded);
            var payTx = pay.Value!;

            // Partial refund of 400
            var refund = await billing.IssueRefundOrReversalAsync(
                billId, payTx.Id, PaymentTransactionType.Refund, 400m, "Overcharge correction", adminUserId: 1);
            Assert.True(refund.Succeeded);
            Assert.Equal(payTx.Id, refund.Value!.ReferenceTransactionId);
            Assert.Equal(PaymentTransactionType.Refund, refund.Value.TransactionType);

            var billAfterRefund = await context.Bills.AsNoTracking().FirstAsync(b => b.Id == billId);
            Assert.Equal(600m, billAfterRefund.PaidAmount);
            Assert.Equal(BillStatus.PartiallyPaid, billAfterRefund.Status);

            // Attempt full reversal after partial refund -> rejected
            var badReversal = await billing.IssueRefundOrReversalAsync(
                billId, payTx.Id, PaymentTransactionType.Reversal, 1000m, "Too late", adminUserId: 1);
            Assert.False(badReversal.Succeeded);

            // Attempt over-refund -> rejected
            var overRefund = await billing.IssueRefundOrReversalAsync(
                billId, payTx.Id, PaymentTransactionType.Refund, 601m, "Exceeds remaining", adminUserId: 1);
            Assert.False(overRefund.Succeeded);

            // Refund remaining 600 -> Bill back to Unpaid
            var refund2 = await billing.IssueRefundOrReversalAsync(
                billId, payTx.Id, PaymentTransactionType.Refund, 600m, "Full cancellation", adminUserId: 1);
            Assert.True(refund2.Succeeded);

            var billFinal = await context.Bills.AsNoTracking().FirstAsync(b => b.Id == billId);
            Assert.Equal(0m, billFinal.PaidAmount);
            Assert.Equal(BillStatus.Unpaid, billFinal.Status);

            // Tamper test: flipping TransactionType on original Payment breaks hash chain
            var reportValid = await ledger.VerifyLedgerAsync();
            Assert.True(reportValid.IsValid);
            Assert.Equal(3, reportValid.VerifiedTransactions);
            Assert.Equal(0m, reportValid.TotalLedgerAmount);

            var trackedPay = await context.PaymentTransactions.FirstAsync(t => t.Id == payTx.Id);
            trackedPay.TransactionType = PaymentTransactionType.Refund;
            await context.SaveChangesAsync();

            var reportTampered = await ledger.VerifyLedgerAsync();
            Assert.False(reportTampered.IsValid);
            Assert.Equal(payTx.Id, reportTampered.TamperedRowId);
        }

        [Fact]
        public async Task IssueRefundOrReversal_ExactReversal_SucceedsAndMaintainsChain()
        {
            var context = await TestDbContextFactory.CreateSeededDbContextAsync();
            var (billing, ledger) = CreateServices(context);

            var created = await billing.CreateBillAsync(
                patientId: 100,
                admissionId: null,
                discountAmount: 0m,
                items: new[] { new BillItemInput(DepartmentType.General, "Deposit", 500m) },
                createdByUserId: 1,
                isAdmin: true);
            var billId = created.Value!.Id;

            var pay = await billing.RecordPaymentAsync(billId, 500m, "Card", processedByUserId: 30);
            Assert.True(pay.Succeeded);

            var rev = await billing.IssueRefundOrReversalAsync(
                billId, pay.Value!.Id, PaymentTransactionType.Reversal, 500m, "Duplicate swipe", adminUserId: 1);
            Assert.True(rev.Succeeded);

            var billAfter = await context.Bills.AsNoTracking().FirstAsync(b => b.Id == billId);
            Assert.Equal(0m, billAfter.PaidAmount);
            Assert.Equal(BillStatus.Unpaid, billAfter.Status);

            var report = await ledger.VerifyLedgerAsync();
            Assert.True(report.IsValid);
            Assert.Equal(2, report.VerifiedTransactions);
        }
    }
}
