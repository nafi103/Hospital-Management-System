using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using HospitalManagementSystem.Models;

namespace HospitalManagementSystem.Controllers
{
    public class AuthController : Controller
    {
        public const int MaxFailedLoginAttempts = 5;
        public const int LockoutMinutes = 15;
        public const int MinPasswordLength = 10;

        // Pre-computed dummy BCrypt hash used when a username is not found so login response
        // timing stays consistent and does not leak account existence.
        private static readonly string DummyPasswordHash =
            BCrypt.Net.BCrypt.HashPassword("dummy-timing-guard-never-matches-real-user", workFactor: 11);

        private readonly ApplicationDbContext _context;
        private readonly IWebHostEnvironment _environment;
        private readonly IMemoryCache? _cache;
        private readonly ILogger<AuthController>? _logger;
        private readonly IConfiguration? _configuration;

        public AuthController(
            ApplicationDbContext context,
            IWebHostEnvironment environment,
            IMemoryCache? cache = null,
            ILogger<AuthController>? logger = null,
            IConfiguration? configuration = null)
        {
            _context = context;
            _environment = environment;
            _cache = cache;
            _logger = logger;
            _configuration = configuration;
        }

        private bool IsDemoLoginEnabled() =>
            _environment.IsDevelopment() || (_configuration?.GetValue<bool>("DemoMode:Enabled") ?? false);

        [HttpGet]
        [AllowAnonymous]
        public IActionResult Login()
        {
            if (User.Identity?.IsAuthenticated == true)
            {
                return RedirectToAction("Index", "Home");
            }
            return View();
        }

        [HttpPost]
        [AllowAnonymous]
        [ValidateAntiForgeryToken]
        [EnableRateLimiting("auth-login")]
        public async Task<IActionResult> Login(string username, string password)
        {
            if (string.IsNullOrWhiteSpace(username) || string.IsNullOrEmpty(password))
            {
                ViewBag.Error = "Invalid username or password";
                return View();
            }

            var user = await _context.Users.Include(u => u.Role).FirstOrDefaultAsync(u => u.Username == username);

            if (user != null && user.LockoutEndUtc.HasValue && user.LockoutEndUtc.Value > DateTime.UtcNow)
            {
                _logger?.LogWarning("Blocked login attempt for locked account {Username}", username);
                ViewBag.Error = "Account is temporarily locked due to repeated failed attempts. Please try again later.";
                return View();
            }

            var hashToVerify = (user != null && !string.IsNullOrEmpty(user.PasswordHash))
                ? user.PasswordHash
                : DummyPasswordHash;

            bool validPassword;
            try
            {
                validPassword = BCrypt.Net.BCrypt.Verify(password, hashToVerify);
            }
            catch (BCrypt.Net.SaltParseException)
            {
                validPassword = false;
            }

            if (user == null || user.Role == null || !validPassword)
            {
                if (user != null)
                {
                    user.FailedLoginCount++;
                    if (user.FailedLoginCount >= MaxFailedLoginAttempts)
                    {
                        user.LockoutEndUtc = DateTime.UtcNow.AddMinutes(LockoutMinutes);
                        user.FailedLoginCount = 0;
                        _logger?.LogWarning("Account {Username} locked out for {Minutes} minutes after {Max} failed attempts",
                            user.Username, LockoutMinutes, MaxFailedLoginAttempts);
                    }
                    user.UpdatedAt = DateTime.UtcNow;
                    await _context.SaveChangesAsync();
                }

                ViewBag.Error = "Invalid username or password";
                return View();
            }

            // Reset lockout counters on successful sign-in
            if (user.FailedLoginCount > 0 || user.LockoutEndUtc.HasValue)
            {
                user.FailedLoginCount = 0;
                user.LockoutEndUtc = null;
                user.UpdatedAt = DateTime.UtcNow;
                await _context.SaveChangesAsync();
            }

            await SignInUserAsync(user);

            if (user.MustChangePassword)
            {
                TempData["WarningMessage"] = "You must change your temporary password before continuing.";
                return RedirectToAction(nameof(ChangePassword));
            }

            return RedirectAfterLogin(user.Role.RoleName);
        }

        [HttpGet]
        [Authorize]
        public IActionResult ChangePassword()
        {
            return View();
        }

        [HttpPost]
        [Authorize]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> ChangePassword(string currentPassword, string newPassword, string confirmPassword)
        {
            var userIdStr = User.FindFirst("UserId")?.Value;
            if (!int.TryParse(userIdStr, out int userId))
            {
                return Forbid();
            }

            if (string.IsNullOrEmpty(newPassword) || newPassword.Length < MinPasswordLength)
            {
                ViewBag.Error = $"New password must be at least {MinPasswordLength} characters long.";
                return View();
            }

            if (!string.Equals(newPassword, confirmPassword, StringComparison.Ordinal))
            {
                ViewBag.Error = "New password and confirmation do not match.";
                return View();
            }

            var user = await _context.Users.Include(u => u.Role).FirstOrDefaultAsync(u => u.Id == userId);
            if (user == null || user.Role == null)
            {
                return NotFound();
            }

            bool validCurrent;
            try
            {
                validCurrent = !string.IsNullOrEmpty(user.PasswordHash) &&
                               BCrypt.Net.BCrypt.Verify(currentPassword ?? string.Empty, user.PasswordHash);
            }
            catch (BCrypt.Net.SaltParseException)
            {
                validCurrent = false;
            }

            if (!validCurrent)
            {
                ViewBag.Error = "Current password is incorrect.";
                return View();
            }

            user.PasswordHash = BCrypt.Net.BCrypt.HashPassword(newPassword);
            user.MustChangePassword = false;
            user.SecurityStamp = Guid.NewGuid().ToString("N");
            user.UpdatedAt = DateTime.UtcNow;
            await _context.SaveChangesAsync();

            _cache?.Remove($"user-stamp-{user.Id}");
            await SignInUserAsync(user);

            TempData["SuccessMessage"] = "Password updated successfully.";
            return RedirectAfterLogin(user.Role.RoleName);
        }

        [HttpPost]
        [AllowAnonymous]
        [ValidateAntiForgeryToken]
        [EnableRateLimiting("auth-login")]
        public async Task<IActionResult> MockLogin(string role)
        {
            if (!IsDemoLoginEnabled())
            {
                return NotFound();
            }

            User? user = null;
            if (role == "Patient")
            {
                user = await _context.Users
                    .Include(u => u.Role)
                    .FirstOrDefaultAsync(u => u.Role.RoleName == "Patient" && u.FullName == "Rahim Uddin" && _context.Patients.Any(p => p.UserId == u.Id))
                    ?? await _context.Users
                        .Include(u => u.Role)
                        .Where(u => u.Role.RoleName == "Patient" && _context.Patients.Any(p => p.UserId == u.Id))
                        .OrderBy(u => u.Id)
                        .FirstOrDefaultAsync();
            }
            else
            {
                string? username = role switch
                {
                    "Doctor" => "drmock",
                    "Assistant" => "mock-assistant",
                    "Pharmacist" => "pharmacistmock",
                    "Admin" => "admin",
                    "Receptionist" => "reception1",
                    _ => null
                };

                if (username == null)
                {
                    return RedirectToAction("Login");
                }

                user = await _context.Users
                    .Include(u => u.Role)
                    .FirstOrDefaultAsync(u => u.Username == username);
            }

            if (user == null)
            {
                return RedirectToAction("Login");
            }

            await SignInUserAsync(user);
            return RedirectAfterLogin(user.Role.RoleName);
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> Logout()
        {
            Response.Cookies.Delete("Portal_ActivePatientId");
            await HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
            return RedirectToAction(nameof(Login));
        }

        [HttpGet]
        [AllowAnonymous]
        public IActionResult AccessDenied()
        {
            return View();
        }

        private IActionResult RedirectAfterLogin(string roleName)
        {
            return roleName switch
            {
                "Doctor" => RedirectToAction("Index", "DoctorDashboard"),
                "Assistant" => RedirectToAction("Index", "Appointments"),
                "Pharmacist" => RedirectToAction("Index", "PharmacyDashboard"),
                "Receptionist" => RedirectToAction("Index", "Reception"),
                "Patient" => RedirectToAction("Index", "Portal"),
                _ => RedirectToAction("Index", "Home")
            };
        }

        private async Task SignInUserAsync(User user)
        {
            if (string.IsNullOrEmpty(user.SecurityStamp))
            {
                user.SecurityStamp = Guid.NewGuid().ToString("N");
                await _context.SaveChangesAsync();
            }

            var claims = new List<Claim>
            {
                new Claim(ClaimTypes.Name, user.FullName),
                new Claim(ClaimTypes.Role, user.Role.RoleName),
                new Claim("UserId", user.Id.ToString()),
                new Claim("SecurityStamp", user.SecurityStamp)
            };

            if (user.AssignedDoctorId.HasValue)
            {
                claims.Add(new Claim("AssignedDoctorId", user.AssignedDoctorId.Value.ToString()));
            }

            var claimsIdentity = new ClaimsIdentity(claims, CookieAuthenticationDefaults.AuthenticationScheme);

            // Staff sessions are non-persistent (30m sliding expiry); patient portal uses session cookie too for security.
            await HttpContext.SignInAsync(
                CookieAuthenticationDefaults.AuthenticationScheme,
                new ClaimsPrincipal(claimsIdentity),
                new AuthenticationProperties
                {
                    IsPersistent = false,
                    ExpiresUtc = DateTimeOffset.UtcNow.AddMinutes(30)
                });
        }
    }
}
