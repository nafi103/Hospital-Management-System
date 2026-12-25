using System.Diagnostics;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Hospital_Management_System.Models;
using HospitalManagementSystem.Models;
using HospitalManagementSystem.Services;
using Microsoft.EntityFrameworkCore;

namespace Hospital_Management_System.Controllers;

public class HomeController : Controller
{
    private readonly ApplicationDbContext _context;

    public HomeController(ApplicationDbContext context)
    {
        _context = context;
    }

    public async Task<IActionResult> Index()
    {
        var todayLocal = HospitalClock.Today;
        var startUtc = HospitalClock.GetStartOfDayUtc(todayLocal);
        var endUtc = HospitalClock.GetEndOfDayUtc(todayLocal);

        if (User.IsInRole("Assistant"))
        {
            var doctorIdClaim = User.Claims.FirstOrDefault(c => c.Type == "AssignedDoctorId")?.Value;
            if (int.TryParse(doctorIdClaim, out int docId))
            {
                var appointments = await _context.Appointments
                    .AsNoTracking()
                    .Where(a => a.DoctorId == docId && a.AppointmentDatetime >= startUtc && a.AppointmentDatetime < endUtc)
                    .Select(a => new
                    {
                        a.Status,
                        PatientName = a.Patient != null ? a.Patient.FullName : null
                    })
                    .ToListAsync();

                ViewBag.TotalScheduled = appointments.Count;
                ViewBag.Waiting = appointments.Count(a => a.Status == AppointmentStatus.Scheduled);
                ViewBag.Completed = appointments.Count(a => a.Status == AppointmentStatus.Completed);

                var inProgress = appointments.FirstOrDefault(a => a.Status == AppointmentStatus.InConsultation);
                ViewBag.InProgressPatient = inProgress?.PatientName ?? "None";

                ViewBag.DoctorName = await _context.Users
                    .AsNoTracking()
                    .Where(u => u.Id == docId)
                    .Select(u => u.FullName)
                    .FirstOrDefaultAsync() ?? "Unknown";
            }
        }
        else if (User.IsInRole("Admin"))
        {
            ViewBag.TotalPatients = await _context.Patients.CountAsync();
            ViewBag.ActiveAdmissions = await _context.Admissions.CountAsync(a => a.DischargeDate == null);

            var totalBeds = await _context.Beds.CountAsync();
            var occupiedBeds = await _context.BedTransfers
                .Where(bt => bt.EndDate == null)
                .Select(bt => bt.BedId)
                .Distinct()
                .CountAsync();
            ViewBag.FreeBeds = totalBeds - occupiedBeds;

            var unpaidQuery = _context.Bills.Where(b => b.Status != BillStatus.Paid);
            ViewBag.UnpaidBillCount = await unpaidQuery.CountAsync();
            ViewBag.OutstandingAmount = await unpaidQuery
                .SumAsync(b => (decimal?)(b.NetTotal - b.PaidAmount)) ?? 0m;

            ViewBag.TodaysAppointments = await _context.Appointments
                .CountAsync(a => a.AppointmentDatetime >= startUtc && a.AppointmentDatetime < endUtc);
        }
        return View();
    }

    [AllowAnonymous]
    public IActionResult Privacy()
    {
        return View();
    }

    [ResponseCache(Duration = 0, Location = ResponseCacheLocation.None, NoStore = true)]
    [AllowAnonymous]
    public IActionResult Error()
    {
        return View(new ErrorViewModel { RequestId = Activity.Current?.Id ?? HttpContext.TraceIdentifier });
    }
}
