using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

using HospitalManagementSystem.Models;
using Microsoft.EntityFrameworkCore;

namespace HospitalManagementSystem.Controllers
{
    public class AuthController : Controller
    {
        private readonly ApplicationDbContext _context;
        private readonly IWebHostEnvironment _environment;

        public AuthController(ApplicationDbContext context, IWebHostEnvironment environment)
        {
            _context = context;
            _environment = environment;
        }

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
        public async Task<IActionResult> Login(string username, string password)
        {
            if (string.IsNullOrWhiteSpace(username) || string.IsNullOrEmpty(password))
            {
                ViewBag.Error = "Invalid username or password";
                return View();
            }

            var user = await _context.Users.Include(u => u.Role).FirstOrDefaultAsync(u => u.Username == username);
            bool validPassword = false;
            if (user != null && !string.IsNullOrEmpty(user.PasswordHash))
            {
                try
                {
                    validPassword = BCrypt.Net.BCrypt.Verify(password, user.PasswordHash);
                }
                catch (BCrypt.Net.SaltParseException)
                {
                    validPassword = false;
                }
            }

            if (user == null || user.Role == null || !validPassword)
            {
                ViewBag.Error = "Invalid username or password";
                return View();
            }

            await SignInUserAsync(user);
            return RedirectAfterLogin(user.Role.RoleName);
        }

        // Demo-only shortcut so a presenter can switch roles without remembering
        // passwords. Restricted to Development so it can never be reached once the
        // app is actually deployed, and the role string is matched against an
        // explicit whitelist - an unrecognized value used to fall through to the
        // "admin" account, which would have made this an anonymous privilege
        // escalation to Admin in production.
        [HttpPost]
        [AllowAnonymous]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> MockLogin(string role)
        {
            if (!_environment.IsDevelopment())
            {
                return NotFound();
            }

            User? user = null;
            if (role == "Patient")
            {
                // Prefer Rahim Uddin's seeded demo patient account, or fallback dynamically to the first linked patient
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
                "Pharmacist" => RedirectToAction("Index", "Prescriptions"),
                "Receptionist" => RedirectToAction("Index", "Reception"),
                "Patient" => RedirectToAction("Index", "Portal"),
                _ => RedirectToAction("Index", "Home")
            };
        }

        private async Task SignInUserAsync(User user)
        {
            var claims = new List<Claim>
            {
                new Claim(ClaimTypes.Name, user.FullName),
                new Claim(ClaimTypes.Role, user.Role.RoleName),
                new Claim("UserId", user.Id.ToString())
            };

            if (user.AssignedDoctorId.HasValue)
            {
                claims.Add(new Claim("AssignedDoctorId", user.AssignedDoctorId.Value.ToString()));
            }

            var claimsIdentity = new ClaimsIdentity(claims, CookieAuthenticationDefaults.AuthenticationScheme);

            await HttpContext.SignInAsync(
                CookieAuthenticationDefaults.AuthenticationScheme,
                new ClaimsPrincipal(claimsIdentity),
                new AuthenticationProperties { IsPersistent = true });
        }
    }
}
