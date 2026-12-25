using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Rendering;
using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.Authorization;
using HospitalManagementSystem.Models;
using HospitalManagementSystem.Services;

namespace HospitalManagementSystem.Controllers
{
    [Authorize(Roles = "Doctor,Admin")]
    public class MedicalRecordsController : Controller
    {
        private const int PageSize = 20;

        private readonly ApplicationDbContext _context;
        private readonly IClinicalAccessService _accessService;

        public MedicalRecordsController(ApplicationDbContext context, IClinicalAccessService accessService)
        {
            _context = context;
            _accessService = accessService;
        }

        // GET: MedicalRecords
        public async Task<IActionResult> Index(int page = 1)
        {
            if (page < 1) page = 1;

            var query = _context.MedicalRecords
                .AsNoTracking()
                .Include(r => r.Patient)
                .Include(r => r.Doctor)
                .AsQueryable();

            if (User.IsInRole("Doctor"))
            {
                var userIdClaim = User.FindFirst("UserId")?.Value;
                if (int.TryParse(userIdClaim, out int docId))
                {
                    query = query.Where(r => r.DoctorId == docId);
                }
            }

            query = query.OrderByDescending(r => r.RecordedAt);

            var totalRecords = await query.CountAsync();
            var totalPages = Math.Max(1, (int)Math.Ceiling(totalRecords / (double)PageSize));
            page = Math.Min(page, totalPages);

            var records = await query
                .Skip((page - 1) * PageSize)
                .Take(PageSize)
                .ToListAsync();

            ViewBag.CurrentPage = page;
            ViewBag.TotalPages = totalPages;

            return View(records);
        }

        // GET: MedicalRecords/Create
        public async Task<IActionResult> Create(int? patientId, int? doctorId, int? appointmentId)
        {
            if (appointmentId.HasValue)
            {
                ViewBag.AppointmentId = appointmentId.Value;
                var appointment = await _context.Appointments
                    .Include(a => a.Patient)
                    .Include(a => a.Doctor)
                    .FirstOrDefaultAsync(a => a.Id == appointmentId.Value);

                if (appointment != null)
                {
                    if (User.IsInRole("Doctor"))
                    {
                        var currentDocId = _accessService.GetEffectiveDoctorId(User);
                        if (!currentDocId.HasValue || appointment.DoctorId != currentDocId.Value)
                        {
                            return Forbid();
                        }
                    }

                    if (!patientId.HasValue) patientId = appointment.PatientId;
                    if (!doctorId.HasValue) doctorId = appointment.DoctorId;
                    ViewBag.Appointment = appointment;
                }
            }

            if (patientId.HasValue && User.IsInRole("Doctor") && !await _accessService.CanAccessPatientAsync(User, patientId.Value))
            {
                return Forbid();
            }

            var doctors = await _context.Users
                .Include(u => u.Role)
                .Where(u => u.Role.RoleName == "Doctor")
                .Select(u => new { u.Id, u.FullName })
                .ToListAsync();
            ViewData["DoctorId"] = new SelectList(doctors, "Id", "FullName", doctorId);

            if (doctorId.HasValue)
            {
                var doctor = await _context.Users.FindAsync(doctorId.Value);
                if (doctor != null)
                {
                    ViewBag.PreselectedDoctorId = doctor.Id;
                    ViewBag.PreselectedDoctorName = doctor.FullName;
                }
            }

            if (patientId.HasValue)
            {
                var patient = await _context.Patients.FindAsync(patientId.Value);
                if (patient != null)
                {
                    ViewBag.PreselectedPatientId = patient.Id;
                    ViewBag.PreselectedPatientUhid = patient.Uhid;
                    ViewBag.PreselectedPatientName = patient.FullName;
                }
            }

            var model = new MedicalRecord();
            if (appointmentId.HasValue) model.AppointmentId = appointmentId.Value;
            if (patientId.HasValue) model.PatientId = patientId.Value;
            if (doctorId.HasValue) model.DoctorId = doctorId.Value;

            return View(model);
        }

        // POST: MedicalRecords/Create
        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> Create([Bind("PatientId,DoctorId,AppointmentId,ChiefComplaint,Diagnosis,Treatment")] MedicalRecord record)
        {
            ModelState.Remove("Patient");
            ModelState.Remove("Doctor");
            ModelState.Remove("Appointment");

            if (User.IsInRole("Doctor"))
            {
                var currentDoctorId = _accessService.GetEffectiveDoctorId(User);
                if (!currentDoctorId.HasValue)
                {
                    return Forbid();
                }
                record.DoctorId = currentDoctorId.Value;

                if (!await _accessService.CanAccessPatientAsync(User, record.PatientId))
                {
                    return Forbid();
                }
            }

            var patientExists = await _context.Patients.AnyAsync(p => p.Id == record.PatientId);
            var doctorExists = await _context.Users.AnyAsync(u => u.Id == record.DoctorId);

            if (!patientExists) ModelState.AddModelError("PatientId", "Patient is required.");
            if (!doctorExists) ModelState.AddModelError("DoctorId", "Doctor is required.");
            if (string.IsNullOrWhiteSpace(record.Diagnosis)) ModelState.AddModelError("Diagnosis", "Diagnosis is required.");
            if (string.IsNullOrWhiteSpace(record.Treatment)) ModelState.AddModelError("Treatment", "Treatment is required.");

            if (record.AppointmentId.HasValue)
            {
                var appt = await _context.Appointments.FindAsync(record.AppointmentId.Value);
                if (appt == null || appt.PatientId != record.PatientId || appt.DoctorId != record.DoctorId)
                {
                    ModelState.AddModelError("AppointmentId", "The specified appointment is invalid or does not match this patient and doctor.");
                }
            }

            if (ModelState.IsValid)
            {
                record.RecordedAt = DateTime.UtcNow;
                record.CreatedAt = DateTime.UtcNow;
                record.UpdatedAt = DateTime.UtcNow;

                _context.MedicalRecords.Add(record);
                await _context.SaveChangesAsync();

                TempData["SuccessMessage"] = "Medical record saved successfully.";
                TempData["CrossLinkController"] = "Prescriptions";
                TempData["CrossLinkLabel"] = "Write prescription for this visit";
                TempData["CrossLinkPatientId"] = record.PatientId;
                TempData["CrossLinkDoctorId"] = record.DoctorId;

                if (record.AppointmentId.HasValue)
                {
                    return RedirectToAction("Index", "DoctorDashboard");
                }
                return RedirectToAction(nameof(Index));
            }

            var doctors = _context.Users.Include(u => u.Role).Where(u => u.Role.RoleName == "Doctor").Select(u => new { u.Id, u.FullName }).ToList();
            ViewData["DoctorId"] = new SelectList(doctors, "Id", "FullName", record.DoctorId);
            return View(record);
        }

        // GET: MedicalRecords/Details/5
        public async Task<IActionResult> Details(int id)
        {
            var record = await _context.MedicalRecords
                .Include(r => r.Patient)
                .Include(r => r.Doctor)
                .FirstOrDefaultAsync(r => r.Id == id);

            if (record == null) return NotFound();

            if (!await CanAccessRecordAsync(record))
            {
                return Forbid();
            }

            if (Request.Headers["X-Requested-With"] == "XMLHttpRequest" || Request.Query.ContainsKey("partial"))
            {
                if (record.AppointmentId.HasValue)
                {
                    ViewBag.Prescriptions = await _context.Prescriptions
                        .Include(p => p.PrescriptionItems)
                            .ThenInclude(pi => pi.Medicine)
                        .Where(p => p.AppointmentId == record.AppointmentId.Value)
                        .ToListAsync();
                }
                return PartialView("_RecordQuickViewModalBody", record);
            }

            return View(record);
        }

        // GET: MedicalRecords/QuickView/5
        public async Task<IActionResult> QuickView(int id)
        {
            var record = await _context.MedicalRecords
                .Include(r => r.Patient)
                .Include(r => r.Doctor)
                .FirstOrDefaultAsync(r => r.Id == id);

            if (record == null) return NotFound();

            if (!await CanAccessRecordAsync(record))
            {
                return Forbid();
            }

            if (record.AppointmentId.HasValue)
            {
                ViewBag.Prescriptions = await _context.Prescriptions
                    .Include(p => p.PrescriptionItems)
                        .ThenInclude(pi => pi.Medicine)
                    .Where(p => p.AppointmentId == record.AppointmentId.Value)
                    .ToListAsync();
            }

            return PartialView("_RecordQuickViewModalBody", record);
        }

        private Task<bool> CanAccessRecordAsync(MedicalRecord record) =>
            _accessService.CanAccessMedicalRecordAsync(User, record);

        // GET: MedicalRecords/Delete/5
        [Authorize(Roles = "Admin")]
        public async Task<IActionResult> Delete(int id)
        {
            var record = await _context.MedicalRecords
                .Include(r => r.Patient)
                .Include(r => r.Doctor)
                .FirstOrDefaultAsync(r => r.Id == id);

            if (record == null) return NotFound();
            return View(record);
        }

        // POST: MedicalRecords/Delete/5
        [HttpPost, ActionName("Delete")]
        [ValidateAntiForgeryToken]
        [Authorize(Roles = "Admin")]
        public async Task<IActionResult> DeleteConfirmed(int id)
        {
            var record = await _context.MedicalRecords.FindAsync(id);
            if (record != null)
            {
                _context.MedicalRecords.Remove(record);
                await _context.SaveChangesAsync();
                TempData["SuccessMessage"] = "Medical record deleted successfully.";
            }
            return RedirectToAction(nameof(Index));
        }
    }
}
