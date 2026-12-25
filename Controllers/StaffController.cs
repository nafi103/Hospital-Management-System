using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Rendering;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using HospitalManagementSystem.Models;
using HospitalManagementSystem.Services;

namespace HospitalManagementSystem.Controllers
{
    [Authorize(Roles = "Admin")]
    public class StaffController : Controller
    {
        private readonly ApplicationDbContext _context;
        private readonly IMemoryCache? _cache;

        public StaffController(ApplicationDbContext context, IMemoryCache? cache = null)
        {
            _context = context;
            _cache = cache;
        }

        // GET: Staff
        public async Task<IActionResult> Index()
        {
            var staff = await _context.Users
                .AsNoTracking()
                .Include(u => u.Role)
                .Include(u => u.AssignedDoctor)
                .Where(u => u.Role.RoleName != "Patient")
                .OrderBy(u => u.Role.RoleName)
                .ThenBy(u => u.FullName)
                .ToListAsync();
            return View(staff);
        }

        // GET: Staff/Create
        public async Task<IActionResult> Create()
        {
            await PopulateStaffDropDownsAsync();
            return View();
        }

        // POST: Staff/Create
        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> Create([Bind("RoleId,Username,Password,FullName,Category,ConsultationFee,AssignedDoctorId")] User user)
        {
            ModelState.Remove("Role");
            ModelState.Remove("AssignedDoctor");
            if (string.IsNullOrEmpty(user.Category))
            {
                user.Category = "";
                ModelState.Remove("Category");
            }

            var usernameTrimmed = user.Username?.Trim() ?? string.Empty;
            user.Username = usernameTrimmed;
            if (string.IsNullOrWhiteSpace(usernameTrimmed))
            {
                ModelState.AddModelError("Username", "Username is required.");
            }
            else if (await _context.Users.AnyAsync(u => u.Username.ToLower() == usernameTrimmed.ToLower()))
            {
                ModelState.AddModelError("Username", "Username is already in use by another staff member.");
            }

            var role = await _context.Roles.FindAsync(user.RoleId);
            if (role == null || role.RoleName == "Patient")
            {
                ModelState.AddModelError("RoleId", "Please select a valid staff role.");
            }
            else if (role.RoleName != "Assistant")
            {
                user.AssignedDoctorId = null;
            }
            else if (user.AssignedDoctorId.HasValue)
            {
                var validDoctor = await _context.Users
                    .Include(u => u.Role)
                    .AnyAsync(u => u.Id == user.AssignedDoctorId.Value && u.Role.RoleName == "Doctor");
                if (!validDoctor)
                {
                    ModelState.AddModelError("AssignedDoctorId", "Assigned doctor must be a valid Doctor account.");
                }
            }

            if (role != null && role.RoleName != "Doctor")
            {
                user.ConsultationFee = 0m;
            }
            else if (user.ConsultationFee < 0m)
            {
                ModelState.AddModelError("ConsultationFee", "Consultation fee cannot be negative.");
            }

            if (string.IsNullOrEmpty(user.Password) || user.Password.Length < AuthController.MinPasswordLength)
            {
                ModelState.AddModelError("Password", $"Password must be at least {AuthController.MinPasswordLength} characters long.");
            }

            if (ModelState.IsValid)
            {
                try
                {
                    user.PasswordHash = BCrypt.Net.BCrypt.HashPassword(user.Password);
                    user.SecurityStamp = Guid.NewGuid().ToString("N");
                    user.CreatedAt = DateTime.UtcNow;
                    user.UpdatedAt = DateTime.UtcNow;
                    _context.Add(user);
                    await _context.SaveChangesAsync();
                    _cache?.Remove(LookupCacheService.DoctorsCacheKey);
                    TempData["SuccessMessage"] = $"Staff member {user.FullName} successfully added!";
                    return RedirectToAction(nameof(Index));
                }
                catch (DbUpdateException)
                {
                    if (await _context.Users.AnyAsync(u => u.Username.ToLower() == usernameTrimmed.ToLower()))
                    {
                        ModelState.AddModelError("Username", "Username is already in use by another staff member.");
                    }
                    else
                    {
                        ModelState.AddModelError(string.Empty, "Unable to save staff member due to a database conflict.");
                    }
                }
            }
            await PopulateStaffDropDownsAsync(user.RoleId, user.AssignedDoctorId);
            return View(user);
        }

        // GET: Staff/Edit/5
        public async Task<IActionResult> Edit(int? id)
        {
            if (id == null) return NotFound();

            var user = await _context.Users
                .Include(u => u.Role)
                .FirstOrDefaultAsync(u => u.Id == id && u.Role.RoleName != "Patient");
            if (user == null) return NotFound();

            await PopulateStaffDropDownsAsync(user.RoleId, user.AssignedDoctorId);
            return View(user);
        }

        // POST: Staff/Edit/5
        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> Edit(int id, [Bind("Id,RoleId,Username,Password,FullName,Category,ConsultationFee,AssignedDoctorId")] User user)
        {
            if (id != user.Id) return NotFound();

            var trackedUser = await _context.Users.Include(u => u.Role).FirstOrDefaultAsync(u => u.Id == id);
            if (trackedUser == null || trackedUser.Role?.RoleName == "Patient") return NotFound();

            ModelState.Remove("Role");
            ModelState.Remove("AssignedDoctor");
            if (string.IsNullOrEmpty(user.Category))
            {
                user.Category = "";
                ModelState.Remove("Category");
            }
            // Password is a non-nullable string, so ASP.NET Core's implicit-required
            // validation rejects the submission outright when this field is left blank -
            // the "blank means keep the current password" handling further down never
            // even runs unless this is removed from ModelState first.
            if (string.IsNullOrWhiteSpace(user.Password))
            {
                ModelState.Remove("Password");
            }

            var usernameTrimmed = user.Username?.Trim() ?? string.Empty;
            user.Username = usernameTrimmed;
            if (string.IsNullOrWhiteSpace(usernameTrimmed))
            {
                ModelState.AddModelError("Username", "Username is required.");
            }
            else if (await _context.Users.AnyAsync(u => u.Id != user.Id && u.Username.ToLower() == usernameTrimmed.ToLower()))
            {
                ModelState.AddModelError("Username", "Username is already in use by another staff member.");
            }

            var role = await _context.Roles.FindAsync(user.RoleId);
            if (role == null || role.RoleName == "Patient")
            {
                ModelState.AddModelError("RoleId", "Please select a valid staff role.");
            }
            else if (role.RoleName != "Assistant")
            {
                user.AssignedDoctorId = null;
            }
            else if (user.AssignedDoctorId.HasValue)
            {
                var validDoctor = await _context.Users
                    .Include(u => u.Role)
                    .AnyAsync(u => u.Id == user.AssignedDoctorId.Value && u.Role.RoleName == "Doctor");
                if (!validDoctor)
                {
                    ModelState.AddModelError("AssignedDoctorId", "Assigned doctor must be a valid Doctor account.");
                }
            }

            if (role != null && role.RoleName != "Doctor")
            {
                user.ConsultationFee = 0m;
            }
            else if (user.ConsultationFee < 0m)
            {
                ModelState.AddModelError("ConsultationFee", "Consultation fee cannot be negative.");
            }

            // Prevent sole admin demotion or self-demotion
            if (trackedUser.Role?.RoleName == "Admin" && role?.RoleName != "Admin")
            {
                var adminCount = await _context.Users.CountAsync(u => u.Role.RoleName == "Admin");
                if (adminCount <= 1)
                {
                    ModelState.AddModelError("RoleId", "Cannot change role: this user is the only Administrator in the system.");
                }
                else
                {
                    var currentUserIdStr = User.FindFirst("UserId")?.Value;
                    if (int.TryParse(currentUserIdStr, out int currentUserId) && currentUserId == id)
                    {
                        ModelState.AddModelError("RoleId", "You cannot demote your own administrator account.");
                    }
                }
            }

            if (!string.IsNullOrWhiteSpace(user.Password) && user.Password.Length < AuthController.MinPasswordLength)
            {
                ModelState.AddModelError("Password", $"Password must be at least {AuthController.MinPasswordLength} characters long.");
            }

            if (ModelState.IsValid)
            {
                try
                {
                    bool securityChanged = trackedUser.RoleId != user.RoleId
                                        || trackedUser.AssignedDoctorId != user.AssignedDoctorId
                                        || !string.IsNullOrWhiteSpace(user.Password);

                    // Patch only mutable staff properties; preserve CreatedAt
                    trackedUser.RoleId = user.RoleId;
                    trackedUser.Username = usernameTrimmed;
                    trackedUser.FullName = user.FullName;
                    trackedUser.Category = user.Category;
                    trackedUser.ConsultationFee = role?.RoleName == "Doctor" ? Math.Max(0m, user.ConsultationFee) : 0m;
                    trackedUser.AssignedDoctorId = user.AssignedDoctorId;

                    // A blank password field means "keep the current password"
                    if (!string.IsNullOrWhiteSpace(user.Password))
                    {
                        trackedUser.PasswordHash = BCrypt.Net.BCrypt.HashPassword(user.Password);
                    }

                    if (securityChanged)
                    {
                        trackedUser.SecurityStamp = Guid.NewGuid().ToString("N");
                    }

                    trackedUser.UpdatedAt = DateTime.UtcNow;

                    await _context.SaveChangesAsync();
                    _cache?.Remove(LookupCacheService.DoctorsCacheKey);
                    if (securityChanged)
                    {
                        _cache?.Remove($"user-stamp-{trackedUser.Id}");
                    }
                    TempData["SuccessMessage"] = $"Staff member {trackedUser.FullName} successfully updated!";
                    return RedirectToAction(nameof(Index));
                }
                catch (DbUpdateConcurrencyException)
                {
                    if (!UserExists(user.Id)) return NotFound();
                    else throw;
                }
                catch (DbUpdateException)
                {
                    if (await _context.Users.AnyAsync(u => u.Id != user.Id && u.Username.ToLower() == usernameTrimmed.ToLower()))
                    {
                        ModelState.AddModelError("Username", "Username is already in use by another staff member.");
                    }
                    else
                    {
                        ModelState.AddModelError(string.Empty, "Unable to update staff member due to a database conflict.");
                    }
                }
            }
            await PopulateStaffDropDownsAsync(user.RoleId, user.AssignedDoctorId);
            return View(user);
        }

        private async Task PopulateStaffDropDownsAsync(int? selectedRoleId = null, int? selectedDoctorId = null)
        {
            ViewData["RoleId"] = new SelectList(
                await _context.Roles.Where(r => r.RoleName != "Patient").OrderBy(r => r.RoleName).ToListAsync(),
                "Id",
                "RoleName",
                selectedRoleId);

            var doctors = await _context.Users
                .Include(u => u.Role)
                .Where(u => u.Role.RoleName == "Doctor")
                .OrderBy(u => u.FullName)
                .Select(u => new
                {
                    u.Id,
                    DisplayName = "Dr. " + u.FullName + (!string.IsNullOrEmpty(u.Category) ? " (" + u.Category + ")" : "")
                })
                .ToListAsync();

            ViewData["AssignedDoctorId"] = new SelectList(doctors, "Id", "DisplayName", selectedDoctorId);
        }

        // GET: Staff/Delete/5
        public async Task<IActionResult> Delete(int? id)
        {
            if (id == null) return NotFound();

            var user = await _context.Users
                .Include(u => u.Role)
                .FirstOrDefaultAsync(m => m.Id == id);
            
            if (user == null) return NotFound();

            var currentUserIdStr = User.FindFirst("UserId")?.Value;
            int.TryParse(currentUserIdStr, out int currentUserId);

            ViewBag.CanDelete = true;
            if (currentUserId == id)
            {
                ViewBag.CanDelete = false;
                ViewBag.DeleteWarning = "You cannot delete your own administrator account.";
            }
            else if (user.Role?.RoleName == "Admin")
            {
                var adminCount = await _context.Users.CountAsync(u => u.Role.RoleName == "Admin");
                if (adminCount <= 1)
                {
                    ViewBag.CanDelete = false;
                    ViewBag.DeleteWarning = "Cannot delete the only Administrator in the system.";
                }
            }

            return View(user);
        }

        // POST: Staff/Delete/5
        [HttpPost, ActionName("Delete")]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> DeleteConfirmed(int id)
        {
            var currentUserIdStr = User.FindFirst("UserId")?.Value;
            int.TryParse(currentUserIdStr, out int currentUserId);

            if (currentUserId == id)
            {
                TempData["ErrorMessage"] = "You cannot delete your own administrator account.";
                return RedirectToAction(nameof(Index));
            }

            var user = await _context.Users
                .Include(u => u.Role)
                .FirstOrDefaultAsync(u => u.Id == id);

            if (user != null)
            {
                if (user.Role?.RoleName == "Admin")
                {
                    var adminCount = await _context.Users.CountAsync(u => u.Role.RoleName == "Admin");
                    if (adminCount <= 1)
                    {
                        TempData["ErrorMessage"] = "Cannot delete the only Administrator in the system.";
                        return RedirectToAction(nameof(Index));
                    }
                }

                try
                {
                    user.SecurityStamp = Guid.NewGuid().ToString("N");
                    _context.Users.Remove(user);
                    await _context.SaveChangesAsync();
                    _cache?.Remove($"user-stamp-{user.Id}");
                    _cache?.Remove(LookupCacheService.DoctorsCacheKey);
                    TempData["SuccessMessage"] = $"Staff member {user.FullName} was deleted.";
                }
                catch (DbUpdateException)
                {
                    TempData["ErrorMessage"] = $"Cannot delete {user.FullName} because they are linked to existing hospital records (e.g. Admissions, Appointments).";
                    return RedirectToAction(nameof(Delete), new { id = id });
                }
            }
            
            return RedirectToAction(nameof(Index));
        }

        // GET: Staff/Archived
        public async Task<IActionResult> Archived()
        {
            var archivedStaff = await _context.Users
                .IgnoreQueryFilters()
                .AsNoTracking()
                .Include(u => u.Role)
                .Include(u => u.AssignedDoctor)
                .Where(u => u.IsArchived && u.Role.RoleName != "Patient")
                .OrderByDescending(u => u.ArchivedAt ?? u.UpdatedAt)
                .ToListAsync();

            return View(archivedStaff);
        }

        // POST: Staff/Restore/5
        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> Restore(int id)
        {
            var user = await _context.Users
                .IgnoreQueryFilters()
                .Include(u => u.Role)
                .FirstOrDefaultAsync(u => u.Id == id);

            if (user == null) return NotFound();

            if (!user.IsArchived)
            {
                TempData["ErrorMessage"] = "This staff account is already active.";
                return RedirectToAction(nameof(Archived));
            }

            user.IsArchived = false;
            user.ArchivedAt = null;
            user.SecurityStamp = Guid.NewGuid().ToString("N");
            user.FailedLoginCount = 0;
            user.LockoutEndUtc = null;
            user.UpdatedAt = DateTime.UtcNow;

            await _context.SaveChangesAsync();
            _cache?.Remove($"user-stamp-{user.Id}");
            _cache?.Remove(LookupCacheService.DoctorsCacheKey);

            TempData["SuccessMessage"] = $"Staff account {user.FullName} (@{user.Username}) has been restored.";
            return RedirectToAction(nameof(Archived));
        }

        private bool UserExists(int id)
        {
            return _context.Users.Any(e => e.Id == id);
        }
    }
}
