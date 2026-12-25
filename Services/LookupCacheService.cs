using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using HospitalManagementSystem.Models;

namespace HospitalManagementSystem.Services
{
    public record DoctorLookupItem(int Id, string FullName, string? Category);

    public interface ILookupCacheService
    {
        Task<List<string>> GetActiveOperatingTheatresAsync(CancellationToken ct = default);
        Task<List<DoctorLookupItem>> GetDoctorsAsync(CancellationToken ct = default);
        void InvalidateDoctors();
        void InvalidateOperatingTheatres();
    }

    public class LookupCacheService : ILookupCacheService
    {
        public const string TheatresCacheKey = "lookup-active-operating-theatres";
        public const string DoctorsCacheKey = "lookup-active-doctors";

        private static readonly TimeSpan TheatresTtl = TimeSpan.FromMinutes(10);
        private static readonly TimeSpan DoctorsTtl = TimeSpan.FromMinutes(2);

        private readonly ApplicationDbContext _context;
        private readonly IMemoryCache _cache;

        public LookupCacheService(ApplicationDbContext context, IMemoryCache cache)
        {
            _context = context;
            _cache = cache;
        }

        public async Task<List<string>> GetActiveOperatingTheatresAsync(CancellationToken ct = default)
        {
            if (_cache.TryGetValue(TheatresCacheKey, out List<string>? cached) && cached != null)
            {
                return cached;
            }

            var theatres = await _context.OperatingTheatres
                .AsNoTracking()
                .Where(ot => ot.IsActive)
                .OrderBy(ot => ot.Id)
                .Select(ot => ot.Name)
                .ToListAsync(ct);

            _cache.Set(TheatresCacheKey, theatres, TheatresTtl);
            return theatres;
        }

        public async Task<List<DoctorLookupItem>> GetDoctorsAsync(CancellationToken ct = default)
        {
            if (_cache.TryGetValue(DoctorsCacheKey, out List<DoctorLookupItem>? cached) && cached != null)
            {
                return cached;
            }

            var doctors = await _context.Users
                .AsNoTracking()
                .Where(u => u.Role.RoleName == "Doctor")
                .OrderBy(u => u.FullName)
                .Select(u => new DoctorLookupItem(u.Id, u.FullName, u.Category))
                .ToListAsync(ct);

            _cache.Set(DoctorsCacheKey, doctors, DoctorsTtl);
            return doctors;
        }

        public void InvalidateDoctors() => _cache.Remove(DoctorsCacheKey);
        public void InvalidateOperatingTheatres() => _cache.Remove(TheatresCacheKey);
    }
}
