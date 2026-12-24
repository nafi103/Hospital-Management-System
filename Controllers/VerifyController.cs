using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using HospitalManagementSystem.Models;
using HospitalManagementSystem.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace HospitalManagementSystem.Controllers
{
    public class PatientPrescriptionItem
    {
        public Prescription Prescription { get; set; } = null!;
        public string VerificationUrl { get; set; } = string.Empty;
        public string Signature { get; set; } = string.Empty;
    }

    public class PrescriptionVerificationViewModel
    {
        public bool IsInitialEntry { get; set; }
        public bool IsValid { get; set; }
        public bool IsRevoked { get; set; }
        public bool IsAuthorizedForFullDetails { get; set; }
        public string MaskedPatientName { get; set; } = string.Empty;
        public string MaskedUhid { get; set; } = string.Empty;
        public string? ErrorMessage { get; set; }
        public int PrescriptionId { get; set; }
        public string Uhid { get; set; } = string.Empty;
        public DateTime IssuedAt { get; set; }
        public string Signature { get; set; } = string.Empty;
        public Prescription? Prescription { get; set; }
        public bool IsPharmacistOrDoctor { get; set; }
        public List<PatientPrescriptionItem>? PatientPrescriptions { get; set; }
    }

    [AllowAnonymous]
    public class VerifyController : Controller
    {
        private readonly ApplicationDbContext _context;
        private readonly IPrescriptionSecurityService _securityService;
        private readonly string? _configuredBaseUrl;

        public VerifyController(
            ApplicationDbContext context,
            IPrescriptionSecurityService securityService,
            IConfiguration? configuration = null)
        {
            _context = context;
            _securityService = securityService;
            _configuredBaseUrl = configuration?["App:PublicBaseUrl"];
        }

        private string GetSafeBaseUrl()
        {
            if (!string.IsNullOrWhiteSpace(_configuredBaseUrl))
            {
                return _configuredBaseUrl.TrimEnd('/');
            }

            // Fallback to relative path when App:PublicBaseUrl is not configured to prevent Host-header poisoning
            return string.Empty;
        }

        private static string MaskName(string? fullName)
        {
            if (string.IsNullOrWhiteSpace(fullName)) return "Verified Patient";
            var parts = fullName.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            return string.Join(' ', parts.Select(p => p.Length <= 1 ? p : $"{p[0]}{new string('*', Math.Min(p.Length - 1, 4))}"));
        }

        private static string MaskUhid(string? uhid)
        {
            if (string.IsNullOrWhiteSpace(uhid)) return "****";
            var trimmed = uhid.Trim();
            if (trimmed.Length <= 4) return new string('*', trimmed.Length);
            var suffix = trimmed[^4..];
            var prefix = trimmed.Contains('-') ? trimmed[..(trimmed.IndexOf('-') + 1)] : string.Empty;
            return $"{prefix}****{suffix}";
        }

        private async Task<bool> IsOwnerOrGuardianAsync(Prescription prescription)
        {
            if (User?.Identity?.IsAuthenticated != true || !User.IsInRole("Patient"))
            {
                return false;
            }

            var userIdClaim = User.FindFirst("UserId")?.Value;
            if (!int.TryParse(userIdClaim, out int userId))
            {
                return false;
            }

            var callerPatientId = await _context.Patients
                .AsNoTracking()
                .Where(p => p.UserId == userId)
                .Select(p => (int?)p.Id)
                .FirstOrDefaultAsync();

            if (!callerPatientId.HasValue)
            {
                return false;
            }

            return prescription.PatientId == callerPatientId.Value
                || await _context.Patients.AsNoTracking()
                    .AnyAsync(p => p.Id == prescription.PatientId && p.GuardianPatientId == callerPatientId.Value);
        }

        [HttpGet]
        [EnableRateLimiting("verify-rx")]
        public async Task<IActionResult> Prescription(int id, string? uhid, long? ts, string? sig)
        {
            var isInitial = (id <= 0 && string.IsNullOrWhiteSpace(uhid) && ts == null && string.IsNullOrWhiteSpace(sig));

            var isStaff = User?.Identity?.IsAuthenticated == true &&
                          (User.IsInRole("Pharmacist") || User.IsInRole("Doctor") || User.IsInRole("Admin"));

            var vm = new PrescriptionVerificationViewModel
            {
                IsInitialEntry = isInitial,
                PrescriptionId = id,
                Uhid = uhid ?? "",
                Signature = sig ?? "",
                IsPharmacistOrDoctor = isStaff
            };

            if (isInitial)
            {
                if (User?.Identity?.IsAuthenticated == true && User.IsInRole("Patient"))
                {
                    var userIdClaim = User.FindFirst("UserId")?.Value;
                    if (int.TryParse(userIdClaim, out int userId))
                    {
                        var patient = await _context.Patients.FirstOrDefaultAsync(p => p.UserId == userId);
                        if (patient != null)
                        {
                            var rxList = await _context.Prescriptions
                                .Include(p => p.Doctor)
                                .Include(p => p.Patient)
                                .Include(p => p.PrescriptionItems)
                                    .ThenInclude(pi => pi.Medicine)
                                .Where(p => p.PatientId == patient.Id || (p.Patient != null && p.Patient.GuardianPatientId == patient.Id))
                                .OrderByDescending(p => p.CreatedAt)
                                .Take(6)
                                .ToListAsync();

                            var baseUrl = GetSafeBaseUrl();
                            vm.PatientPrescriptions = rxList.Select(rx =>
                            {
                                var vData = _securityService.GenerateVerificationData(rx, baseUrl);
                                return new PatientPrescriptionItem
                                {
                                    Prescription = rx,
                                    VerificationUrl = vData.VerificationUrl,
                                    Signature = vData.Signature
                                };
                            }).ToList();
                        }
                    }
                }

                return View(vm);
            }

            if (id <= 0 || string.IsNullOrWhiteSpace(uhid) || ts == null || string.IsNullOrWhiteSpace(sig))
            {
                vm.IsValid = false;
                vm.ErrorMessage = "Incomplete verification parameters. The QR code or link is invalid.";
                return View(vm);
            }

            // Guard against out-of-range tick values (prevents unhandled ArgumentOutOfRangeException 500)
            if (ts.Value < DateTime.MinValue.Ticks || ts.Value > DateTime.MaxValue.Ticks)
            {
                vm.IsValid = false;
                vm.ErrorMessage = "Invalid timestamp parameter. The QR code or link is malformed.";
                return View(vm);
            }

            var issuedAt = PrescriptionSecurityService.NormalizeTimestampUtc(new DateTime(ts.Value, DateTimeKind.Utc));
            vm.IssuedAt = issuedAt;

            // Load database record so HMAC validates full immutable prescription content
            var prescription = await _context.Prescriptions
                .AsNoTracking()
                .Include(p => p.Patient)
                .Include(p => p.Doctor)
                .Include(p => p.PrescriptionItems)
                    .ThenInclude(pi => pi.Medicine)
                .FirstOrDefaultAsync(p => p.Id == id);

            if (prescription == null)
            {
                vm.IsValid = false;
                vm.ErrorMessage = "CRYPTOGRAPHIC INTEGRITY FAILURE: Digital HMAC-SHA256 signature does not match any authentic prescription record.";
                return View(vm);
            }

            var dbUhid = prescription.Patient?.Uhid?.Trim();
            var dbIssuedAt = PrescriptionSecurityService.NormalizeTimestampUtc(prescription.CreatedAt);
            var contentDigest = _securityService.ComputeContentDigest(prescription);

            // 1. Validate UHID, exact timestamp match, and full-payload HMAC-SHA256 signature.
            // Never echo the database's actual UHID on mismatch to prevent anonymous UHID enumeration.
            bool uhidMatches = !string.IsNullOrEmpty(dbUhid) &&
                               string.Equals(dbUhid, uhid.Trim(), StringComparison.OrdinalIgnoreCase);
            bool timestampMatches = issuedAt.Ticks == dbIssuedAt.Ticks;
            bool isSignatureValid = _securityService.VerifySignature(
                prescription.Id,
                uhid,
                issuedAt,
                sig,
                prescription.DoctorId,
                contentDigest);

            if (!uhidMatches || !timestampMatches || !isSignatureValid)
            {
                vm.IsValid = false;
                vm.ErrorMessage = "CRYPTOGRAPHIC INTEGRITY FAILURE: Digital HMAC-SHA256 signature does not match. This prescription document may be forged, modified, or tampered with.";
                return View(vm);
            }

            // 2. Check prescription lifecycle status (revoked / cancelled / discontinued)
            if (prescription.Status == PrescriptionStatus.Cancelled || prescription.Status == PrescriptionStatus.Discontinued)
            {
                vm.IsValid = false;
                vm.IsRevoked = true;
                vm.Prescription = prescription;
                vm.ErrorMessage = $"PRESCRIPTION {prescription.Status.ToString().ToUpperInvariant()}: Although the signature matches an originally issued document, this prescription has been {prescription.Status.ToString().ToLowerInvariant()} and is NO LONGER VALID. Do not dispense.";
                vm.MaskedPatientName = MaskName(prescription.Patient?.FullName);
                vm.MaskedUhid = MaskUhid(prescription.Patient?.Uhid);
                vm.IsAuthorizedForFullDetails = isStaff || await IsOwnerOrGuardianAsync(prescription);
                return View(vm);
            }

            vm.IsValid = true;
            vm.Prescription = prescription;
            vm.MaskedPatientName = MaskName(prescription.Patient?.FullName);
            vm.MaskedUhid = MaskUhid(prescription.Patient?.Uhid);
            vm.IsAuthorizedForFullDetails = isStaff || await IsOwnerOrGuardianAsync(prescription);
            return View(vm);
        }
    }
}
