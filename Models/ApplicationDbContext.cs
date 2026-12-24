using Microsoft.AspNetCore.DataProtection.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;

namespace HospitalManagementSystem.Models
{
    public class ApplicationDbContext : DbContext, IDataProtectionKeyContext
    {
        public ApplicationDbContext(DbContextOptions<ApplicationDbContext> options) : base(options)
        {
        }

        public DbSet<Role> Roles { get; set; }
        public DbSet<User> Users { get; set; }
        public DbSet<Patient> Patients { get; set; }
        public DbSet<Bed> Beds { get; set; }
        public DbSet<BedTransfer> BedTransfers { get; set; }
        public DbSet<Admission> Admissions { get; set; }
        public DbSet<Appointment> Appointments { get; set; }
        public DbSet<Operation> Operations { get; set; }
        public DbSet<OperatingTheatre> OperatingTheatres { get; set; }
        public DbSet<Medicine> Medicines { get; set; }
        public DbSet<Prescription> Prescriptions { get; set; }
        public DbSet<PrescriptionItem> PrescriptionItems { get; set; }
        public DbSet<Bill> Bills { get; set; }
        public DbSet<BillItem> BillItems { get; set; }
        public DbSet<PaymentTransaction> PaymentTransactions { get; set; }
        public DbSet<PaymentIntent> PaymentIntents { get; set; }
        public DbSet<PatientVital> PatientVitals { get; set; }
        public DbSet<MedicalRecord> MedicalRecords { get; set; }
        public DbSet<PatientAllergy> PatientAllergies { get; set; }
        public DbSet<AiSuggestion> AiSuggestions { get; set; }
        public DbSet<AiProviderSetting> AiProviderSettings { get; set; }
        public DbSet<MedicineBatch> MedicineBatches { get; set; }
        public DbSet<DataProtectionKey> DataProtectionKeys { get; set; } = null!;

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);

            // Soft-delete query filters so archived records stay hidden from normal queries
            // while remaining intact in PostgreSQL for legal/clinical retention.
            modelBuilder.Entity<Patient>().HasQueryFilter(p => !p.IsArchived);
            modelBuilder.Entity<User>().HasQueryFilter(u => !u.IsArchived);

            // Database-level CHECK constraints protecting financial, inventory, scheduling,
            // and self-referential integrity even against direct SQL or concurrency edge cases.
            modelBuilder.Entity<MedicineBatch>().ToTable(t =>
            {
                t.HasCheckConstraint("ck_medicine_batches_qty_nonneg", "\"QuantityRemaining\" >= 0 AND \"InitialQuantity\" >= 0");
                t.HasCheckConstraint("ck_medicine_batches_qty_bound", "\"QuantityRemaining\" <= \"InitialQuantity\"");
            });
            modelBuilder.Entity<Medicine>().ToTable(t =>
            {
                t.HasCheckConstraint("ck_medicines_stock_nonneg", "\"StockQuantity\" >= 0");
                t.HasCheckConstraint("ck_medicines_price_nonneg", "\"UnitPrice\" >= 0");
            });
            modelBuilder.Entity<PrescriptionItem>().ToTable(t =>
            {
                t.HasCheckConstraint("ck_prescription_items_qty_pos", "\"Quantity\" > 0");
                t.HasCheckConstraint("ck_prescription_items_price_nonneg", "\"UnitPrice\" >= 0");
                t.HasCheckConstraint("ck_prescription_items_dispensed_qty_bound", "\"DispensedQuantity\" IS NULL OR (\"DispensedQuantity\" >= 0 AND \"DispensedQuantity\" <= \"Quantity\")");
            });
            modelBuilder.Entity<BillItem>().ToTable(t =>
                t.HasCheckConstraint("ck_bill_items_amount_pos", "\"Amount\" > 0"));
            modelBuilder.Entity<Bill>().ToTable(t =>
            {
                t.HasCheckConstraint("ck_bills_amounts_nonneg", "\"SubtotalAmount\" >= 0 AND \"DiscountAmount\" >= 0 AND \"NetTotal\" >= 0 AND \"PaidAmount\" >= 0");
                t.HasCheckConstraint("ck_bills_discount_lte_subtotal", "\"DiscountAmount\" <= \"SubtotalAmount\"");
            });
            modelBuilder.Entity<PaymentTransaction>().ToTable(t =>
            {
                t.HasCheckConstraint("ck_payment_transactions_amount_pos", "\"Amount\" > 0");
                t.HasCheckConstraint("ck_payment_transactions_refund_has_ref", "\"TransactionType\" = 0 OR \"ReferenceTransactionId\" IS NOT NULL");
                t.HasCheckConstraint("ck_payment_transactions_payment_no_ref", "\"TransactionType\" <> 0 OR \"ReferenceTransactionId\" IS NULL");
                t.HasCheckConstraint("ck_payment_transactions_no_self_ref", "\"ReferenceTransactionId\" IS NULL OR \"ReferenceTransactionId\" <> \"Id\"");
            });
            modelBuilder.Entity<BedTransfer>().ToTable(t =>
                t.HasCheckConstraint("ck_bed_transfers_date_order", "\"EndDate\" IS NULL OR \"EndDate\" >= \"StartDate\""));
            modelBuilder.Entity<Appointment>().ToTable(t =>
                t.HasCheckConstraint("ck_appointments_time_order", "\"EndTime\" > \"AppointmentDatetime\""));
            modelBuilder.Entity<Patient>().ToTable(t =>
                t.HasCheckConstraint("ck_patients_no_self_guardian", "\"GuardianPatientId\" IS NULL OR \"GuardianPatientId\" <> \"Id\""));
            modelBuilder.Entity<User>().ToTable(t =>
                t.HasCheckConstraint("ck_users_no_self_assigned_doctor", "\"AssignedDoctorId\" IS NULL OR \"AssignedDoctorId\" <> \"Id\""));

            // Protect legal clinical & financial history from accidental cascade deletion.
            modelBuilder.Entity<User>()
                .HasOne(u => u.Role)
                .WithMany(r => r.Users)
                .HasForeignKey(u => u.RoleId)
                .OnDelete(DeleteBehavior.Restrict);

            modelBuilder.Entity<Admission>()
                .HasOne(a => a.Patient)
                .WithMany(p => p.Admissions)
                .HasForeignKey(a => a.PatientId)
                .OnDelete(DeleteBehavior.Restrict);

            modelBuilder.Entity<Appointment>()
                .HasOne(a => a.Patient)
                .WithMany()
                .HasForeignKey(a => a.PatientId)
                .OnDelete(DeleteBehavior.Restrict);

            modelBuilder.Entity<Operation>()
                .HasOne(o => o.Patient)
                .WithMany()
                .HasForeignKey(o => o.PatientId)
                .OnDelete(DeleteBehavior.Restrict);

            modelBuilder.Entity<Prescription>()
                .HasOne(p => p.Patient)
                .WithMany()
                .HasForeignKey(p => p.PatientId)
                .OnDelete(DeleteBehavior.Restrict);

            modelBuilder.Entity<Bill>()
                .HasOne(b => b.Patient)
                .WithMany()
                .HasForeignKey(b => b.PatientId)
                .OnDelete(DeleteBehavior.Restrict);

            modelBuilder.Entity<PatientVital>()
                .HasOne(v => v.Patient)
                .WithMany()
                .HasForeignKey(v => v.PatientId)
                .OnDelete(DeleteBehavior.Restrict);

            modelBuilder.Entity<MedicalRecord>()
                .HasOne(r => r.Patient)
                .WithMany()
                .HasForeignKey(r => r.PatientId)
                .OnDelete(DeleteBehavior.Restrict);

            modelBuilder.Entity<PatientAllergy>()
                .HasOne(a => a.Patient)
                .WithMany(p => p.Allergies)
                .HasForeignKey(a => a.PatientId)
                .OnDelete(DeleteBehavior.Restrict);

            modelBuilder.Entity<AiSuggestion>()
                .HasOne(s => s.Patient)
                .WithMany()
                .HasForeignKey(s => s.PatientId)
                .OnDelete(DeleteBehavior.Restrict);

            // Configure DeleteBehavior to Restrict for User relationships to prevent multiple cascade paths
            modelBuilder.Entity<Admission>()
                .HasOne(a => a.AdmittingDoctor)
                .WithMany()
                .HasForeignKey(a => a.AdmittingDoctorId)
                .OnDelete(DeleteBehavior.Restrict);

            modelBuilder.Entity<Appointment>()
                .HasOne(a => a.Doctor)
                .WithMany()
                .HasForeignKey(a => a.DoctorId)
                .OnDelete(DeleteBehavior.Restrict);

            modelBuilder.Entity<Appointment>()
                .Property(a => a.Version)
                .IsRowVersion();

            // Filtered unique index: prevents concurrent INSERT collisions and double-booking for the same doctor and slot.
            // PostgreSQL xmin only guards concurrent UPDATE/DELETE on existing rows; brand-new concurrent bookings
            // execute simultaneous INSERTs. Filtering on Status NOT IN (1, 2) allows re-booking Completed or Cancelled slots.
            modelBuilder.Entity<Appointment>()
                .HasIndex(a => new { a.DoctorId, a.AppointmentDatetime })
                .HasDatabaseName("ix_appointments_doctor_slot_active")
                .IsUnique()
                .HasFilter("\"Status\" NOT IN (1, 2)");

            // Enforce single active inpatient admission per patient, single active occupant per bed,
            // and single active bed per admission to eliminate TOCTOU races and leaked beds.
            modelBuilder.Entity<Admission>()
                .HasIndex(a => a.PatientId)
                .HasDatabaseName("ix_admissions_patient_active")
                .IsUnique()
                .HasFilter("\"DischargeDate\" IS NULL");

            modelBuilder.Entity<BedTransfer>()
                .HasIndex(bt => bt.BedId)
                .HasDatabaseName("ix_bed_transfers_bed_active")
                .IsUnique()
                .HasFilter("\"EndDate\" IS NULL");

            modelBuilder.Entity<BedTransfer>()
                .HasIndex(bt => bt.AdmissionId)
                .HasDatabaseName("ix_bed_transfers_admission_active")
                .IsUnique()
                .HasFilter("\"EndDate\" IS NULL");

            modelBuilder.Entity<MedicineBatch>()
                .Property(mb => mb.Version)
                .IsRowVersion();

            modelBuilder.Entity<MedicineBatch>()
                .HasIndex(mb => new { mb.MedicineId, mb.BatchNumber })
                .HasDatabaseName("ix_medicine_batches_medicine_batch_number")
                .IsUnique();

            modelBuilder.Entity<Prescription>()
                .Property(p => p.Version)
                .IsRowVersion();

            modelBuilder.Entity<BedTransfer>()
                .HasOne(bt => bt.Bed)
                .WithMany(b => b.BedTransfers)
                .HasForeignKey(bt => bt.BedId)
                .OnDelete(DeleteBehavior.Restrict);



            modelBuilder.Entity<Operation>()
                .HasOne(o => o.Surgeon)
                .WithMany()
                .HasForeignKey(o => o.SurgeonId)
                .OnDelete(DeleteBehavior.Restrict);

            modelBuilder.Entity<Operation>()
                .HasOne(o => o.OperatingTheatre)
                .WithMany()
                .HasForeignKey(o => o.OperatingTheatreId)
                .OnDelete(DeleteBehavior.Restrict);

            modelBuilder.Entity<Operation>()
                .HasOne(o => o.Admission)
                .WithMany()
                .HasForeignKey(o => o.AdmissionId)
                .OnDelete(DeleteBehavior.Restrict);

            modelBuilder.Entity<Operation>()
                .HasOne(o => o.ReservedRecoveryBed)
                .WithMany()
                .HasForeignKey(o => o.ReservedRecoveryBedId)
                .OnDelete(DeleteBehavior.Restrict);

            modelBuilder.Entity<Operation>().ToTable(t =>
            {
                t.HasCheckConstraint("ck_operations_procedure_fee_nonneg", "\"ProcedureFee\" >= 0");
                t.HasCheckConstraint("ck_operations_time_order", "\"EndTime\" IS NULL OR \"EndTime\" > \"OperationDatetime\"");
            });

            modelBuilder.Entity<PaymentIntent>()
                .HasOne(pi => pi.Bill)
                .WithMany()
                .HasForeignKey(pi => pi.BillId)
                .OnDelete(DeleteBehavior.Restrict);

            modelBuilder.Entity<PaymentIntent>()
                .HasOne(pi => pi.InitiatedByUser)
                .WithMany()
                .HasForeignKey(pi => pi.InitiatedByUserId)
                .OnDelete(DeleteBehavior.Restrict);

            modelBuilder.Entity<PaymentIntent>().ToTable(t =>
                t.HasCheckConstraint("ck_payment_intents_amount_pos", "\"ExpectedAmount\" > 0"));

            modelBuilder.Entity<BillItem>()
                .HasOne(bi => bi.Prescription)
                .WithMany()
                .HasForeignKey(bi => bi.PrescriptionId)
                .OnDelete(DeleteBehavior.Restrict);

            modelBuilder.Entity<BillItem>()
                .HasOne(bi => bi.Operation)
                .WithMany()
                .HasForeignKey(bi => bi.OperationId)
                .OnDelete(DeleteBehavior.Restrict);

            modelBuilder.Entity<BillItem>()
                .HasOne(bi => bi.BedTransfer)
                .WithMany()
                .HasForeignKey(bi => bi.BedTransferId)
                .OnDelete(DeleteBehavior.Restrict);

            modelBuilder.Entity<BillItem>()
                .HasIndex(bi => bi.PrescriptionId)
                .HasDatabaseName("ix_bill_items_prescription_id")
                .IsUnique()
                .HasFilter("\"PrescriptionId\" IS NOT NULL");

            modelBuilder.Entity<BillItem>()
                .HasIndex(bi => bi.OperationId)
                .HasDatabaseName("ix_bill_items_operation_id")
                .IsUnique()
                .HasFilter("\"OperationId\" IS NOT NULL");

            modelBuilder.Entity<BillItem>().ToTable(t =>
                t.HasCheckConstraint("ck_bill_items_date_order", "\"BilledFromDate\" IS NULL OR \"BilledToDate\" IS NULL OR \"BilledToDate\" >= \"BilledFromDate\""));

            modelBuilder.Entity<Prescription>()
                .HasOne(p => p.Doctor)
                .WithMany()
                .HasForeignKey(p => p.DoctorId)
                .OnDelete(DeleteBehavior.Restrict);

            modelBuilder.Entity<Prescription>()
                .HasOne(p => p.DispensedBy)
                .WithMany()
                .HasForeignKey(p => p.DispensedById)
                .OnDelete(DeleteBehavior.Restrict);

            modelBuilder.Entity<PrescriptionItem>()
                .HasOne(pi => pi.Medicine)
                .WithMany()
                .HasForeignKey(pi => pi.MedicineId)
                .OnDelete(DeleteBehavior.Restrict);

            modelBuilder.Entity<Bill>()
                .Property(b => b.Version)
                .IsRowVersion();

            modelBuilder.Entity<Bill>()
                .HasOne(b => b.DiscountApprovedBy)
                .WithMany()
                .HasForeignKey(b => b.DiscountApprovedById)
                .OnDelete(DeleteBehavior.Restrict);

            modelBuilder.Entity<PaymentTransaction>()
                .HasOne(pt => pt.ProcessedBy)
                .WithMany()
                .HasForeignKey(pt => pt.ProcessedById)
                .OnDelete(DeleteBehavior.Restrict);

            modelBuilder.Entity<PaymentTransaction>()
                .HasOne(pt => pt.Bill)
                .WithMany(b => b.PaymentTransactions)
                .HasForeignKey(pt => pt.BillId)
                .OnDelete(DeleteBehavior.Restrict);

            modelBuilder.Entity<PaymentTransaction>()
                .HasOne(pt => pt.ReferenceTransaction)
                .WithMany()
                .HasForeignKey(pt => pt.ReferenceTransactionId)
                .OnDelete(DeleteBehavior.Restrict);

            // Filtered unique index: guarantees ledger idempotency for payment gateway transactions (bKash/card)
            modelBuilder.Entity<PaymentTransaction>()
                .HasIndex(pt => pt.TransactionId)
                .HasDatabaseName("ix_payment_transactions_transaction_id")
                .IsUnique()
                .HasFilter("\"TransactionId\" IS NOT NULL");

            // Guarantees no two transactions share the same PreviousHash (prevents concurrent hash-chain forks)
            modelBuilder.Entity<PaymentTransaction>()
                .HasIndex(pt => pt.PreviousHash)
                .HasDatabaseName("ix_payment_transactions_previous_hash")
                .IsUnique()
                .HasFilter("\"PreviousHash\" IS NOT NULL");

            // Consistent decimal precision across monetary, vital, and dosage columns
            modelBuilder.Entity<Bed>().Property(b => b.DailyRate).HasPrecision(18, 2);
            modelBuilder.Entity<Bill>().Property(b => b.SubtotalAmount).HasPrecision(18, 2);
            modelBuilder.Entity<Bill>().Property(b => b.DiscountAmount).HasPrecision(18, 2);
            modelBuilder.Entity<Bill>().Property(b => b.NetTotal).HasPrecision(18, 2);
            modelBuilder.Entity<Bill>().Property(b => b.PaidAmount).HasPrecision(18, 2);
            modelBuilder.Entity<BillItem>().Property(bi => bi.Amount).HasPrecision(18, 2);
            modelBuilder.Entity<Medicine>().Property(m => m.UnitPrice).HasPrecision(18, 2);
            modelBuilder.Entity<PrescriptionItem>().Property(pi => pi.UnitPrice).HasPrecision(18, 2);
            modelBuilder.Entity<PrescriptionItem>().Property(pi => pi.DoseMorning).HasPrecision(6, 2);
            modelBuilder.Entity<PrescriptionItem>().Property(pi => pi.DoseAfternoon).HasPrecision(6, 2);
            modelBuilder.Entity<PrescriptionItem>().Property(pi => pi.DoseEvening).HasPrecision(6, 2);
            modelBuilder.Entity<PatientVital>().Property(v => v.BloodSugar).HasPrecision(6, 2);
            modelBuilder.Entity<PatientVital>().Property(v => v.Spo2).HasPrecision(6, 2);
            modelBuilder.Entity<PatientVital>().Property(v => v.Temperature).HasPrecision(6, 2);
            modelBuilder.Entity<PatientVital>().Property(v => v.WeightKg).HasPrecision(6, 2);

            // Store JSON payloads as native PostgreSQL jsonb for validation & indexing
            modelBuilder.Entity<AiSuggestion>().Property(s => s.PayloadJson).HasColumnType("jsonb");
            modelBuilder.Entity<AiSuggestion>().Property(s => s.EditedPayloadJson).HasColumnType("jsonb");
            modelBuilder.Entity<AiSuggestion>().Property(s => s.SourceRecordIds).HasColumnType("jsonb");
            modelBuilder.Entity<Prescription>().Property(p => p.SafetyWarningsJson).HasColumnType("jsonb");

            // Missing operational composite/partial indexes
            modelBuilder.Entity<Prescription>()
                .HasIndex(p => new { p.PatientId, p.Status, p.IsBilled })
                .HasDatabaseName("ix_prescriptions_patient_status_billed");

            modelBuilder.Entity<Bill>()
                .HasIndex(b => new { b.PatientId, b.Status })
                .HasDatabaseName("ix_bills_patient_status");

            modelBuilder.Entity<Operation>()
                .HasIndex(o => new { o.SurgeonId, o.OperationDatetime })
                .HasDatabaseName("ix_operations_surgeon_active")
                .HasFilter("\"Status\" <> 3");

            modelBuilder.Entity<AiSuggestion>()
                .HasIndex(s => new { s.PatientId, s.SuggestionType, s.CreatedAt })
                .HasDatabaseName("ix_ai_suggestions_patient_type_created")
                .IsDescending(false, false, true);

            modelBuilder.Entity<PatientVital>()
                .HasOne(v => v.RecordedBy)
                .WithMany()
                .HasForeignKey(v => v.RecordedById)
                .OnDelete(DeleteBehavior.Restrict);

            modelBuilder.Entity<MedicalRecord>()
                .HasOne(r => r.Doctor)
                .WithMany()
                .HasForeignKey(r => r.DoctorId)
                .OnDelete(DeleteBehavior.Restrict);

            modelBuilder.Entity<Prescription>()
                .HasOne(p => p.Appointment)
                .WithMany()
                .HasForeignKey(p => p.AppointmentId)
                .OnDelete(DeleteBehavior.SetNull);

            modelBuilder.Entity<Prescription>()
                .HasOne(p => p.DiscontinuedBy)
                .WithMany()
                .HasForeignKey(p => p.DiscontinuedById)
                .OnDelete(DeleteBehavior.Restrict);

            modelBuilder.Entity<PatientAllergy>()
                .HasOne(a => a.RecordedBy)
                .WithMany()
                .HasForeignKey(a => a.RecordedById)
                .OnDelete(DeleteBehavior.Restrict);

            // Server-computed, case/whitespace-normalized shadow copy of Substance, used
            // only to key the uniqueness check below so "Penicillin" and "penicillin " land
            // on the same row instead of silently duplicating.
            modelBuilder.Entity<PatientAllergy>()
                .Property<string>("SubstanceNormalized")
                .HasComputedColumnSql("lower(btrim(\"Substance\"))", stored: true);

            // One row per (patient, substance): prevents the same allergy being recorded
            // twice, which would otherwise make the P4 safety check fire duplicate
            // warnings. Composite and leading on PatientId, so it also serves plain
            // "this patient's allergies" lookups — no separate PatientId index needed.
            modelBuilder.Entity<PatientAllergy>()
                .HasIndex("PatientId", "SubstanceNormalized")
                .IsUnique();

            modelBuilder.Entity<AiSuggestion>()
                .HasOne(s => s.ReviewedBy)
                .WithMany()
                .HasForeignKey(s => s.ReviewedById)
                .OnDelete(DeleteBehavior.Restrict);

            // A patient's portal login, if the front desk issued one. Unique so one login
            // can't be attached to two patient records.
            modelBuilder.Entity<Patient>()
                .HasOne(p => p.User)
                .WithMany()
                .HasForeignKey(p => p.UserId)
                .OnDelete(DeleteBehavior.Restrict);

            modelBuilder.Entity<Patient>()
                .HasIndex(p => p.UserId)
                .IsUnique();

            // Self-referencing link for dependent / family accounts (pediatric care)
            modelBuilder.Entity<Patient>()
                .HasOne(p => p.GuardianPatient)
                .WithMany(g => g.Dependents)
                .HasForeignKey(p => p.GuardianPatientId)
                .OnDelete(DeleteBehavior.Restrict);

            modelBuilder.Entity<Patient>()
                .HasIndex(p => p.GuardianPatientId);

            // Seed Data
            modelBuilder.Entity<Role>().HasData(
                new Role { Id = 1, RoleName = "Admin", Permissions = "All", CreatedAt = new System.DateTime(2024, 1, 1, 0, 0, 0, System.DateTimeKind.Utc), UpdatedAt = new System.DateTime(2024, 1, 1, 0, 0, 0, System.DateTimeKind.Utc) },
                new Role { Id = 2, RoleName = "Doctor", Permissions = "Read, Write_Patient", CreatedAt = new System.DateTime(2024, 1, 1, 0, 0, 0, System.DateTimeKind.Utc), UpdatedAt = new System.DateTime(2024, 1, 1, 0, 0, 0, System.DateTimeKind.Utc) },
                new Role { Id = 3, RoleName = "Assistant", Permissions = "Read, Write_Admission", CreatedAt = new System.DateTime(2024, 1, 1, 0, 0, 0, System.DateTimeKind.Utc), UpdatedAt = new System.DateTime(2024, 1, 1, 0, 0, 0, System.DateTimeKind.Utc) },
                new Role { Id = 4, RoleName = "Pharmacist", Permissions = "Read, Write_Inventory", CreatedAt = new System.DateTime(2024, 1, 1, 0, 0, 0, System.DateTimeKind.Utc), UpdatedAt = new System.DateTime(2024, 1, 1, 0, 0, 0, System.DateTimeKind.Utc) },
                new Role { Id = 5, RoleName = "Receptionist", Permissions = "Read, Write_Patient, Write_Admission, Write_Billing", CreatedAt = new System.DateTime(2024, 1, 1, 0, 0, 0, System.DateTimeKind.Utc), UpdatedAt = new System.DateTime(2024, 1, 1, 0, 0, 0, System.DateTimeKind.Utc) },
                new Role { Id = 6, RoleName = "Patient", Permissions = "Read_Own", CreatedAt = new System.DateTime(2024, 1, 1, 0, 0, 0, System.DateTimeKind.Utc), UpdatedAt = new System.DateTime(2024, 1, 1, 0, 0, 0, System.DateTimeKind.Utc) }
            );

            modelBuilder.Entity<User>().HasData(
                new User {
                    Id = 1,
                    RoleId = 1,
                    Username = "admin",
                    FullName = "System Admin",
                    Category = "Management",
                    SecurityStamp = "seed-security-stamp-admin-000001",
                    CreatedAt = new System.DateTime(2024, 1, 1, 0, 0, 0, System.DateTimeKind.Utc),
                    UpdatedAt = new System.DateTime(2024, 1, 1, 0, 0, 0, System.DateTimeKind.Utc)
                },
                new User {
                    Id = 100,
                    RoleId = 2,
                    Username = "drmock",
                    FullName = "Dr. Mock",
                    Category = "Consultant",
                    SecurityStamp = "seed-security-stamp-drmock-000100",
                    CreatedAt = new System.DateTime(2024, 1, 1, 0, 0, 0, System.DateTimeKind.Utc),
                    UpdatedAt = new System.DateTime(2024, 1, 1, 0, 0, 0, System.DateTimeKind.Utc)
                },
                new User {
                    Id = 1010,
                    RoleId = 4,
                    Username = "pharmacistmock",
                    FullName = "Pharmacist Mock",
                    Category = "Pharmacy",
                    SecurityStamp = "seed-security-stamp-pharm-001010",
                    CreatedAt = new System.DateTime(2024, 1, 1, 0, 0, 0, System.DateTimeKind.Utc),
                    UpdatedAt = new System.DateTime(2024, 1, 1, 0, 0, 0, System.DateTimeKind.Utc)
                }
            );
            // NOTE: PasswordHash for these seeded rows is populated by the raw-SQL backfill in the
            // AddClinicalDataModel migration (hashing whatever plaintext already lives in the legacy
            // Password column), not here — HasData can't call BCrypt at migration-generation time
            // without baking a fixed hash into the snapshot for every future re-seed.

            modelBuilder.Entity<Bed>().HasData(
                new Bed { Id = 1, BedNumber = "ICU-01", Category = BedCategory.ICU, DailyRate = 5000, CreatedAt = new System.DateTime(2024, 1, 1, 0, 0, 0, System.DateTimeKind.Utc), UpdatedAt = new System.DateTime(2024, 1, 1, 0, 0, 0, System.DateTimeKind.Utc) },
                new Bed { Id = 2, BedNumber = "WD-101", Category = BedCategory.GeneralWard, DailyRate = 1000, CreatedAt = new System.DateTime(2024, 1, 1, 0, 0, 0, System.DateTimeKind.Utc), UpdatedAt = new System.DateTime(2024, 1, 1, 0, 0, 0, System.DateTimeKind.Utc) },
                new Bed { Id = 3, BedNumber = "CABIN-05", Category = BedCategory.Cabin, DailyRate = 3500, CreatedAt = new System.DateTime(2024, 1, 1, 0, 0, 0, System.DateTimeKind.Utc), UpdatedAt = new System.DateTime(2024, 1, 1, 0, 0, 0, System.DateTimeKind.Utc) }
            );

            modelBuilder.Entity<OperatingTheatre>().HasData(
                new OperatingTheatre { Id = 1, Code = "OT-1", Name = "OT-1 (General Surgery)", IsActive = true, CreatedAt = new System.DateTime(2024, 1, 1, 0, 0, 0, System.DateTimeKind.Utc), UpdatedAt = new System.DateTime(2024, 1, 1, 0, 0, 0, System.DateTimeKind.Utc) },
                new OperatingTheatre { Id = 2, Code = "OT-2", Name = "OT-2 (Orthopedic & Trauma)", IsActive = true, CreatedAt = new System.DateTime(2024, 1, 1, 0, 0, 0, System.DateTimeKind.Utc), UpdatedAt = new System.DateTime(2024, 1, 1, 0, 0, 0, System.DateTimeKind.Utc) },
                new OperatingTheatre { Id = 3, Code = "OT-3", Name = "OT-3 (Laparoscopic / Day Care)", IsActive = true, CreatedAt = new System.DateTime(2024, 1, 1, 0, 0, 0, System.DateTimeKind.Utc), UpdatedAt = new System.DateTime(2024, 1, 1, 0, 0, 0, System.DateTimeKind.Utc) },
                new OperatingTheatre { Id = 4, Code = "OT-CARDIAC", Name = "Cardiac OT", IsActive = true, CreatedAt = new System.DateTime(2024, 1, 1, 0, 0, 0, System.DateTimeKind.Utc), UpdatedAt = new System.DateTime(2024, 1, 1, 0, 0, 0, System.DateTimeKind.Utc) },
                new OperatingTheatre { Id = 5, Code = "OT-NEURO", Name = "Neuro OT", IsActive = true, CreatedAt = new System.DateTime(2024, 1, 1, 0, 0, 0, System.DateTimeKind.Utc), UpdatedAt = new System.DateTime(2024, 1, 1, 0, 0, 0, System.DateTimeKind.Utc) }
            );

            modelBuilder.Entity<Medicine>().HasData(
                new Medicine { Id = 1, Name = "Napa 500mg", GenericName = "Paracetamol", Strength = "500mg", TherapeuticClass = "Analgesic/Antipyretic", UnitPrice = 2.50m, StockQuantity = 1000, CreatedAt = new System.DateTime(2024, 1, 1, 0, 0, 0, System.DateTimeKind.Utc), UpdatedAt = new System.DateTime(2024, 1, 1, 0, 0, 0, System.DateTimeKind.Utc) },
                new Medicine { Id = 2, Name = "Ace 500mg", GenericName = "Paracetamol", Strength = "500mg", TherapeuticClass = "Analgesic/Antipyretic", UnitPrice = 2.00m, StockQuantity = 1500, CreatedAt = new System.DateTime(2024, 1, 1, 0, 0, 0, System.DateTimeKind.Utc), UpdatedAt = new System.DateTime(2024, 1, 1, 0, 0, 0, System.DateTimeKind.Utc) },
                new Medicine { Id = 3, Name = "Zithromax 500mg", GenericName = "Azithromycin", Strength = "500mg", TherapeuticClass = "Macrolide Antibiotic", UnitPrice = 35.00m, StockQuantity = 50, CreatedAt = new System.DateTime(2024, 1, 1, 0, 0, 0, System.DateTimeKind.Utc), UpdatedAt = new System.DateTime(2024, 1, 1, 0, 0, 0, System.DateTimeKind.Utc) },
                new Medicine { Id = 4, Name = "Azithral 500mg", GenericName = "Azithromycin", Strength = "500mg", TherapeuticClass = "Macrolide Antibiotic", UnitPrice = 25.00m, StockQuantity = 300, CreatedAt = new System.DateTime(2024, 1, 1, 0, 0, 0, System.DateTimeKind.Utc), UpdatedAt = new System.DateTime(2024, 1, 1, 0, 0, 0, System.DateTimeKind.Utc) },
                new Medicine { Id = 5, Name = "Zmax 500mg", GenericName = "Azithromycin", Strength = "500mg", TherapeuticClass = "Macrolide Antibiotic", UnitPrice = 30.00m, StockQuantity = 0, CreatedAt = new System.DateTime(2024, 1, 1, 0, 0, 0, System.DateTimeKind.Utc), UpdatedAt = new System.DateTime(2024, 1, 1, 0, 0, 0, System.DateTimeKind.Utc) },
                new Medicine { Id = 6, Name = "Seclo 20mg", GenericName = "Omeprazole", Strength = "20mg", TherapeuticClass = "Proton Pump Inhibitor", UnitPrice = 5.00m, StockQuantity = 600, CreatedAt = new System.DateTime(2024, 1, 1, 0, 0, 0, System.DateTimeKind.Utc), UpdatedAt = new System.DateTime(2024, 1, 1, 0, 0, 0, System.DateTimeKind.Utc) },
                new Medicine { Id = 7, Name = "Alatrol 10mg", GenericName = "Cetirizine", Strength = "10mg", TherapeuticClass = "Antihistamine", UnitPrice = 2.50m, StockQuantity = 1200, CreatedAt = new System.DateTime(2024, 1, 1, 0, 0, 0, System.DateTimeKind.Utc), UpdatedAt = new System.DateTime(2024, 1, 1, 0, 0, 0, System.DateTimeKind.Utc) }
            );
        }
    }
}