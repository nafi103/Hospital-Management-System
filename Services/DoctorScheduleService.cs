using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using HospitalManagementSystem.Models;
using HospitalManagementSystem.Models.ViewModels;

namespace HospitalManagementSystem.Services
{
    public class DoctorScheduleService : IAppointmentBookingService
    {
        private readonly ApplicationDbContext _context;

        public const int SlotDurationMinutes = 15;
        public const int StartHour = 9;   // 09:00 AM
        public const int EndHour = 17;    // 05:00 PM (17:00)

        public DoctorScheduleService(ApplicationDbContext context)
        {
            _context = context;
        }

        public async Task<DailySlotsResponseDto> GetDailySlotsAsync(
            int doctorId,
            DateTime localDate,
            int? excludeAppointmentId = null,
            CancellationToken ct = default)
        {
            var doctor = await _context.Users
                .AsNoTracking()
                .FirstOrDefaultAsync(u => u.Id == doctorId, ct);

            var doctorName = doctor != null ? $"Dr. {doctor.FullName}" : "Doctor";
            var localDateOnly = localDate.Date;
            var dayStartUtc = HospitalClock.GetStartOfDayUtc(localDateOnly);
            var dayEndUtc = HospitalClock.GetEndOfDayUtc(localDateOnly);

            var query = _context.Appointments
                .AsNoTracking()
                .Where(a => a.DoctorId == doctorId
                         && a.Status != AppointmentStatus.Cancelled
                         && a.Status != AppointmentStatus.Completed
                         && a.AppointmentDatetime < dayEndUtc
                         && a.EndTime > dayStartUtc);

            if (excludeAppointmentId.HasValue)
            {
                query = query.Where(a => a.Id != excludeAppointmentId.Value);
            }

            var booked = await query
                .Select(a => new Interval(a.AppointmentDatetime, a.EndTime))
                .ToListAsync(ct);

            var opLowerBoundUtc = dayStartUtc.AddHours(-2);
            var rawOps = await _context.Operations
                .AsNoTracking()
                .Where(o => o.SurgeonId == doctorId
                         && o.Status != OperationStatus.Completed
                         && o.Status != OperationStatus.Cancelled
                         && o.OperationDatetime < dayEndUtc
                         && (o.EndTime != null ? o.EndTime > dayStartUtc : o.OperationDatetime > opLowerBoundUtc))
                .Select(o => new { o.OperationDatetime, o.EndTime })
                .ToListAsync(ct);

            var bookedOperations = rawOps
                .Select(o => new Interval(o.OperationDatetime, o.EndTime ?? o.OperationDatetime.AddHours(2)))
                .ToList();

            return BuildDailySlots(doctorId, doctorName, localDateOnly, booked, bookedOperations, DateTime.UtcNow);
        }

        public async Task<bool> CheckDoctorCollisionAsync(
            int doctorId,
            DateTime startUtc,
            DateTime endUtc,
            int? excludeAppointmentId = null,
            CancellationToken ct = default)
        {
            var query = _context.Appointments
                .AsNoTracking()
                .Where(a => a.DoctorId == doctorId
                         && a.Status != AppointmentStatus.Cancelled
                         && a.Status != AppointmentStatus.Completed
                         && a.AppointmentDatetime < endUtc
                         && a.EndTime > startUtc);

            if (excludeAppointmentId.HasValue)
            {
                query = query.Where(a => a.Id != excludeAppointmentId.Value);
            }

            if (await query.AnyAsync(ct))
            {
                return true;
            }

            // Sargable surgical overlap check: prevents booking an outpatient slot while in OT
            var opLowerBoundUtc = startUtc.AddHours(-2);
            return await _context.Operations
                .AsNoTracking()
                .Where(o => o.SurgeonId == doctorId
                         && o.Status != OperationStatus.Completed
                         && o.Status != OperationStatus.Cancelled
                         && o.OperationDatetime < endUtc
                         && (o.EndTime != null ? o.EndTime > startUtc : o.OperationDatetime > opLowerBoundUtc))
                .AnyAsync(ct);
        }

        public async Task<bool> CheckPatientCollisionAsync(
            int patientId,
            DateTime startUtc,
            DateTime endUtc,
            int? excludeAppointmentId = null,
            CancellationToken ct = default)
        {
            var query = _context.Appointments
                .AsNoTracking()
                .Where(a => a.PatientId == patientId
                         && a.Status != AppointmentStatus.Cancelled
                         && a.Status != AppointmentStatus.Completed
                         && a.AppointmentDatetime < endUtc
                         && a.EndTime > startUtc);

            if (excludeAppointmentId.HasValue)
            {
                query = query.Where(a => a.Id != excludeAppointmentId.Value);
            }

            return await query.AnyAsync(ct);
        }

        public async Task<DateTime?> GetNextAvailableSlotAsync(int doctorId, CancellationToken ct = default)
        {
            var today = HospitalClock.Today;
            var windowStartUtc = HospitalClock.GetStartOfDayUtc(today);
            var windowEndUtc = HospitalClock.GetEndOfDayUtc(today.AddDays(13));
            var opLowerBoundUtc = windowStartUtc.AddHours(-2);

            var appointments = await _context.Appointments
                .AsNoTracking()
                .Where(a => a.DoctorId == doctorId
                         && a.Status != AppointmentStatus.Cancelled
                         && a.Status != AppointmentStatus.Completed
                         && a.AppointmentDatetime < windowEndUtc
                         && a.EndTime > windowStartUtc)
                .Select(a => new Interval(a.AppointmentDatetime, a.EndTime))
                .ToListAsync(ct);

            var rawOps = await _context.Operations
                .AsNoTracking()
                .Where(o => o.SurgeonId == doctorId
                         && o.Status != OperationStatus.Completed
                         && o.Status != OperationStatus.Cancelled
                         && o.OperationDatetime < windowEndUtc
                         && (o.EndTime != null ? o.EndTime > windowStartUtc : o.OperationDatetime > opLowerBoundUtc))
                .Select(o => new { o.OperationDatetime, o.EndTime })
                .ToListAsync(ct);

            var operations = rawOps
                .Select(o => new Interval(o.OperationDatetime, o.EndTime ?? o.OperationDatetime.AddHours(2)))
                .ToList();

            return FindFirstAvailableSlotInMemory(today, appointments, operations, DateTime.UtcNow);
        }

        public async Task<List<DoctorDirectoryItemViewModel>> GetDoctorDirectoryAsync(
            string? search = null,
            string? category = null,
            CancellationToken ct = default)
        {
            var doctorsQuery = _context.Users
                .AsNoTracking()
                .Include(u => u.Role)
                .Where(u => u.Role.RoleName == "Doctor");

            if (!string.IsNullOrWhiteSpace(search))
            {
                var term = search.Trim().ToLower();
                doctorsQuery = doctorsQuery.Where(u =>
                    u.FullName.ToLower().Contains(term) ||
                    (u.Category != null && u.Category.ToLower().Contains(term)));
            }

            if (!string.IsNullOrWhiteSpace(category) && category != "All")
            {
                doctorsQuery = doctorsQuery.Where(u => u.Category == category);
            }

            var doctors = await doctorsQuery
                .OrderBy(u => u.FullName)
                .ToListAsync(ct);

            if (doctors.Count == 0)
            {
                return new List<DoctorDirectoryItemViewModel>();
            }

            var doctorIds = doctors.Select(d => d.Id).ToList();
            var today = HospitalClock.Today;
            var windowStartUtc = HospitalClock.GetStartOfDayUtc(today);
            var windowEndUtc = HospitalClock.GetEndOfDayUtc(today.AddDays(13));
            var opLowerBoundUtc = windowStartUtc.AddHours(-2);
            var nowUtc = DateTime.UtcNow;

            // Bulk query 1: all active appointments for all listed doctors over the next 14 days
            var allAppointments = await _context.Appointments
                .AsNoTracking()
                .Where(a => doctorIds.Contains(a.DoctorId)
                         && a.Status != AppointmentStatus.Cancelled
                         && a.Status != AppointmentStatus.Completed
                         && a.AppointmentDatetime < windowEndUtc
                         && a.EndTime > windowStartUtc)
                .Select(a => new { a.DoctorId, a.AppointmentDatetime, a.EndTime })
                .ToListAsync(ct);

            // Bulk query 2: all active operations for all listed doctors over the next 14 days
            var allOperations = await _context.Operations
                .AsNoTracking()
                .Where(o => doctorIds.Contains(o.SurgeonId)
                         && o.Status != OperationStatus.Completed
                         && o.Status != OperationStatus.Cancelled
                         && o.OperationDatetime < windowEndUtc
                         && (o.EndTime != null ? o.EndTime > windowStartUtc : o.OperationDatetime > opLowerBoundUtc))
                .Select(o => new { o.SurgeonId, o.OperationDatetime, o.EndTime })
                .ToListAsync(ct);

            var apptsByDoctor = allAppointments
                .GroupBy(a => a.DoctorId)
                .ToDictionary(g => g.Key, g => g.Select(x => new Interval(x.AppointmentDatetime, x.EndTime)).ToList());

            var opsByDoctor = allOperations
                .GroupBy(o => o.SurgeonId)
                .ToDictionary(g => g.Key, g => g.Select(x => new Interval(x.OperationDatetime, x.EndTime ?? x.OperationDatetime.AddHours(2))).ToList());

            var result = new List<DoctorDirectoryItemViewModel>(doctors.Count);
            foreach (var doc in doctors)
            {
                var docAppts = apptsByDoctor.GetValueOrDefault(doc.Id) ?? EmptyIntervals;
                var docOps = opsByDoctor.GetValueOrDefault(doc.Id) ?? EmptyIntervals;
                var nextSlot = FindFirstAvailableSlotInMemory(today, docAppts, docOps, nowUtc);

                string? nextSlotDisplay = null;
                if (nextSlot.HasValue)
                {
                    var localTime = nextSlot.Value.ToHospitalTime();
                    var isToday = localTime.Date == today;
                    var isTomorrow = localTime.Date == today.AddDays(1);

                    var dayPrefix = isToday ? "Today" : isTomorrow ? "Tomorrow" : localTime.ToString("ddd, MMM dd");
                    nextSlotDisplay = $"{dayPrefix} at {localTime:hh:mm tt}";
                }

                result.Add(new DoctorDirectoryItemViewModel
                {
                    Id = doc.Id,
                    FullName = doc.FullName,
                    Category = string.IsNullOrWhiteSpace(doc.Category) ? "General Physician" : doc.Category,
                    ConsultationFee = doc.ConsultationFee,
                    NextAvailableSlot = nextSlot,
                    NextAvailableSlotDisplay = nextSlotDisplay
                });
            }

            return result;
        }

        private readonly record struct Interval(DateTime StartUtc, DateTime EndUtc);
        private static readonly List<Interval> EmptyIntervals = new();

        private static DateTime? FindFirstAvailableSlotInMemory(
            DateTime todayLocal,
            List<Interval> bookedAppointments,
            List<Interval> bookedOperations,
            DateTime nowUtc)
        {
            var leadCutoffUtc = nowUtc.AddMinutes(15);

            for (int dayOffset = 0; dayOffset < 14; dayOffset++)
            {
                var localDateOnly = todayLocal.AddDays(dayOffset);
                for (int hour = StartHour; hour < EndHour; hour++)
                {
                    for (int minute = 0; minute < 60; minute += SlotDurationMinutes)
                    {
                        var slotStartLocal = localDateOnly.AddHours(hour).AddMinutes(minute);
                        var slotStartUtc = TimeZoneInfo.ConvertTimeToUtc(
                            DateTime.SpecifyKind(slotStartLocal, DateTimeKind.Unspecified),
                            HospitalClock.TimeZone);
                        if (slotStartUtc <= leadCutoffUtc) continue;

                        var slotEndUtc = slotStartUtc.AddMinutes(SlotDurationMinutes);
                        var hasApptConflict = bookedAppointments.Any(b => b.StartUtc < slotEndUtc && b.EndUtc > slotStartUtc);
                        if (hasApptConflict) continue;

                        var hasOpConflict = bookedOperations.Any(o => o.StartUtc < slotEndUtc && o.EndUtc > slotStartUtc);
                        if (!hasOpConflict)
                        {
                            return slotStartUtc;
                        }
                    }
                }
            }

            return null;
        }

        private static DailySlotsResponseDto BuildDailySlots(
            int doctorId,
            string doctorName,
            DateTime localDateOnly,
            List<Interval> booked,
            List<Interval> bookedOperations,
            DateTime nowUtc)
        {
            var morningSlots = new List<AvailableSlotDto>();
            var afternoonSlots = new List<AvailableSlotDto>();
            var leadCutoffUtc = nowUtc.AddMinutes(15);
            int totalAvailable = 0;

            for (int hour = StartHour; hour < EndHour; hour++)
            {
                for (int minute = 0; minute < 60; minute += SlotDurationMinutes)
                {
                    var slotStartLocal = localDateOnly.AddHours(hour).AddMinutes(minute);
                    var slotStartUtc = TimeZoneInfo.ConvertTimeToUtc(
                        DateTime.SpecifyKind(slotStartLocal, DateTimeKind.Unspecified),
                        HospitalClock.TimeZone);
                    var slotEndUtc = slotStartUtc.AddMinutes(SlotDurationMinutes);

                    bool isAvailable = true;
                    string? reason = null;

                    if (slotStartUtc <= leadCutoffUtc)
                    {
                        isAvailable = false;
                        reason = "Past slot";
                    }
                    else if (booked.Any(b => b.StartUtc < slotEndUtc && b.EndUtc > slotStartUtc))
                    {
                        isAvailable = false;
                        reason = "Booked";
                    }
                    else if (bookedOperations.Any(o => o.StartUtc < slotEndUtc && o.EndUtc > slotStartUtc))
                    {
                        isAvailable = false;
                        reason = "In Surgery";
                    }

                    if (isAvailable)
                    {
                        totalAvailable++;
                    }

                    var shift = hour < 13 ? "Morning" : "Afternoon";
                    var slotDto = new AvailableSlotDto
                    {
                        TimeDisplay = slotStartLocal.ToString("hh:mm tt", CultureInfo.InvariantCulture),
                        SlotStartUtc = slotStartUtc,
                        SlotEndUtc = slotEndUtc,
                        IsAvailable = isAvailable,
                        ConflictReason = reason,
                        Shift = shift
                    };

                    if (shift == "Morning")
                        morningSlots.Add(slotDto);
                    else
                        afternoonSlots.Add(slotDto);
                }
            }

            return new DailySlotsResponseDto
            {
                Date = localDateOnly.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                DoctorId = doctorId,
                DoctorName = doctorName,
                MorningSlots = morningSlots,
                AfternoonSlots = afternoonSlots,
                TotalAvailable = totalAvailable
            };
        }
    }
}
