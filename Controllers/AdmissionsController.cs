using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Rendering;
using Microsoft.EntityFrameworkCore;
using HospitalManagementSystem.Models;
using HospitalManagementSystem.Models.ViewModels;
using HospitalManagementSystem.Services;

namespace HospitalManagementSystem.Controllers
{
    [Authorize(Roles = "Admin,Receptionist,Doctor")]
    public class AdmissionsController : Controller
    {
        private readonly ApplicationDbContext _context;
        private readonly IAdmissionService _admissionService;
        private readonly ILookupCacheService? _lookupCache;

        public AdmissionsController(
            ApplicationDbContext context,
            IAdmissionService admissionService,
            ILookupCacheService? lookupCache = null)
        {
            _context = context;
            _admissionService = admissionService;
            _lookupCache = lookupCache;
        }

        // GET: Admissions
        [Authorize(Roles = "Admin,Receptionist")]
        public async Task<IActionResult> Index()
        {
            var admissions = await _context.Admissions
                .AsNoTracking()
                .AsSplitQuery()
                .Include(a => a.Patient)
                .Include(a => a.AdmittingDoctor)
                .Include(a => a.BedTransfers).ThenInclude(bt => bt.Bed)
                .OrderByDescending(a => a.AdmissionDate)
                .ToListAsync();
            return View(admissions);
        }

        // GET: Admissions/Create
        [Authorize(Roles = "Admin,Receptionist")]
        public async Task<IActionResult> Create()
        {
            var doctors = _lookupCache != null
                ? await _lookupCache.GetDoctorsAsync()
                : await _context.Users.AsNoTracking()
                    .Where(u => u.Role.RoleName == "Doctor")
                    .OrderBy(u => u.FullName)
                    .Select(u => new DoctorLookupItem(u.Id, u.FullName, u.Category))
                    .ToListAsync();

            ViewData["DoctorId"] = new SelectList(doctors, "Id", "FullName");

            var availableBeds = await _admissionService.GetAvailableBedsAsync();
            ViewBag.AvailableBedsList = availableBeds
                .Select(b => new { b.Id, Category = b.Category.ToString(), b.DisplayName })
                .ToList();

            return View();
        }

        // POST: Admissions/Create
        [HttpPost]
        [ValidateAntiForgeryToken]
        [Authorize(Roles = "Admin,Receptionist")]
        public async Task<IActionResult> Create([Bind("PatientId,AdmittingDoctorId,AdmissionDate")] Admission admission, int? BedId)
        {
            ModelState.Remove("Patient");
            ModelState.Remove("AdmittingDoctor");
            ModelState.Remove("BedTransfers");

            if (ModelState.IsValid)
            {
                var result = await _admissionService.AdmitPatientAsync(
                    admission.PatientId,
                    admission.AdmittingDoctorId,
                    admission.AdmissionDate,
                    BedId);

                if (result.Succeeded)
                {
                    TempData["SuccessMessage"] = "Patient admitted successfully.";
                    return RedirectToAction(nameof(Index));
                }

                ModelState.AddModelError(string.Empty, result.ErrorMessage ?? "Unable to create admission.");
            }

            ViewData["DoctorId"] = new SelectList(_context.Users.Where(u => u.Role.RoleName == "Doctor"), "Id", "FullName", admission.AdmittingDoctorId);

            var availableBeds = await _admissionService.GetAvailableBedsAsync(BedId);
            ViewBag.AvailableBedsList = availableBeds
                .Select(b => new { b.Id, Category = b.Category.ToString(), b.DisplayName })
                .ToList();
            ViewBag.SelectedBedId = BedId;

            return View(admission);
        }

        // GET: Admissions/Discharge/5
        [Authorize(Roles = "Admin,Receptionist")]
        public async Task<IActionResult> Discharge(int? id)
        {
            if (id == null) return NotFound();

            var admission = await _context.Admissions
                .Include(a => a.Patient)
                .Include(a => a.BedTransfers).ThenInclude(bt => bt.Bed)
                .FirstOrDefaultAsync(m => m.Id == id);

            if (admission == null) return NotFound();

            if (admission.DischargeDate.HasValue)
            {
                TempData["ErrorMessage"] = "This patient has already been discharged.";
                return RedirectToAction(nameof(Index));
            }

            var summary = await _admissionService.GetDischargeFinancialSummaryAsync(admission);

            ViewBag.UnbilledPrescriptionsCount = summary.UnbilledPrescriptionsCount;
            ViewBag.UnbilledPharmacyTotal = summary.UnbilledPharmacyTotal;
            ViewBag.TotalStayDays = summary.TotalStayDays;
            ViewBag.UnbilledCabinRent = summary.UnbilledCabinRent;
            ViewBag.AccruedCabinRent = summary.AccruedCabinRent;
            ViewBag.OutstandingBillsCount = summary.OutstandingBillsCount;
            ViewBag.OutstandingBalance = summary.OutstandingBalance;
            ViewBag.HasPendingFinancials = summary.HasPendingFinancials;

            return View(admission);
        }

        // POST: Admissions/Discharge/5
        [HttpPost, ActionName("Discharge")]
        [ValidateAntiForgeryToken]
        [Authorize(Roles = "Admin,Receptionist")]
        public async Task<IActionResult> DischargeConfirmed(int id)
        {
            var result = await _admissionService.DischargePatientAsync(id);
            if (result.IsNotFound) return NotFound();

            if (result.Succeeded)
            {
                TempData["SuccessMessage"] = "Patient discharged successfully.";
            }
            else
            {
                TempData["ErrorMessage"] = result.ErrorMessage ?? "Unable to discharge patient.";
            }

            return RedirectToAction(nameof(Index));
        }

        // GET: Admissions/Edit/5
        [Authorize(Roles = "Admin,Receptionist")]
        public async Task<IActionResult> Edit(int? id)
        {
            if (id == null) return NotFound();

            var admission = await _context.Admissions
                .Include(a => a.Patient)
                .FirstOrDefaultAsync(a => a.Id == id);

            if (admission == null) return NotFound();

            ViewData["DoctorId"] = new SelectList(_context.Users.Where(u => u.Role.RoleName == "Doctor"), "Id", "FullName", admission.AdmittingDoctorId);
            return View(admission);
        }

        // POST: Admissions/Edit/5
        [HttpPost]
        [ValidateAntiForgeryToken]
        [Authorize(Roles = "Admin,Receptionist")]
        public async Task<IActionResult> Edit(int id, [Bind("Id,AdmittingDoctorId,AdmissionDate")] Admission admission)
        {
            if (id != admission.Id) return NotFound();

            ModelState.Remove("Patient");
            ModelState.Remove("AdmittingDoctor");
            ModelState.Remove("BedTransfers");

            if (ModelState.IsValid)
            {
                var result = await _admissionService.UpdateAdmissionAsync(id, admission.AdmittingDoctorId, admission.AdmissionDate);
                if (result.IsNotFound) return NotFound();

                if (result.Succeeded)
                {
                    TempData["SuccessMessage"] = "Admission updated successfully.";
                    return RedirectToAction(nameof(Index));
                }

                ModelState.AddModelError(nameof(admission.AdmittingDoctorId), result.ErrorMessage ?? "Unable to update admission.");
            }

            var tracked = await _context.Admissions.Include(a => a.Patient).FirstOrDefaultAsync(a => a.Id == id);
            if (tracked == null) return NotFound();

            ViewData["DoctorId"] = new SelectList(_context.Users.Where(u => u.Role.RoleName == "Doctor"), "Id", "FullName", admission.AdmittingDoctorId);
            return View(tracked);
        }

        // GET: Admissions/TransferBed/5
        [Authorize(Roles = "Admin,Receptionist")]
        public async Task<IActionResult> TransferBed(int? id)
        {
            if (id == null) return NotFound();

            var admission = await _context.Admissions
                .Include(a => a.Patient)
                .Include(a => a.BedTransfers).ThenInclude(bt => bt.Bed)
                .FirstOrDefaultAsync(a => a.Id == id);

            if (admission == null) return NotFound();

            if (admission.DischargeDate.HasValue)
            {
                TempData["ErrorMessage"] = "Cannot transfer beds for a patient who has already been discharged.";
                return RedirectToAction(nameof(Index));
            }

            var currentTransfer = admission.BedTransfers.FirstOrDefault(bt => bt.EndDate == null);
            ViewBag.CurrentBed = currentTransfer?.Bed;

            var availableBeds = await _admissionService.GetAvailableBedsAsync();
            ViewBag.AvailableBedsList = availableBeds
                .Select(b => new { b.Id, Category = b.Category.ToString(), b.DisplayName })
                .ToList();
            return View(admission);
        }

        // POST: Admissions/TransferBed/5
        [HttpPost]
        [ValidateAntiForgeryToken]
        [Authorize(Roles = "Admin,Receptionist")]
        public async Task<IActionResult> TransferBed(int id, int BedId)
        {
            var result = await _admissionService.TransferBedAsync(id, BedId);
            if (result.IsNotFound) return NotFound();

            if (result.Succeeded)
            {
                TempData["SuccessMessage"] = result.InfoMessage ?? "Patient successfully transferred to the new bed.";
                return RedirectToAction(nameof(Index));
            }

            TempData["ErrorMessage"] = result.ErrorMessage ?? "Unable to transfer bed.";
            if (result.ErrorMessage?.Contains("already been discharged", StringComparison.OrdinalIgnoreCase) == true)
            {
                return RedirectToAction(nameof(Index));
            }
            return RedirectToAction(nameof(TransferBed), new { id });
        }

        // GET: Admissions/Delete/5
        [Authorize(Roles = "Admin,Receptionist")]
        public async Task<IActionResult> Delete(int? id)
        {
            if (id == null) return NotFound();

            var admission = await _context.Admissions
                .Include(a => a.Patient)
                .Include(a => a.AdmittingDoctor)
                .FirstOrDefaultAsync(m => m.Id == id);

            if (admission == null) return NotFound();

            ViewBag.HasBills = await _context.Bills.AnyAsync(b => b.AdmissionId == id);
            return View(admission);
        }

        // POST: Admissions/Delete/5
        [HttpPost, ActionName("Delete")]
        [ValidateAntiForgeryToken]
        [Authorize(Roles = "Admin,Receptionist")]
        public async Task<IActionResult> DeleteConfirmed(int id)
        {
            if (await _context.Bills.AnyAsync(b => b.AdmissionId == id))
            {
                TempData["ErrorMessage"] = "Cannot delete this admission because billing records are attached to it. Please void or adjust associated bills first.";
                return RedirectToAction(nameof(Index));
            }

            var admission = await _context.Admissions
                .Include(a => a.BedTransfers)
                .FirstOrDefaultAsync(a => a.Id == id);

            if (admission != null)
            {
                try
                {
                    _context.Admissions.Remove(admission);
                    await _context.SaveChangesAsync();
                    TempData["SuccessMessage"] = "Admission deleted successfully.";
                }
                catch (DbUpdateException)
                {
                    TempData["ErrorMessage"] = "Unable to delete admission due to linked database records. Ensure all related bills and transactions are resolved.";
                }
            }

            return RedirectToAction(nameof(Index));
        }

        // GET: Admissions/DischargeSummary/5
        [Authorize(Roles = "Admin,Receptionist,Doctor")]
        public async Task<IActionResult> DischargeSummary(int? id)
        {
            if (id == null) return NotFound();

            var vm = await BuildDischargeSummaryModelAsync(_context, id.Value);
            if (vm == null) return NotFound();

            return View(vm);
        }

        internal static async Task<DischargeSummaryViewModel?> BuildDischargeSummaryModelAsync(
            ApplicationDbContext context,
            int admissionId)
        {
            var admission = await context.Admissions
                .AsNoTracking()
                .AsSplitQuery()
                .Include(a => a.Patient)
                .Include(a => a.AdmittingDoctor)
                .Include(a => a.BedTransfers)
                    .ThenInclude(bt => bt.Bed)
                .FirstOrDefaultAsync(a => a.Id == admissionId);

            if (admission == null) return null;

            var windowStart = admission.AdmissionDate.AddHours(-24);
            var windowEnd = (admission.DischargeDate ?? DateTime.UtcNow).AddHours(24);

            var records = await context.MedicalRecords
                .AsNoTracking()
                .Include(r => r.Doctor)
                .Where(r => r.PatientId == admission.PatientId
                         && r.RecordedAt >= windowStart
                         && r.RecordedAt <= windowEnd)
                .OrderBy(r => r.RecordedAt)
                .ToListAsync();

            var operations = await context.Operations
                .AsNoTracking()
                .Include(o => o.Surgeon)
                .Where(o => o.PatientId == admission.PatientId
                         && o.Status != OperationStatus.Cancelled
                         && (o.AdmissionId == admission.Id
                             || (o.OperationDatetime >= windowStart && o.OperationDatetime <= windowEnd)))
                .OrderBy(o => o.OperationDatetime)
                .ToListAsync();

            var prescriptions = await context.Prescriptions
                .AsNoTracking()
                .AsSplitQuery()
                .Include(p => p.PrescriptionItems)
                    .ThenInclude(pi => pi.Medicine)
                .Where(p => p.PatientId == admission.PatientId
                         && p.Status != PrescriptionStatus.Cancelled
                         && p.CreatedAt >= windowStart
                         && p.CreatedAt <= windowEnd)
                .OrderBy(p => p.CreatedAt)
                .ToListAsync();

            var bills = await context.Bills
                .AsNoTracking()
                .Include(b => b.PaymentTransactions)
                .Where(b => b.AdmissionId == admission.Id)
                .ToListAsync();

            var totalBilled = bills.Sum(b => b.NetTotal);
            var totalPaid = bills.Sum(b => Math.Max(0m, b.PaymentTransactions.Sum(t => t.SignedAmount)));

            var startLocal = HospitalClock.ToHospitalLocal(admission.AdmissionDate).Date;
            var endLocal = HospitalClock.ToHospitalLocal(admission.DischargeDate ?? DateTime.UtcNow).Date;
            var stayDays = Math.Max(1, (endLocal - startLocal).Days + 1);

            return new DischargeSummaryViewModel
            {
                Admission = admission,
                LengthOfStayDays = stayDays,
                MedicalRecords = records,
                Operations = operations,
                Prescriptions = prescriptions,
                TotalBilled = totalBilled,
                TotalPaid = totalPaid
            };
        }
    }
}
