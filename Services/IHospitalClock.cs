using System;

namespace HospitalManagementSystem.Services
{
    public interface IHospitalClock
    {
        TimeZoneInfo TimeZone { get; }
        DateTime UtcNow { get; }
        DateTime Now { get; }
        DateTime Today { get; }
        DateTime GetStartOfDayUtc(DateTime localDate);
        DateTime GetEndOfDayUtc(DateTime localDate);
        DateTime ToHospitalLocal(DateTime utcDateTime);
        DateTime ConvertLocalToUtc(DateTime localDateTime);
    }

    public sealed class SystemHospitalClock : IHospitalClock
    {
        private readonly TimeProvider _timeProvider;

        public SystemHospitalClock(TimeProvider timeProvider)
        {
            _timeProvider = timeProvider;
        }

        public TimeZoneInfo TimeZone => HospitalClock.TimeZone;
        public DateTime UtcNow => _timeProvider.GetUtcNow().UtcDateTime;
        public DateTime Now => TimeZoneInfo.ConvertTimeFromUtc(UtcNow, TimeZone);
        public DateTime Today => Now.Date;
        public DateTime GetStartOfDayUtc(DateTime localDate) => HospitalClock.GetStartOfDayUtc(localDate);
        public DateTime GetEndOfDayUtc(DateTime localDate) => HospitalClock.GetEndOfDayUtc(localDate);
        public DateTime ToHospitalLocal(DateTime utcDateTime) => HospitalClock.ToHospitalLocal(utcDateTime);
        public DateTime ConvertLocalToUtc(DateTime localDateTime) => HospitalClock.ConvertLocalToUtc(localDateTime);
    }
}
