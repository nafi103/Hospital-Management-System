using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using HospitalManagementSystem.Models;
using HospitalManagementSystem.Services;
using Microsoft.AspNetCore.Authorization;
using System.Security.Claims;

namespace HospitalManagementSystem.Controllers
{
    [Authorize(Roles = "Assistant,Admin,Doctor,Receptionist")]
    public class PatientsController : Controller
    {
        private readonly ApplicationDbContext _context;
        private readonly IClinicalAccessService _accessService;
        private readonly IMemoryCache? _cache;

        public PatientsController(
            ApplicationDbContext context,
            IClinicalAccessService accessService,
            IMemoryCache? cache = null)
        {
            _context = context;
            _accessService = accessService;
            _cache = cache;
        }

        // GET: Patients
        [Authorize(Roles = "Admin,Receptionist,Doctor")]
        public async Task<IActionResult> Index(string searchString, int page = 1, int pageSize = 50)
        {
            page = Math.Max(1, page);
            pageSize = Math.Clamp(pageSize, 10, 200);

            var patients = _accessService.ScopePatientsForUser(_context.Patients.AsNoTracking(), User);

            if (!String.IsNullOrEmpty(searchString))
            {
                var lowerSearch = searchString.ToLower();
                patients = patients.Where(s => (s.FullName != null && s.FullName.ToLower().Contains(lowerSearch))
                                       || s.Uhid.ToLower().Contains(lowerSearch)
                                       || (s.ContactInfo != null && s.ContactInfo.Contains(lowerSearch)));
            }

            var totalCount = await patients.CountAsync();
            var items = await patients
                .OrderByDescending(p => p.CreatedAt)
                .Skip((page - 1) * pageSize)
                .Take(pageSize)
                .ToListAsync();

            ViewBag.CurrentPage = page;
            ViewBag.PageSize = pageSize;
            ViewBag.TotalCount = totalCount;
            ViewBag.TotalPages = (int)Math.Ceiling(totalCount / (double)pageSize);

            return View(items);
        }

        // GET: Patients/Search
        [HttpGet]
        public async Task<IActionResult> Search(string q)
        {
            var query = _accessService.ScopePatientsForUser(_context.Patients.AsQueryable(), User);

            if (!string.IsNullOrEmpty(q))
            {
                var qLower = q.ToLower();
                query = query.Where(p => 
                    p.Uhid.ToLower().Contains(qLower) || 
                    (p.FullName != null && p.FullName.ToLower().Contains(qLower)) || 
                    (p.ContactInfo != null && p.ContactInfo.Contains(qLower)) ||
                    (p.IsChild && p.EmergencyContactName != null && p.EmergencyContactName.ToLower().Contains(qLower)));
            }

            var results = await query
                .OrderByDescending(p => p.CreatedAt)
                .Take(20) // Limit results for performance
                .Select(p => new {
                    id = p.Id,
                    text = p.Uhid + " - " + (string.IsNullOrEmpty(p.FullName) ? "Baby of " + p.EmergencyContactName : p.FullName)
                })
                .ToListAsync();

            return Json(new { results });
        }

        // GET: Patients/Details/5
        public async Task<IActionResult> Details(int? id)
        {
            if (id == null)
            {
                return NotFound();
            }

            var patient = await _context.Patients
                .Include(p => p.RegisteredBy)
                .Include(p => p.Allergies)
                .FirstOrDefaultAsync(m => m.Id == id);
            
            if (patient == null)
            {
                return NotFound();
            }

            // Verify clinical care relationship if the caller is a Doctor or Assistant
            if ((User.IsInRole("Doctor") || User.IsInRole("Assistant"))
                && !await _accessService.CanAccessPatientAsync(User, id.Value))
            {
                return Forbid();
            }

            ViewBag.KnownAllergens = await _context.Medicines
                .Select(m => m.GenericName)
                .Distinct()
                .OrderBy(g => g)
                .ToListAsync();

            ViewBag.AiSuggestions = await _context.AiSuggestions
                .Include(s => s.ReviewedBy)
                .Where(s => s.PatientId == id)
                .OrderByDescending(s => s.CreatedAt)
                .Take(5)
                .ToListAsync();

            ViewBag.HasMedicalRecords = await _context.MedicalRecords.AnyAsync(r => r.PatientId == id);

            return View(patient);
        }

        // GET: Patients/Create
        [Authorize(Roles = "Assistant,Admin,Receptionist")]
        public IActionResult Create()
        {
            return View();
        }

        // POST: Patients/Create
        [HttpPost]
        [ValidateAntiForgeryToken]
        [Authorize(Roles = "Assistant,Admin,Receptionist")]
        public async Task<IActionResult> Create(
            [Bind("IsChild,FullName,ContactInfo,DateOfBirth,Gender,BloodGroup,EmergencyContactName,EmergencyContactPhone")] Patient patient,
            string? guardianUhid = null,
            string? guardianRelationship = null,
            bool issuePortalLogin = false)
        {
            // Remove properties that are auto-generated from ModelState validation
            ModelState.Remove("Uhid");
            ModelState.Remove("Admissions");
            
            // Allow BloodGroup to be empty/null if user doesn't provide them
            if (string.IsNullOrEmpty(patient.BloodGroup)) ModelState.Remove("BloodGroup");
            
            if (patient.IsChild)
            {
                if (!string.IsNullOrWhiteSpace(guardianUhid))
                {
                    var trimmedUhid = guardianUhid.Trim();
                    var guardian = await _context.Patients.FirstOrDefaultAsync(p => p.Uhid == trimmedUhid);
                    if (guardian == null)
                    {
                        ModelState.AddModelError("GuardianUhid", $"Guardian patient with UHID '{trimmedUhid}' was not found.");
                    }
                    else
                    {
                        patient.GuardianPatientId = guardian.Id;
                        patient.GuardianRelationship = !string.IsNullOrWhiteSpace(guardianRelationship) ? guardianRelationship.Trim() : "Guardian";

                        // UX convenience: Auto-fill emergency contact details from guardian if blank
                        if (string.IsNullOrWhiteSpace(patient.EmergencyContactName))
                        {
                            patient.EmergencyContactName = guardian.FullName;
                            ModelState.Remove("EmergencyContactName");
                        }
                        if (string.IsNullOrWhiteSpace(patient.EmergencyContactPhone))
                        {
                            patient.EmergencyContactPhone = guardian.ContactInfo ?? guardian.EmergencyContactPhone;
                            if (!string.IsNullOrWhiteSpace(patient.EmergencyContactPhone))
                            {
                                ModelState.Remove("EmergencyContactPhone");
                            }
                        }
                    }
                }

                if (string.IsNullOrWhiteSpace(patient.EmergencyContactName)) ModelState.AddModelError("EmergencyContactName", "Guardian Name is required for minors.");
                if (string.IsNullOrWhiteSpace(patient.EmergencyContactPhone)) ModelState.AddModelError("EmergencyContactPhone", "Guardian Phone is required for minors.");
                
                // Name and personal contact info are optional for a child
                if (string.IsNullOrWhiteSpace(patient.FullName)) ModelState.Remove("FullName");
                if (string.IsNullOrWhiteSpace(patient.ContactInfo)) ModelState.Remove("ContactInfo"); 
            }
            else
            {
                if (string.IsNullOrWhiteSpace(patient.FullName)) ModelState.AddModelError("FullName", "Patient Name is required for adults.");
                if (string.IsNullOrWhiteSpace(patient.EmergencyContactName)) ModelState.AddModelError("EmergencyContactName", "Emergency Contact Name is required.");
                if (string.IsNullOrWhiteSpace(patient.EmergencyContactPhone)) ModelState.AddModelError("EmergencyContactPhone", "Emergency Contact Phone is required.");
                if (string.IsNullOrWhiteSpace(patient.ContactInfo)) ModelState.AddModelError("ContactInfo", "Phone Number is required for adults.");
            }

            if (ModelState.IsValid)
            {
                var userIdClaim = User.FindFirst("UserId")?.Value;
                if (int.TryParse(userIdClaim, out int userId))
                {
                    patient.RegisteredById = userId;
                }

                // Auto-generate UHID: PT-YYYYMM-XXXX with concurrency protection and collision retry
                string prefix = $"PT-{DateTime.UtcNow:yyyyMM}-";
                int retryCount = 0;
                bool saved = false;
                var successMessage = string.Empty;

                while (!saved && retryCount < 5)
                {
                    await using var transaction = await _context.Database.BeginTransactionAsync();
                    try
                    {
                        if (_context.Database.IsRelational())
                        {
                            try
                            {
                                // Advisory transaction lock serializes UHID assignment across concurrent registrations
                                await _context.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock(882024);");
                            }
                            catch
                            {
                                // Non-Postgres relational provider fallback
                            }
                        }

                        var lastPatientUhid = await _context.Patients
                            .Where(p => p.Uhid.StartsWith(prefix))
                            .OrderByDescending(p => p.Uhid)
                            .Select(p => p.Uhid)
                            .FirstOrDefaultAsync();

                        int nextNumber = 1;
                        if (lastPatientUhid != null && lastPatientUhid.Length > prefix.Length)
                        {
                            if (int.TryParse(lastPatientUhid.Substring(prefix.Length), out int lastNumber))
                            {
                                nextNumber = lastNumber + 1 + retryCount;
                            }
                        }

                        patient.Uhid = $"{prefix}{nextNumber:D4}";
                        patient.CreatedAt = DateTime.UtcNow;
                        patient.UpdatedAt = DateTime.UtcNow;

                        // PostgreSQL requires all DateTimes to be UTC
                        patient.DateOfBirth = DateTime.SpecifyKind(patient.DateOfBirth, DateTimeKind.Utc);

                        _context.Add(patient);
                        await _context.SaveChangesAsync();

                        successMessage = $"Patient {patient.FullName} registered successfully! UHID: {patient.Uhid}";

                        // A child has no identity of their own to log in as - the checkbox only
                        // applies to adult patients, silently ignored otherwise.
                        if (issuePortalLogin && !patient.IsChild)
                        {
                            var tempPassword = await IssuePortalLoginAsync(patient);
                            successMessage += $" Portal login issued - username: {patient.Uhid}, temporary password: {tempPassword} (shown once - share it with the patient now).";
                        }

                        await transaction.CommitAsync();
                        saved = true;
                    }
                    catch (DbUpdateException)
                    {
                        await transaction.RollbackAsync();
                        _context.Entry(patient).State = EntityState.Detached;
                        retryCount++;
                        if (retryCount >= 5)
                        {
                            throw;
                        }
                        await Task.Delay(50 * retryCount);
                    }
                    catch
                    {
                        await transaction.RollbackAsync();
                        throw;
                    }
                }

                TempData["SuccessMessage"] = successMessage;

                return RedirectAfterPatientSave();
            }

            ViewBag.GuardianUhid = guardianUhid;
            ViewBag.GuardianRelationship = guardianRelationship;
            return View(patient);
        }
        // GET: Patients/Edit/5
        [Authorize(Roles = "Assistant,Admin,Receptionist")]
        public async Task<IActionResult> Edit(int? id)
        {
            if (id == null) return NotFound();

            if (User.IsInRole("Assistant") && !await _accessService.CanAccessPatientAsync(User, id.Value))
            {
                return Forbid();
            }

            var patient = await _context.Patients
                .Include(p => p.GuardianPatient)
                .FirstOrDefaultAsync(p => p.Id == id);
            if (patient == null) return NotFound();
            
            ViewBag.GuardianUhid = patient.GuardianPatient?.Uhid;
            ViewBag.GuardianRelationship = patient.GuardianRelationship;
            return View(patient);
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        [Authorize(Roles = "Assistant,Admin,Receptionist")]
        public async Task<IActionResult> Edit(
            int id,
            [Bind("Id,IsChild,FullName,ContactInfo,DateOfBirth,Gender,BloodGroup,EmergencyContactName,EmergencyContactPhone")] Patient patient,
            string? guardianUhid = null,
            string? guardianRelationship = null)
        {
            if (id != patient.Id) return NotFound();

            if (User.IsInRole("Assistant") && !await _accessService.CanAccessPatientAsync(User, id))
            {
                return Forbid();
            }

            var trackedPatient = await _context.Patients.FirstOrDefaultAsync(p => p.Id == id);
            if (trackedPatient == null) return NotFound();

            // Preserve immutable identity/audit/legacy fields (never bound from form input)
            patient.Uhid = trackedPatient.Uhid;
            patient.CreatedAt = trackedPatient.CreatedAt;
            patient.UserId = trackedPatient.UserId;
            patient.RegisteredById = trackedPatient.RegisteredById;

            ModelState.Remove("Admissions");
            ModelState.Remove("Uhid");
            if (string.IsNullOrEmpty(patient.BloodGroup)) ModelState.Remove("BloodGroup");

            if (patient.IsChild)
            {
                if (!string.IsNullOrWhiteSpace(guardianUhid))
                {
                    var trimmedUhid = guardianUhid.Trim();
                    var guardian = await _context.Patients.FirstOrDefaultAsync(p => p.Uhid == trimmedUhid);
                    if (guardian == null)
                    {
                        ModelState.AddModelError("GuardianUhid", $"Guardian patient with UHID '{trimmedUhid}' was not found.");
                    }
                    else if (guardian.Id == id)
                    {
                        ModelState.AddModelError("GuardianUhid", "A patient cannot be their own guardian.");
                    }
                    else
                    {
                        patient.GuardianPatientId = guardian.Id;
                        patient.GuardianRelationship = !string.IsNullOrWhiteSpace(guardianRelationship) ? guardianRelationship.Trim() : "Guardian";
                    }
                }
                else
                {
                    patient.GuardianPatientId = null;
                    patient.GuardianRelationship = null;
                }

                if (string.IsNullOrWhiteSpace(patient.EmergencyContactName)) ModelState.AddModelError("EmergencyContactName", "Guardian Name is required for minors.");
                if (string.IsNullOrWhiteSpace(patient.EmergencyContactPhone)) ModelState.AddModelError("EmergencyContactPhone", "Guardian Phone is required for minors.");
                
                // Name and personal contact info are optional for a child
                if (string.IsNullOrWhiteSpace(patient.FullName)) ModelState.Remove("FullName");
                if (string.IsNullOrWhiteSpace(patient.ContactInfo)) ModelState.Remove("ContactInfo"); 
            }
            else
            {
                patient.GuardianPatientId = null;
                patient.GuardianRelationship = null;

                if (string.IsNullOrWhiteSpace(patient.FullName)) ModelState.AddModelError("FullName", "Patient Name is required for adults.");
                if (string.IsNullOrWhiteSpace(patient.EmergencyContactName)) ModelState.AddModelError("EmergencyContactName", "Emergency Contact Name is required.");
                if (string.IsNullOrWhiteSpace(patient.EmergencyContactPhone)) ModelState.AddModelError("EmergencyContactPhone", "Emergency Contact Phone is required.");
                if (string.IsNullOrWhiteSpace(patient.ContactInfo)) ModelState.AddModelError("ContactInfo", "Phone Number is required for adults.");
            }

            if (ModelState.IsValid)
            {
                try
                {
                    trackedPatient.IsChild = patient.IsChild;
                    trackedPatient.FullName = patient.FullName;
                    trackedPatient.ContactInfo = patient.ContactInfo;
                    trackedPatient.DateOfBirth = DateTime.SpecifyKind(patient.DateOfBirth, DateTimeKind.Utc);
                    trackedPatient.Gender = patient.Gender;
                    trackedPatient.BloodGroup = patient.BloodGroup;
                    trackedPatient.EmergencyContactName = patient.EmergencyContactName;
                    trackedPatient.EmergencyContactPhone = patient.EmergencyContactPhone;
                    trackedPatient.GuardianPatientId = patient.GuardianPatientId;
                    trackedPatient.GuardianRelationship = patient.GuardianRelationship;
                    trackedPatient.UpdatedAt = DateTime.UtcNow;

                    await _context.SaveChangesAsync();
                    TempData["SuccessMessage"] = $"Patient {trackedPatient.FullName} updated successfully!";
                }
                catch (DbUpdateConcurrencyException)
                {
                    if (!PatientExists(patient.Id)) return NotFound();
                    else throw;
                }
                return RedirectAfterPatientSave();
            }

            ViewBag.GuardianUhid = guardianUhid;
            ViewBag.GuardianRelationship = guardianRelationship;
            return View(patient);
        }

        // POST: Patients/IssueLogin/5 - lets a receptionist grant a portal login to a
        // patient who was registered before this feature existed (or who opted out at
        // registration time).
        [HttpPost]
        [ValidateAntiForgeryToken]
        [Authorize(Roles = "Admin,Receptionist")]
        public async Task<IActionResult> IssueLogin(int id)
        {
            var patient = await _context.Patients.FindAsync(id);
            if (patient == null) return NotFound();

            if (patient.IsChild)
            {
                TempData["ErrorMessage"] = "A child patient has no identity of their own to issue a portal login for.";
                return RedirectToAction(nameof(Details), new { id });
            }
            if (patient.UserId.HasValue)
            {
                TempData["ErrorMessage"] = "This patient already has a portal login.";
                return RedirectToAction(nameof(Details), new { id });
            }

            var tempPassword = await IssuePortalLoginAsync(patient);
            TempData["SuccessMessage"] = $"Portal login issued - username: {patient.Uhid}, temporary password: {tempPassword} (shown once - share it with the patient now).";
            return RedirectToAction(nameof(Details), new { id });
        }

        // POST: Patients/ResetPortalPassword/5
        [HttpPost]
        [ValidateAntiForgeryToken]
        [Authorize(Roles = "Admin,Receptionist")]
        public async Task<IActionResult> ResetPortalPassword(int id)
        {
            var patient = await _context.Patients.FindAsync(id);
            if (patient == null) return NotFound();

            if (patient.IsChild || !patient.UserId.HasValue)
            {
                TempData["ErrorMessage"] = "This patient does not have an active portal login to reset.";
                return RedirectToAction(nameof(Details), new { id });
            }

            var portalUser = await _context.Users.FirstOrDefaultAsync(u => u.Id == patient.UserId.Value);
            if (portalUser == null)
            {
                TempData["ErrorMessage"] = "Linked portal user account was not found.";
                return RedirectToAction(nameof(Details), new { id });
            }

            var tempPassword = GenerateTempPassword();
            portalUser.PasswordHash = BCrypt.Net.BCrypt.HashPassword(tempPassword);
            portalUser.MustChangePassword = true;
            portalUser.FailedLoginCount = 0;
            portalUser.LockoutEndUtc = null;
            portalUser.SecurityStamp = Guid.NewGuid().ToString("N");
            portalUser.UpdatedAt = DateTime.UtcNow;

            await _context.SaveChangesAsync();
            _cache?.Remove($"user-stamp-{portalUser.Id}");

            TempData["SuccessMessage"] = $"Portal password reset - username: {patient.Uhid}, new temporary password: {tempPassword} (shown once - patient must change it on next sign-in).";
            return RedirectToAction(nameof(Details), new { id });
        }

        // GET: Patients/Archived
        [Authorize(Roles = "Admin")]
        public async Task<IActionResult> Archived()
        {
            var archivedPatients = await _context.Patients
                .IgnoreQueryFilters()
                .AsNoTracking()
                .Where(p => p.IsArchived)
                .OrderByDescending(p => p.ArchivedAt ?? p.UpdatedAt)
                .ToListAsync();

            return View(archivedPatients);
        }

        // POST: Patients/Restore/5
        [HttpPost]
        [ValidateAntiForgeryToken]
        [Authorize(Roles = "Admin")]
        public async Task<IActionResult> Restore(int id)
        {
            var patient = await _context.Patients
                .IgnoreQueryFilters()
                .FirstOrDefaultAsync(p => p.Id == id);

            if (patient == null) return NotFound();

            if (!patient.IsArchived)
            {
                TempData["ErrorMessage"] = "This patient record is already active.";
                return RedirectToAction(nameof(Archived));
            }

            var now = DateTime.UtcNow;
            patient.IsArchived = false;
            patient.ArchivedAt = null;
            patient.UpdatedAt = now;

            if (patient.UserId.HasValue)
            {
                var portalUser = await _context.Users
                    .IgnoreQueryFilters()
                    .FirstOrDefaultAsync(u => u.Id == patient.UserId.Value);
                if (portalUser != null && portalUser.IsArchived)
                {
                    portalUser.IsArchived = false;
                    portalUser.ArchivedAt = null;
                    portalUser.SecurityStamp = Guid.NewGuid().ToString("N");
                    portalUser.UpdatedAt = now;
                    _cache?.Remove($"user-stamp-{portalUser.Id}");
                }
            }

            await _context.SaveChangesAsync();
            TempData["SuccessMessage"] = $"Patient {patient.FullName ?? patient.Uhid} ({patient.Uhid}) has been restored to active records.";
            return RedirectToAction(nameof(Archived));
        }

        // POST: Patients/Delete/5
        [HttpPost, ActionName("Delete")]
        [ValidateAntiForgeryToken]
        [Authorize(Roles = "Admin")]
        public async Task<IActionResult> DeleteConfirmed(int id)
        {
            var patient = await _context.Patients.FindAsync(id);
            if (patient != null)
            {
                var hasDependents = await _context.Patients.AnyAsync(p => p.GuardianPatientId == id);
                var hasClinicalOrBilling = await _context.Admissions.AnyAsync(a => a.PatientId == id)
                    || await _context.Bills.AnyAsync(b => b.PatientId == id)
                    || await _context.MedicalRecords.AnyAsync(r => r.PatientId == id)
                    || await _context.Prescriptions.AnyAsync(p => p.PatientId == id);

                if (hasDependents || hasClinicalOrBilling)
                {
                    TempData["ErrorMessage"] = "Cannot delete this patient because linked dependents, admissions, bills, or clinical records exist.";
                    return RedirectToAction(nameof(Details), new { id });
                }

                try
                {
                    _context.Patients.Remove(patient);
                    await _context.SaveChangesAsync();
                    TempData["SuccessMessage"] = $"Patient {patient.FullName} deleted successfully!";
                }
                catch (DbUpdateException)
                {
                    TempData["ErrorMessage"] = "Cannot delete this patient because existing hospital records depend on it.";
                    return RedirectToAction(nameof(Details), new { id });
                }
            }
            return RedirectToAction(nameof(Index));
        }

        private bool PatientExists(int id)
        {
            return _context.Patients.Any(e => e.Id == id);
        }

        // An Assistant can't reach Patients/Index (Admin/Receptionist only), so sending
        // them there after a save 403s. Route them back to their own queue instead;
        // everyone else who can reach this controller can also reach Index.
        private IActionResult RedirectAfterPatientSave()
        {
            if (User.IsInRole("Assistant"))
            {
                return RedirectToAction("Index", "Appointments");
            }
            return RedirectToAction(nameof(Index));
        }

        // Creates the patient's portal login: username is their UHID (unique, already
        // hospital-issued, easy for them to remember), a random temporary password shown
        // exactly once by the caller, and the Patient role. Persists patient.UserId so the
        // link survives past this request.
        private async Task<string> IssuePortalLoginAsync(Patient patient)
        {
            var patientRoleId = await _context.Roles
                .Where(r => r.RoleName == "Patient")
                .Select(r => r.Id)
                .FirstAsync();

            var tempPassword = GenerateTempPassword();
            var now = DateTime.UtcNow;
            var portalUser = new User
            {
                RoleId = patientRoleId,
                Username = patient.Uhid,
                PasswordHash = BCrypt.Net.BCrypt.HashPassword(tempPassword),
                FullName = patient.FullName ?? patient.Uhid,
                Category = "Patient",
                MustChangePassword = true,
                SecurityStamp = Guid.NewGuid().ToString("N"),
                CreatedAt = now,
                UpdatedAt = now
            };
            _context.Users.Add(portalUser);
            await _context.SaveChangesAsync();

            patient.UserId = portalUser.Id;
            await _context.SaveChangesAsync();

            return tempPassword;
        }

        private static string GenerateTempPassword()
        {
            const string chars = "ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz23456789";
            return System.Security.Cryptography.RandomNumberGenerator.GetString(chars, 12);
        }
    }
}
