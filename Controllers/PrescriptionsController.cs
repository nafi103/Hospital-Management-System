using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Rendering;
using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.Authorization;
using HospitalManagementSystem.Models;
using HospitalManagementSystem.Services;

namespace HospitalManagementSystem.Controllers
{
    // Multiple [Authorize(Roles=...)] attributes on the same request (class + method) are
    // ANDed together, not overridden - a narrower class-level list can't be widened by a
    // broader one on a single action. So the class level is the widest set anything here
    // needs (staff + Patient, for Print), and every action that must stay staff-only
    // narrows back down with its own [Authorize] - Create and Dispense already did this
    // for their doctor/pharmacist-only rules; Index and Details need the same treatment
    // now that Patient is in the class-level set.
    [Authorize(Roles = "Doctor,Pharmacist,Admin,Patient")]
    public class PrescriptionsController : Controller
    {
        private readonly ApplicationDbContext _context;
        private readonly IPharmacyDispenseService _pharmacyService;

        public PrescriptionsController(ApplicationDbContext context, IPharmacyDispenseService pharmacyService)
        {
            _context = context;
            _pharmacyService = pharmacyService;
        }

        // GET: Prescriptions
        [Authorize(Roles = "Doctor,Pharmacist,Admin")]
        public async Task<IActionResult> Index(int page = 1, int pageSize = 50)
        {
            page = Math.Max(1, page);
            pageSize = Math.Clamp(pageSize, 10, 200);

            var query = _context.Prescriptions
                .AsNoTracking()
                .Include(p => p.Patient)
                .Include(p => p.Doctor);

            var totalCount = await query.CountAsync();
            var prescriptions = await query
                .OrderBy(p => p.Status)
                .ThenByDescending(p => p.CreatedAt)
                .Skip((page - 1) * pageSize)
                .Take(pageSize)
                .ToListAsync();

            ViewBag.CurrentPage = page;
            ViewBag.PageSize = pageSize;
            ViewBag.TotalCount = totalCount;
            ViewBag.TotalPages = (int)Math.Ceiling(totalCount / (double)pageSize);

            return View(prescriptions);
        }

        // GET: Prescriptions/Print/5 - the only action here a Patient can reach, and only
        // for their own prescription (inherits the class-level policy; no narrowing here).
        public async Task<IActionResult> Print(int? id)
        {
            if (id == null)
            {
                return NotFound();
            }

            var prescription = await _context.Prescriptions
                .Include(p => p.Patient)
                .Include(p => p.Doctor)
                .Include(p => p.PrescriptionItems)
                    .ThenInclude(i => i.Medicine)
                .FirstOrDefaultAsync(m => m.Id == id);

            if (prescription == null)
            {
                return NotFound();
            }

            if (User.IsInRole("Patient"))
            {
                var userIdClaim = User.FindFirst("UserId")?.Value;
                var isOwnerOrGuardian = false;
                if (int.TryParse(userIdClaim, out int userId))
                {
                    var callerPatientId = await _context.Patients
                        .AsNoTracking()
                        .Where(p => p.UserId == userId)
                        .Select(p => (int?)p.Id)
                        .FirstOrDefaultAsync();

                    if (callerPatientId.HasValue)
                    {
                        isOwnerOrGuardian = prescription.PatientId == callerPatientId.Value
                            || await _context.Patients.AsNoTracking()
                                .AnyAsync(p => p.Id == prescription.PatientId && p.GuardianPatientId == callerPatientId.Value);
                    }
                }
                if (!isOwnerOrGuardian)
                {
                    return Forbid();
                }
            }

            return View(prescription);
        }

        // GET: Prescriptions/Create
        [Authorize(Roles = "Doctor")]
        public IActionResult Create(int? patientId)
        {
            var userIdClaim = User.Claims.FirstOrDefault(c => c.Type == "UserId")?.Value;
            if (userIdClaim != null)
            {
                int currentDoctorId = int.Parse(userIdClaim);
                var doctor = _context.Users.Find(currentDoctorId);
                if (doctor != null)
                {
                    ViewBag.PreselectedDoctorId = doctor.Id;
                    ViewBag.PreselectedDoctorName = doctor.FullName;
                }
            }
            
            // Every medicine is searchable here, including zero-stock ones - the search UI
            // already renders a red "Stock: 0" badge for those (see appendMedicineItem in
            // Create.cshtml). Hiding them entirely would make PrescriptionSafetyChecker's
            // stock/substitution warning unreachable: a doctor can never be warned about
            // prescribing something they were never allowed to select in the first place.
            var medicines = _context.Medicines
                .AsNoTracking()
                .Select(m => new {
                    m.Id,
                    DisplayName = m.Name + " (৳" + m.UnitPrice.ToString("0.00") + ")",
                    m.UnitPrice,
                    m.GenericName
                }).ToList();

            ViewBag.MedicinesList = medicines;

            if (patientId.HasValue)
            {
                var patient = _context.Patients.Find(patientId.Value);
                if (patient != null)
                {
                    ViewBag.PreselectedPatientId = patient.Id;
                    ViewBag.PreselectedPatientUhid = patient.Uhid;
                    ViewBag.PreselectedPatientName = patient.FullName;
                }
            }

            return View();
        }

        // POST: Prescriptions/CheckSafety - called via fetch() before the real submit, so
        // the doctor sees duplicate-therapy/allergy/stock/pediatric-dose warnings and can
        // acknowledge or go back and edit, without losing the in-progress form. This is a
        // convenience for the doctor, not the enforcement boundary - Create (below) re-runs
        // the same check server-side against whatever was actually submitted, because a
        // client-side-only check can be bypassed or simply skipped.
        public class SafetyCheckItemDto
        {
            public int MedicineId { get; set; }
            public int Quantity { get; set; }
            public string DoseUnit { get; set; } = "Tablet";
        }

        // Bound from a regular form-encoded POST (not [FromBody] JSON) so the standard
        // antiforgery field validation applies the same way it does everywhere else in
        // this app - see wwwroot/js/ai-stream.js for the same convention. The item list
        // travels as one JSON-encoded form field rather than indexed form keys, since it's
        // only ever read here, never model-bound as a page's real submission.
        private static readonly JsonSerializerOptions CamelCaseJsonOptions = new() { PropertyNameCaseInsensitive = true };

        [HttpPost]
        [ValidateAntiForgeryToken]
        [Authorize(Roles = "Doctor")]
        public async Task<IActionResult> CheckSafety(int patientId, string? itemsJson)
        {
            List<SafetyCheckItemDto>? dtos;
            try
            {
                // The browser sends camelCase (medicineId, quantity, doseUnit); Deserialize
                // is case-sensitive by default and would otherwise silently bind every
                // property to its default value instead of throwing - PropertyNameCaseInsensitive
                // is required here, not optional polish.
                dtos = string.IsNullOrWhiteSpace(itemsJson)
                    ? null
                    : JsonSerializer.Deserialize<List<SafetyCheckItemDto>>(itemsJson, CamelCaseJsonOptions);
            }
            catch (JsonException)
            {
                dtos = null;
            }

            if (patientId == 0 || dtos == null || dtos.Count == 0)
            {
                return Json(new { warnings = Array.Empty<object>() });
            }

            var items = dtos
                .Select(i => new SafetyCheckItem(i.MedicineId, i.Quantity, ParseDoseUnit(i.DoseUnit)))
                .ToList();
            var warnings = await ComputeSafetyWarningsAsync(patientId, items);

            return Json(new
            {
                warnings = warnings.Select(w => new { category = w.Category, severity = w.Severity.ToString(), message = w.Message })
            });
        }

        private static DoseUnit ParseDoseUnit(string value) => Enum.TryParse<DoseUnit>(value, out var unit) ? unit : DoseUnit.Tablet;

        private async Task<List<ActiveMedicationInfo>> GetActiveMedicationsAsync(int patientId)
        {
            var now = DateTime.UtcNow;

            // Include both Dispensed and PendingPharmacy prescriptions so back-to-back drafts
            // written before pharmacy fulfillment still trigger duplicate-therapy & DDI checks.
            var activePrescriptions = await _context.Prescriptions
                .AsNoTracking()
                .Where(p => p.PatientId == patientId
                         && (p.Status == PrescriptionStatus.Dispensed || p.Status == PrescriptionStatus.PendingPharmacy))
                .Include(p => p.PrescriptionItems)
                    .ThenInclude(pi => pi.Medicine)
                .OrderByDescending(p => p.DispensedAt ?? p.CreatedAt)
                .Take(20)
                .ToListAsync();

            var activeMeds = new List<ActiveMedicationInfo>();

            foreach (var p in activePrescriptions)
            {
                var startDate = p.DispensedAt ?? p.CreatedAt;
                foreach (var item in p.PrescriptionItems)
                {
                    if (item.Medicine == null) continue;

                    var duration = item.DurationDays ?? 30;
                    var endDate = startDate.AddDays(duration);

                    if (endDate >= now)
                    {
                        activeMeds.Add(new ActiveMedicationInfo(
                            item.MedicineId,
                            item.Medicine.Name,
                            item.Medicine.GenericName,
                            startDate,
                            item.DurationDays,
                            p.Id
                        ));
                    }
                }
            }

            return activeMeds;
        }

        private async Task<List<SafetyWarning>> ComputeSafetyWarningsAsync(int patientId, List<SafetyCheckItem> items)
        {
            var patient = await _context.Patients.FindAsync(patientId);
            if (patient == null || items.Count == 0)
            {
                return new List<SafetyWarning>();
            }

            var allergies = await _context.PatientAllergies
                .Where(a => a.PatientId == patientId)
                .Select(a => new SafetyCheckAllergy(a.Substance, a.AllergenGenericName, a.Severity))
                .ToListAsync();

            // Targeted query: fetch only requested medicines plus in-stock alternatives with the same generic
            var requestedIds = items.Select(i => i.MedicineId).Distinct().ToList();
            var requestedMedicines = await _context.Medicines
                .AsNoTracking()
                .Where(m => requestedIds.Contains(m.Id))
                .Select(m => new MedicineInfo(m.Id, m.Name, m.GenericName, m.Strength, m.StockQuantity))
                .ToListAsync();

            var generics = requestedMedicines
                .Where(m => !string.IsNullOrWhiteSpace(m.GenericName))
                .Select(m => m.GenericName)
                .Distinct()
                .ToList();

            var alternatives = generics.Count == 0
                ? new List<MedicineInfo>()
                : await _context.Medicines
                    .AsNoTracking()
                    .Where(m => !requestedIds.Contains(m.Id) && m.StockQuantity > 0 && generics.Contains(m.GenericName))
                    .Select(m => new MedicineInfo(m.Id, m.Name, m.GenericName, m.Strength, m.StockQuantity))
                    .ToListAsync();

            var allMedicines = requestedMedicines.Concat(alternatives).ToList();

            var activeMedications = await GetActiveMedicationsAsync(patientId);

            // Stock levels are pharmacist-only; doctors see purely clinical safety checks (allergies, DDI, duplicates, pediatric dosing).
            return PrescriptionSafetyChecker
                .Check(patient.IsPediatric, allergies, items, allMedicines, activeMedications)
                .Where(w => !string.Equals(w.Category, "Insufficient Stock", StringComparison.OrdinalIgnoreCase))
                .ToList();
        }

        // POST: Prescriptions/Create
        [HttpPost]
        [ValidateAntiForgeryToken]
        [Authorize(Roles = "Doctor")]
        public async Task<IActionResult> Create([Bind("PatientId,AppointmentId,Notes,ChiefComplaints,Diagnosis,SafetyOverrideReason")] Prescription prescription, List<PrescriptionItem> PrescriptionItems)
        {
            ModelState.Remove("Patient");
            ModelState.Remove("Doctor");
            ModelState.Remove("PrescriptionItems");

            // Always derive prescribing DoctorId from authenticated claim (prevents doctor impersonation)
            var authenticatedDoctorClaim = User.Claims.FirstOrDefault(c => c.Type == "UserId")?.Value;
            if (!int.TryParse(authenticatedDoctorClaim, out int authenticatedDoctorId) || authenticatedDoctorId <= 0)
            {
                return Forbid();
            }
            prescription.DoctorId = authenticatedDoctorId;

            if (!await _context.Patients.AnyAsync(p => p.Id == prescription.PatientId))
            {
                ModelState.AddModelError(nameof(prescription.PatientId), "Selected patient does not exist.");
            }

            // Auto-calculate quantities from structured dosing schedule + duration when applicable
            var medicineLookup = new Dictionary<int, Medicine>();
            if (PrescriptionItems != null && PrescriptionItems.Count > 0)
            {
                foreach (var item in PrescriptionItems)
                {
                    var dailyDose = Math.Max(0m, item.DoseMorning) + Math.Max(0m, item.DoseAfternoon) + Math.Max(0m, item.DoseEvening);
                    var hasSolidSchedule = (item.DoseUnit == DoseUnit.Tablet || item.DoseUnit == DoseUnit.Capsule)
                                        && dailyDose > 0m
                                        && item.DurationDays.HasValue
                                        && item.DurationDays.Value > 0;
                    if (hasSolidSchedule || item.Quantity <= 0)
                    {
                        item.Quantity = PrescriptionItem.CalculateQuantity(
                            item.DoseMorning, item.DoseAfternoon, item.DoseEvening, item.DurationDays, item.DoseUnit);
                    }
                }

                if (PrescriptionItems.Any(i => i.Quantity <= 0 || i.Quantity > 10000))
                {
                    ModelState.AddModelError("", "Each medicine quantity must be between 1 and 10,000.");
                }

                var duplicateIds = PrescriptionItems
                    .GroupBy(i => i.MedicineId)
                    .Where(g => g.Count() > 1)
                    .Select(g => g.Key)
                    .ToList();

                if (duplicateIds.Count > 0)
                {
                    ModelState.AddModelError("", "Duplicate medicine items detected. Each medicine may only be prescribed once per prescription.");
                }

                var requestedMedIds = PrescriptionItems.Select(i => i.MedicineId).Distinct().ToList();
                medicineLookup = await _context.Medicines
                    .Where(m => requestedMedIds.Contains(m.Id))
                    .ToDictionaryAsync(m => m.Id);

                if (medicineLookup.Count != requestedMedIds.Count)
                {
                    ModelState.AddModelError("", "One or more selected medicines do not exist in the formulary.");
                }
            }

            if (ModelState.IsValid && PrescriptionItems != null && PrescriptionItems.Count > 0)
            {
                // Re-run the safety check server-side against what was actually submitted -
                // never trust a client-computed warning list for the audit trail, and never
                // trust that the client-side check even ran.
                var safetyItems = PrescriptionItems.Select(i => new SafetyCheckItem(i.MedicineId, i.Quantity, i.DoseUnit)).ToList();
                var warnings = await ComputeSafetyWarningsAsync(prescription.PatientId, safetyItems);

                if (warnings.Count > 0 && string.IsNullOrWhiteSpace(prescription.SafetyOverrideReason))
                {
                    ModelState.AddModelError("", "Safety warnings were raised for this prescription. Review and acknowledge them before saving.");
                }
                else
                {
                    prescription.Status = PrescriptionStatus.PendingPharmacy;
                    prescription.CreatedAt = DateTime.UtcNow;
                    prescription.UpdatedAt = DateTime.UtcNow;
                    prescription.SafetyWarningsJson = warnings.Count > 0
                        ? JsonSerializer.Serialize(warnings.Select(w => new { w.Category, Severity = w.Severity.ToString(), w.Message }))
                        : null;
                    if (warnings.Count == 0)
                    {
                        prescription.SafetyOverrideReason = null;
                    }

                    foreach (var item in PrescriptionItems)
                    {
                        var medicine = medicineLookup[item.MedicineId];
                        item.UnitPrice = medicine.UnitPrice; // Lock in the price at time of prescribing
                        prescription.PrescriptionItems.Add(item);
                    }

                    _context.Add(prescription);
                    await _context.SaveChangesAsync();

                    TempData["SuccessMessage"] = warnings.Count > 0
                        ? $"Prescription created and sent to pharmacy ({warnings.Count} safety warning(s) reviewed and overridden)."
                        : "Prescription created and sent to pharmacy.";
                    TempData["CrossLinkController"] = "MedicalRecords";
                    TempData["CrossLinkLabel"] = "Add medical record for this visit";
                    TempData["CrossLinkPatientId"] = prescription.PatientId;
                    TempData["CrossLinkDoctorId"] = prescription.DoctorId;

                    if (prescription.AppointmentId.HasValue)
                    {
                        return RedirectToAction("Index", "DoctorDashboard");
                    }
                    return RedirectToAction(nameof(Index));
                }
            }

            if (PrescriptionItems == null || PrescriptionItems.Count == 0)
            {
                ModelState.AddModelError("", "You must add at least one medicine to the prescription.");
            }

            var userIdClaim = User.Claims.FirstOrDefault(c => c.Type == "UserId")?.Value;
            if (userIdClaim != null)
            {
                int currentDoctorId = int.Parse(userIdClaim);
                var doctor = _context.Users.Find(currentDoctorId);
                if (doctor != null)
                {
                    ViewBag.PreselectedDoctorId = doctor.Id;
                    ViewBag.PreselectedDoctorName = doctor.FullName;
                }
            }

            var medicines = _context.Medicines.AsNoTracking().Select(m => new { m.Id, DisplayName = m.Name + " (৳" + m.UnitPrice.ToString("0.00") + ")", m.UnitPrice, m.GenericName }).ToList();
            ViewBag.MedicinesList = medicines;

            return View(prescription);
        }

        // GET: Prescriptions/Details/5
        [Authorize(Roles = "Doctor,Pharmacist,Admin")]
        public async Task<IActionResult> Details(int? id)
        {
            if (id == null) return NotFound();

            var prescription = await _context.Prescriptions
                .Include(p => p.Patient)
                .Include(p => p.Doctor)
                .Include(p => p.DispensedBy)
                .Include(p => p.DiscontinuedBy)
                .Include(p => p.Appointment)
                .Include(p => p.PrescriptionItems)
                    .ThenInclude(pi => pi.Medicine)
                .FirstOrDefaultAsync(m => m.Id == id);

            if (prescription == null) return NotFound();

            ViewBag.HasActiveAdmission = await _context.Admissions
                .AsNoTracking()
                .AnyAsync(a => a.PatientId == prescription.PatientId && a.DischargeDate == null);

            ViewBag.LinkedBill = await _context.BillItems
                .AsNoTracking()
                .Include(bi => bi.Bill)
                    .ThenInclude(b => b!.PaymentTransactions)
                .Where(bi => bi.PrescriptionId == prescription.Id && bi.Bill != null)
                .Select(bi => bi.Bill)
                .OrderByDescending(b => b!.CreatedAt)
                .FirstOrDefaultAsync();

            ViewBag.PatientInstructionSuggestions = await _context.AiSuggestions
                .Include(s => s.ReviewedBy)
                .Where(s => s.SuggestionType == AiSuggestionType.PatientInstructions && s.TargetEntityId == prescription.Id)
                .OrderByDescending(s => s.CreatedAt)
                .ToListAsync();

            return View(prescription);
        }

        // GET: Prescriptions/PrintPatientInstructions/5 (AiSuggestion id, not PrescriptionId)
        // Printable only once a doctor has Accepted or Edited the draft - Pending/Rejected
        // sheets never reach a patient's hands. Inherits the class-level [Authorize] policy.
        public async Task<IActionResult> PrintPatientInstructions(int suggestionId)
        {
            var suggestion = await _context.AiSuggestions.FirstOrDefaultAsync(s => s.Id == suggestionId);
            if (suggestion == null || suggestion.SuggestionType != AiSuggestionType.PatientInstructions)
            {
                return NotFound();
            }

            if (suggestion.Verdict == AiSuggestionVerdict.Pending || suggestion.Verdict == AiSuggestionVerdict.Rejected)
            {
                TempData["ErrorMessage"] = "This instruction sheet must be reviewed and accepted before it can be printed.";
                return RedirectToAction(nameof(Details), new { id = suggestion.TargetEntityId });
            }

            var prescription = await _context.Prescriptions
                .Include(p => p.Patient)
                .Include(p => p.Doctor)
                .FirstOrDefaultAsync(p => p.Id == suggestion.TargetEntityId);

            if (prescription == null) return NotFound();

            if (User.IsInRole("Patient"))
            {
                var userIdClaim = User.FindFirst("UserId")?.Value;
                var isOwnerOrGuardian = false;
                if (int.TryParse(userIdClaim, out int userId))
                {
                    var callerPatientId = await _context.Patients
                        .AsNoTracking()
                        .Where(p => p.UserId == userId)
                        .Select(p => (int?)p.Id)
                        .FirstOrDefaultAsync();

                    if (callerPatientId.HasValue)
                    {
                        isOwnerOrGuardian = prescription.PatientId == callerPatientId.Value
                            || await _context.Patients.AsNoTracking()
                                .AnyAsync(p => p.Id == prescription.PatientId && p.GuardianPatientId == callerPatientId.Value);
                    }
                }
                if (!isOwnerOrGuardian)
                {
                    return Forbid();
                }
            }

            ViewBag.Suggestion = suggestion;
            return View(prescription);
        }

        public class DispenseItemInput
        {
            public int PrescriptionItemId { get; set; }
            public bool Selected { get; set; }
            public int Quantity { get; set; }
        }

        // POST: Prescriptions/Dispense/5
        [HttpPost]
        [ValidateAntiForgeryToken]
        [Authorize(Roles = "Pharmacist")]
        public async Task<IActionResult> Dispense(
            int id,
            List<DispenseItemInput>? items = null,
            string? billingMode = null,
            string? paymentMethod = null,
            string? paymentReference = null)
        {
            int? pharmacistUserId = null;
            var userIdClaim = User.Claims.FirstOrDefault(c => c.Type == "UserId")?.Value;
            if (int.TryParse(userIdClaim, out int uid))
            {
                pharmacistUserId = uid;
            }

            IReadOnlyDictionary<int, int>? customQuantities = null;
            if (items != null && items.Count > 0)
            {
                customQuantities = items
                    .GroupBy(i => i.PrescriptionItemId)
                    .ToDictionary(g => g.Key, g =>
                    {
                        var entry = g.Last();
                        return entry.Selected ? entry.Quantity : 0;
                    });
            }

            PharmacyCounterPayment? counterPayment = null;
            if (!string.IsNullOrWhiteSpace(billingMode))
            {
                if (string.Equals(billingMode, "ChargeAdmission", StringComparison.OrdinalIgnoreCase))
                {
                    var rxPatientId = await _context.Prescriptions
                        .AsNoTracking()
                        .Where(p => p.Id == id)
                        .Select(p => (int?)p.PatientId)
                        .FirstOrDefaultAsync();

                    if (!rxPatientId.HasValue)
                    {
                        return NotFound();
                    }

                    var hasActiveAdmission = await _context.Admissions
                        .AsNoTracking()
                        .AnyAsync(a => a.PatientId == rxPatientId.Value && a.DischargeDate == null);

                    if (!hasActiveAdmission)
                    {
                        TempData["ErrorMessage"] = "Cannot defer payment for an outpatient. Please collect payment at the pharmacy counter before dispensing.";
                        return RedirectToAction(nameof(Details), new { id });
                    }
                }
                else if (string.Equals(billingMode, "CounterPayment", StringComparison.OrdinalIgnoreCase))
                {
                    counterPayment = new PharmacyCounterPayment(
                        string.IsNullOrWhiteSpace(paymentMethod) ? "Cash" : paymentMethod,
                        paymentReference);
                }
                else
                {
                    TempData["ErrorMessage"] = "Invalid billing mode selected.";
                    return RedirectToAction(nameof(Details), new { id });
                }
            }

            var result = await _pharmacyService.DispenseAsync(id, pharmacistUserId, customQuantities, counterPayment);
            if (result.IsNotFound) return NotFound();

            if (result.Succeeded)
            {
                var prescribedItems = result.Value?.PrescriptionItems ?? new List<PrescriptionItem>();
                var isPartial = prescribedItems.Any(pi => pi.DispensedQuantity.HasValue && pi.DispensedQuantity.Value < pi.Quantity);
                var paymentSuffix = counterPayment != null
                    ? $" Counter payment ({counterPayment.PaymentMethod}) recorded and invoice marked Paid."
                    : string.Equals(billingMode, "ChargeAdmission", StringComparison.OrdinalIgnoreCase)
                        ? " Charge added to patient's active admission bill."
                        : string.Empty;

                if (isPartial)
                {
                    var dispensedUnits = prescribedItems.Sum(pi => pi.EffectiveDispensedQuantity);
                    var prescribedUnits = prescribedItems.Sum(pi => pi.Quantity);
                    TempData["SuccessMessage"] = $"Medicines dispensed (partial fulfillment: {dispensedUnits} of {prescribedUnits} prescribed units). Stock updated.{paymentSuffix}";
                }
                else
                {
                    TempData["SuccessMessage"] = string.IsNullOrEmpty(paymentSuffix)
                        ? "Medicines dispensed successfully. Stock has been updated."
                        : $"Medicines dispensed successfully. Stock updated.{paymentSuffix}";
                }
            }
            else
            {
                TempData["ErrorMessage"] = result.ErrorMessage ?? "An error occurred while dispensing medications.";
            }

            return RedirectToAction(nameof(Details), new { id });
        }

        // POST: Prescriptions/Cancel/5
        [HttpPost]
        [ValidateAntiForgeryToken]
        [Authorize(Roles = "Doctor,Admin")]
        public async Task<IActionResult> Cancel(int id, string? reason, string? returnUrl = null)
        {
            var result = await _pharmacyService.CancelAsync(id, User, reason);
            if (result.IsNotFound) return NotFound();
            if (result.IsForbidden) return Forbid();

            if (result.Succeeded)
            {
                TempData["SuccessMessage"] = "Prescription has been cancelled and will not be dispensed.";
            }
            else
            {
                TempData["ErrorMessage"] = result.ErrorMessage ?? "Unable to cancel prescription.";
            }

            if (!string.IsNullOrWhiteSpace(returnUrl) && Url != null && Url.IsLocalUrl(returnUrl))
            {
                return LocalRedirect(returnUrl);
            }
            return RedirectToAction(nameof(Details), new { id });
        }

        // POST: Prescriptions/Discontinue/5
        [HttpPost]
        [ValidateAntiForgeryToken]
        [Authorize(Roles = "Doctor,Admin")]
        public async Task<IActionResult> Discontinue(int id, string? reason, string? returnUrl = null)
        {
            // Active regimens shown in the Clinical Cockpit can include PendingPharmacy drafts as well
            // as Dispensed prescriptions. Cancel pending drafts cleanly, or discontinue dispensed therapy.
            var currentStatus = await _context.Prescriptions
                .AsNoTracking()
                .Where(p => p.Id == id)
                .Select(p => (PrescriptionStatus?)p.Status)
                .FirstOrDefaultAsync();

            if (!currentStatus.HasValue) return NotFound();

            var result = currentStatus.Value == PrescriptionStatus.PendingPharmacy
                ? await _pharmacyService.CancelAsync(id, User, reason)
                : await _pharmacyService.DiscontinueAsync(id, User, reason);

            if (result.IsNotFound) return NotFound();
            if (result.IsForbidden) return Forbid();

            var isAjax = string.Equals(Request?.Headers["X-Requested-With"], "XMLHttpRequest", StringComparison.OrdinalIgnoreCase);

            if (result.Succeeded)
            {
                var successMsg = currentStatus.Value == PrescriptionStatus.PendingPharmacy
                    ? "Pending prescription cancelled and removed from active regimens."
                    : "Medication therapy discontinued. It will no longer trigger duplicate active therapy warnings.";

                if (isAjax)
                {
                    return Json(new
                    {
                        ok = true,
                        prescriptionId = id,
                        message = successMsg,
                        status = result.Value?.Status.ToString()
                    });
                }

                TempData["SuccessMessage"] = successMsg;
            }
            else
            {
                var errorMsg = result.ErrorMessage ?? "Unable to discontinue prescription.";
                if (isAjax)
                {
                    return BadRequest(new { ok = false, error = errorMsg });
                }
                TempData["ErrorMessage"] = errorMsg;
            }

            if (!string.IsNullOrWhiteSpace(returnUrl) && Url != null && Url.IsLocalUrl(returnUrl))
            {
                return LocalRedirect(returnUrl);
            }
            return RedirectToAction(nameof(Details), new { id });
        }
    }
}
