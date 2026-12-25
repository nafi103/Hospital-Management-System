using System;
using System.Collections.Generic;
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
    [Authorize(Roles = "Doctor,Admin,Receptionist")]
    public class OperationsController : Controller
    {
        private readonly ApplicationDbContext _context;
        private readonly IOperationSchedulingService _operationService;
        private readonly ILookupCacheService? _lookupCache;

        public OperationsController(
            ApplicationDbContext context,
            IOperationSchedulingService operationService,
            ILookupCacheService? lookupCache = null)
        {
            _context = context;
            _operationService = operationService;
            _lookupCache = lookupCache;
        }

        // GET: Operations
        public async Task<IActionResult> Index()
        {
            var operations = await _context.Operations
                .AsNoTracking()
                .Include(o => o.Patient)
                .Include(o => o.Surgeon)
                .Include(o => o.OperatingTheatre)
                .OrderByDescending(o => o.OperationDatetime)
                .ToListAsync();

            return View(operations);
        }

        // GET: Operations/Details/5
        public async Task<IActionResult> Details(int? id)
        {
            if (id == null) return NotFound();

            var operation = await _context.Operations
                .AsNoTracking()
                .Include(o => o.Patient)
                .Include(o => o.Surgeon)
                .Include(o => o.OperatingTheatre)
                .Include(o => o.ReservedRecoveryBed)
                .FirstOrDefaultAsync(m => m.Id == id);

            if (operation == null) return NotFound();

            var admission = operation.AdmissionId.HasValue
                ? await _context.Admissions
                    .AsNoTracking()
                    .Include(a => a.BedTransfers)
                        .ThenInclude(bt => bt.Bed)
                    .FirstOrDefaultAsync(a => a.Id == operation.AdmissionId.Value)
                : await _context.Admissions
                    .AsNoTracking()
                    .Include(a => a.BedTransfers)
                        .ThenInclude(bt => bt.Bed)
                    .Where(a => a.PatientId == operation.PatientId)
                    .OrderByDescending(a => a.AdmissionDate)
                    .FirstOrDefaultAsync();

            ViewBag.LinkedAdmission = admission;
            return View(operation);
        }

        // GET: Operations/Create
        public async Task<IActionResult> Create()
        {
            await PopulateDropDownsAsync();
            return View(new OperationCreateViewModel
            {
                OperationDatetime = HospitalClock.Now.AddDays(1)
            });
        }

        // POST: Operations/Create
        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> Create(OperationCreateViewModel model)
        {
            if (!ModelState.IsValid)
            {
                await PopulateDropDownsAsync();
                return View(model);
            }

            var result = await _operationService.ScheduleOperationAsync(model);
            if (result.Succeeded)
            {
                var (operation, patient, bed) = result.Value;
                TempData["SuccessMessage"] = $"Operation scheduled successfully in {operation.OtRoom} for {patient.FullName}. Recovery bed {bed.BedNumber} ({bed.Category}) earmarked.";
                return RedirectToAction(nameof(Index));
            }

            if (result.FieldErrors != null && result.FieldErrors.Count > 0)
            {
                foreach (var (key, message) in result.FieldErrors)
                {
                    ModelState.AddModelError(key, message);
                }
            }
            else
            {
                ModelState.AddModelError(string.Empty, result.ErrorMessage ?? "Failed to schedule operation. Please try again.");
            }

            await PopulateDropDownsAsync();
            return View(model);
        }

        // POST: Operations/UpdateStatus/5
        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> UpdateStatus(int id, OperationStatus status)
        {
            var result = await _operationService.UpdateStatusAsync(id, status);
            if (result.IsNotFound) return NotFound();

            if (result.Succeeded)
            {
                TempData["SuccessMessage"] = $"Operation status updated to {status}.";
            }
            else
            {
                TempData["ErrorMessage"] = result.ErrorMessage ?? "Invalid operation status transition.";
            }

            return RedirectToAction(nameof(Details), new { id });
        }

        private async Task PopulateDropDownsAsync()
        {
            var patients = await _context.Patients
                .AsNoTracking()
                .OrderBy(p => p.FullName)
                .Select(p => new { p.Id, Name = $"{p.FullName} ({p.Uhid})" })
                .ToListAsync();

            // Strictly restrict lead surgeons to Doctor role (cached short-TTL lookup)
            var doctorLookups = _lookupCache != null
                ? await _lookupCache.GetDoctorsAsync()
                : await _context.Users
                    .AsNoTracking()
                    .Where(u => u.Role.RoleName == "Doctor")
                    .OrderBy(u => u.FullName)
                    .Select(u => new DoctorLookupItem(u.Id, u.FullName, u.Category))
                    .ToListAsync();

            var surgeons = doctorLookups
                .Select(u => new { u.Id, Name = $"Dr. {u.FullName} ({u.Category ?? "Surgeon"})" })
                .ToList();

            var availableBeds = await _context.Beds
                .AsNoTracking()
                .Where(b => (b.Category == BedCategory.ICU || b.Category == BedCategory.Cabin)
                         && !b.BedTransfers.Any(bt => bt.EndDate == null))
                .OrderBy(b => b.BedNumber)
                .Select(b => new { b.Id, Name = $"{b.BedNumber} ({b.Category}) - ৳{b.DailyRate:N0}/day" })
                .ToListAsync();

            var theatres = _lookupCache != null
                ? await _lookupCache.GetActiveOperatingTheatresAsync()
                : await _context.OperatingTheatres
                    .AsNoTracking()
                    .Where(ot => ot.IsActive)
                    .OrderBy(ot => ot.Id)
                    .Select(ot => ot.Name)
                    .ToListAsync();

            ViewBag.Patients = new SelectList(patients, "Id", "Name");
            ViewBag.Surgeons = new SelectList(surgeons, "Id", "Name");
            ViewBag.RecoveryBeds = new SelectList(availableBeds, "Id", "Name");
            ViewBag.OtRooms = theatres.Count > 0
                ? theatres
                : new List<string>
                {
                    "OT-1 (General Surgery)",
                    "OT-2 (Orthopedic & Trauma)",
                    "OT-3 (Laparoscopic / Day Care)",
                    "Cardiac OT",
                    "Neuro OT"
                };
        }
    }
}
