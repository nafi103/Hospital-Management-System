using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using HospitalManagementSystem.Models;
using HospitalManagementSystem.Services;
using Xunit;

namespace HospitalManagementSystem.Tests.Integration
{
    public sealed class PostgresTestDatabaseFixture : IAsyncLifetime
    {
        public string ConnectionString { get; } =
            Environment.GetEnvironmentVariable("HMS_TEST_PG_CONNECTION")
            ?? "Host=localhost;Port=5433;Database=HospitalDB_Test;Username=postgres;Password=admin";

        public bool IsAvailable { get; private set; }

        public ApplicationDbContext CreateContext()
        {
            var options = new DbContextOptionsBuilder<ApplicationDbContext>()
                .UseNpgsql(ConnectionString)
                .Options;
            return new ApplicationDbContext(options);
        }

        public async Task InitializeAsync()
        {
            try
            {
                await using var context = CreateContext();
                if (!await context.Database.CanConnectAsync())
                {
                    IsAvailable = false;
                    return;
                }

                await context.Database.MigrateAsync();
                IsAvailable = true;
            }
            catch
            {
                IsAvailable = false;
            }
        }

        public Task DisposeAsync() => Task.CompletedTask;

        public async Task<Patient> EnsureTestPatientAsync(string suffix)
        {
            await using var ctx = CreateContext();
            var uhid = $"PT-IT-{suffix}";
            var existing = await ctx.Patients.IgnoreQueryFilters().FirstOrDefaultAsync(p => p.Uhid == uhid);
            if (existing != null) return existing;

            var patient = new Patient
            {
                Uhid = uhid,
                FullName = $"Integration Patient {suffix}",
                DateOfBirth = new DateTime(1990, 1, 1, 0, 0, 0, DateTimeKind.Utc),
                Gender = "M",
                BloodGroup = "O+",
                ContactInfo = "+8801700000000",
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow
            };
            ctx.Patients.Add(patient);
            await ctx.SaveChangesAsync();
            return patient;
        }
    }

    public class PostgresConcurrencyTests : IClassFixture<PostgresTestDatabaseFixture>
    {
        private readonly PostgresTestDatabaseFixture _fixture;

        public PostgresConcurrencyTests(PostgresTestDatabaseFixture fixture)
        {
            _fixture = fixture;
        }

        [Fact]
        public async Task LedgerAdvisoryLock_ConcurrentPaymentsAcrossDifferentBills_ProducesValidHashChain()
        {
            if (!_fixture.IsAvailable) return;

            var tag = Guid.NewGuid().ToString("N")[..6].ToUpperInvariant();
            var patient = await _fixture.EnsureTestPatientAsync(tag);
            var billIds = new List<int>();

            await using (var setupCtx = _fixture.CreateContext())
            {
                // Wipe prior test payment rows to verify a clean standalone chain inside HospitalDB_Test
                await setupCtx.Database.ExecuteSqlRawAsync("DELETE FROM \"PaymentTransactions\";");

                for (int i = 0; i < 5; i++)
                {
                    var bill = new Bill
                    {
                        PatientId = patient.Id,
                        SubtotalAmount = 1000m,
                        NetTotal = 1000m,
                        PaidAmount = 0m,
                        Status = BillStatus.Unpaid,
                        CreatedAt = DateTime.UtcNow,
                        UpdatedAt = DateTime.UtcNow,
                        BillItems = new List<BillItem>
                        {
                            new() { Department = DepartmentType.Consultation, Description = $"Consult #{i}", Amount = 1000m }
                        }
                    };
                    setupCtx.Bills.Add(bill);
                    await setupCtx.SaveChangesAsync();
                    billIds.Add(bill.Id);
                }
            }

            // Fire 5 simultaneous payments across 5 DIFFERENT bills (only pg_advisory_xact_lock serializes the chain!)
            var tasks = billIds.Select(async (billId, idx) =>
            {
                await using var ctx = _fixture.CreateContext();
                var ledger = new LedgerIntegrityService(ctx, NullLogger<LedgerIntegrityService>.Instance);
                var billing = new BillingService(ctx, ledger, NullLogger<BillingService>.Instance);
                return await billing.RecordPaymentAsync(billId, 500m, "Cash", processedByUserId: 1, notes: $"Concurrent #{idx}");
            });

            var results = await Task.WhenAll(tasks);
            Assert.All(results, r => Assert.True(r.Succeeded, r.ErrorMessage));

            await using (var verifyCtx = _fixture.CreateContext())
            {
                var ledger = new LedgerIntegrityService(verifyCtx, NullLogger<LedgerIntegrityService>.Instance);
                var report = await ledger.VerifyLedgerAsync();
                Assert.True(report.IsValid, report.FailureReason);
                Assert.Equal(5, report.VerifiedTransactions);
                Assert.Equal(2500m, report.TotalLedgerAmount);
            }
        }

        [Fact]
        public async Task Appointments_GistExclusionAndUniqueIndex_BlocksOverlappingSlot()
        {
            if (!_fixture.IsAvailable) return;

            var tag = Guid.NewGuid().ToString("N")[..6].ToUpperInvariant();
            var patient = await _fixture.EnsureTestPatientAsync(tag);
            var baseStart = new DateTime(2030, 5, 10, 10, 0, 0, DateTimeKind.Utc)
                .AddHours(Random.Shared.Next(1, 500_000));

            await using (var ctx1 = _fixture.CreateContext())
            {
                ctx1.Appointments.Add(new Appointment
                {
                    PatientId = patient.Id,
                    DoctorId = 100,
                    AppointmentDatetime = baseStart,
                    EndTime = baseStart.AddMinutes(30),
                    ReasonForVisit = "Initial",
                    Status = AppointmentStatus.Scheduled,
                    CreatedAt = DateTime.UtcNow,
                    UpdatedAt = DateTime.UtcNow
                });
                await ctx1.SaveChangesAsync();
            }

            await using (var ctx2 = _fixture.CreateContext())
            {
                // Overlapping window (starts 15 min inside existing 30 min appointment)
                ctx2.Appointments.Add(new Appointment
                {
                    PatientId = patient.Id,
                    DoctorId = 100,
                    AppointmentDatetime = baseStart.AddMinutes(15),
                    EndTime = baseStart.AddMinutes(45),
                    ReasonForVisit = "Overlap",
                    Status = AppointmentStatus.Scheduled,
                    CreatedAt = DateTime.UtcNow,
                    UpdatedAt = DateTime.UtcNow
                });

                var ex = await Assert.ThrowsAsync<DbUpdateException>(() => ctx2.SaveChangesAsync());
                var pg = Assert.IsType<PostgresException>(ex.InnerException);
                Assert.Equal(PostgresErrorCodes.ExclusionViolation, pg.SqlState);
            }
        }

        [Fact]
        public async Task FefoDispense_ConcurrentForUpdateLock_PreventsDoubleDispenseAndNegativeStock()
        {
            if (!_fixture.IsAvailable) return;

            var tag = Guid.NewGuid().ToString("N")[..6].ToUpperInvariant();
            var patient = await _fixture.EnsureTestPatientAsync(tag);

            int medId, batchId, rx1Id, rx2Id;
            await using (var setupCtx = _fixture.CreateContext())
            {
                var med = new Medicine
                {
                    Name = $"RaceMed {tag}",
                    GenericName = "TestGeneric",
                    Strength = "100mg",
                    TherapeuticClass = "Test",
                    UnitPrice = 10m,
                    StockQuantity = 10,
                    CreatedAt = DateTime.UtcNow,
                    UpdatedAt = DateTime.UtcNow
                };
                setupCtx.Medicines.Add(med);
                await setupCtx.SaveChangesAsync();
                medId = med.Id;

                var batch = new MedicineBatch
                {
                    MedicineId = medId,
                    BatchNumber = $"BAT-{tag}",
                    ExpiryDate = DateTime.UtcNow.AddDays(90),
                    InitialQuantity = 10,
                    QuantityRemaining = 10,
                    CreatedAt = DateTime.UtcNow,
                    UpdatedAt = DateTime.UtcNow
                };
                setupCtx.MedicineBatches.Add(batch);
                await setupCtx.SaveChangesAsync();
                batchId = batch.Id;

                var rx1 = new Prescription
                {
                    PatientId = patient.Id,
                    DoctorId = 100,
                    Status = PrescriptionStatus.PendingPharmacy,
                    CreatedAt = DateTime.UtcNow,
                    UpdatedAt = DateTime.UtcNow,
                    PrescriptionItems = new List<PrescriptionItem>
                    {
                        new() { MedicineId = medId, Quantity = 7, UnitPrice = 10m }
                    }
                };
                var rx2 = new Prescription
                {
                    PatientId = patient.Id,
                    DoctorId = 100,
                    Status = PrescriptionStatus.PendingPharmacy,
                    CreatedAt = DateTime.UtcNow,
                    UpdatedAt = DateTime.UtcNow,
                    PrescriptionItems = new List<PrescriptionItem>
                    {
                        new() { MedicineId = medId, Quantity = 7, UnitPrice = 10m }
                    }
                };
                setupCtx.Prescriptions.AddRange(rx1, rx2);
                await setupCtx.SaveChangesAsync();
                rx1Id = rx1.Id;
                rx2Id = rx2.Id;
            }

            // Two pharmacists simultaneously try to dispense 7 units each from a batch of 10!
            var t1 = Task.Run(async () =>
            {
                await using var ctx = _fixture.CreateContext();
                var svc = new PharmacyDispenseService(ctx, new ClinicalAccessService(ctx), NullLogger<PharmacyDispenseService>.Instance);
                return await svc.DispenseAsync(rx1Id, 1010);
            });
            var t2 = Task.Run(async () =>
            {
                await using var ctx = _fixture.CreateContext();
                var svc = new PharmacyDispenseService(ctx, new ClinicalAccessService(ctx), NullLogger<PharmacyDispenseService>.Instance);
                return await svc.DispenseAsync(rx2Id, 1010);
            });

            var results = await Task.WhenAll(t1, t2);
            var summary = string.Join(" | ", results.Select(r => $"{r.Succeeded}:{r.ErrorMessage}"));
            Assert.True(results.Count(r => r.Succeeded) == 1 && results.Count(r => !r.Succeeded) == 1, $"Unexpected FEFO race result: {summary}");

            await using (var verifyCtx = _fixture.CreateContext())
            {
                var dbBatch = await verifyCtx.MedicineBatches.FindAsync(batchId);
                var dbMed = await verifyCtx.Medicines.FindAsync(medId);
                Assert.Equal(3, dbBatch!.QuantityRemaining);
                Assert.Equal(3, dbMed!.StockQuantity);
            }
        }

        [Fact]
        public async Task CheckAndRestrictConstraints_RejectInvalidNegativeStockAndPatientCascadeDelete()
        {
            if (!_fixture.IsAvailable) return;

            var tag = Guid.NewGuid().ToString("N")[..6].ToUpperInvariant();
            var patient = await _fixture.EnsureTestPatientAsync(tag);

            // 1. CHECK constraint ck_medicines_stock_nonneg (23514)
            await using (var ctx1 = _fixture.CreateContext())
            {
                ctx1.Medicines.Add(new Medicine
                {
                    Name = $"NegStock {tag}",
                    GenericName = "Invalid",
                    Strength = "1mg",
                    UnitPrice = 1m,
                    StockQuantity = -5,
                    CreatedAt = DateTime.UtcNow,
                    UpdatedAt = DateTime.UtcNow
                });
                var ex = await Assert.ThrowsAsync<DbUpdateException>(() => ctx1.SaveChangesAsync());
                var pg = Assert.IsType<PostgresException>(ex.InnerException);
                Assert.Equal(PostgresErrorCodes.CheckViolation, pg.SqlState);
            }

            // 2. RESTRICT FK prevents deleting a Patient with a Bill (23503)
            await using (var ctx2 = _fixture.CreateContext())
            {
                ctx2.Bills.Add(new Bill
                {
                    PatientId = patient.Id,
                    SubtotalAmount = 100m,
                    NetTotal = 100m,
                    Status = BillStatus.Unpaid,
                    CreatedAt = DateTime.UtcNow,
                    UpdatedAt = DateTime.UtcNow
                });
                await ctx2.SaveChangesAsync();
            }

            await using (var ctx3 = _fixture.CreateContext())
            {
                var tracked = await ctx3.Patients.FindAsync(patient.Id);
                ctx3.Patients.Remove(tracked!);
                var ex = await Assert.ThrowsAsync<DbUpdateException>(() => ctx3.SaveChangesAsync());
                var pg = Assert.IsType<PostgresException>(ex.InnerException);
                Assert.Equal(PostgresErrorCodes.ForeignKeyViolation, pg.SqlState);
            }
        }
    }
}
