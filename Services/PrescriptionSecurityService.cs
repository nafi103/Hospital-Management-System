using System;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using HospitalManagementSystem.Models;
using Microsoft.Extensions.Configuration;
using QRCoder;

namespace HospitalManagementSystem.Services
{
    public class PrescriptionSecurityService : IPrescriptionSecurityService
    {
        public const int MinimumKeyBytes = 32;
        private readonly byte[] _hmacKey;

        public PrescriptionSecurityService(IConfiguration configuration)
        {
            var keyString = configuration["PrescriptionSecurity:SecretKey"];
            if (string.IsNullOrWhiteSpace(keyString))
            {
                throw new InvalidOperationException(
                    "PrescriptionSecurity:SecretKey is missing. Configure a random secret key (at least 32 bytes) via user-secrets or environment variables.");
            }

            var keyBytes = Encoding.UTF8.GetBytes(keyString);
            if (keyBytes.Length < MinimumKeyBytes)
            {
                throw new InvalidOperationException(
                    $"PrescriptionSecurity:SecretKey must be at least {MinimumKeyBytes} bytes long (configured: {keyBytes.Length} bytes).");
            }

            _hmacKey = keyBytes;
        }

        public static DateTime NormalizeTimestampUtc(DateTime issuedAt) =>
            PaymentTransaction.TruncateToMicrosecondsUtc(issuedAt);

        public string ComputeContentDigest(Prescription prescription)
        {
            var sortedItems = (prescription.PrescriptionItems ?? Enumerable.Empty<PrescriptionItem>())
                .OrderBy(i => i.MedicineId)
                .ThenBy(i => i.Quantity)
                .ThenBy(i => i.DoseMorning)
                .ThenBy(i => i.DoseAfternoon)
                .ThenBy(i => i.DoseEvening)
                .ThenBy(i => i.DoseUnit)
                .ThenBy(i => i.DurationDays ?? -1)
                .ThenBy(i => i.Route)
                .Select(i => new object?[]
                {
                    i.MedicineId,
                    i.Quantity,
                    i.DoseMorning.ToString("0.####", CultureInfo.InvariantCulture),
                    i.DoseAfternoon.ToString("0.####", CultureInfo.InvariantCulture),
                    i.DoseEvening.ToString("0.####", CultureInfo.InvariantCulture),
                    (int)i.DoseUnit,
                    i.DurationDays ?? -1,
                    (int)i.Route
                })
                .ToList();

            var canonical = JsonSerializer.Serialize(new object?[]
            {
                prescription.DoctorId,
                sortedItems
            });

            var hashBytes = SHA256.HashData(Encoding.UTF8.GetBytes(canonical));
            return Convert.ToHexStringLower(hashBytes);
        }

        public string GenerateSignature(int prescriptionId, string uhid, DateTime issuedAt, int doctorId = 0, string contentDigest = "")
        {
            var normalizedUhid = uhid?.Trim().ToUpperInvariant() ?? "";
            var ticks = NormalizeTimestampUtc(issuedAt).Ticks;
            var payload = JsonSerializer.Serialize(new object[]
            {
                prescriptionId,
                normalizedUhid,
                ticks,
                doctorId,
                contentDigest ?? string.Empty
            });

            using var hmac = new HMACSHA256(_hmacKey);
            var hash = hmac.ComputeHash(Encoding.UTF8.GetBytes(payload));
            return Convert.ToHexString(hash);
        }

        public bool VerifySignature(int prescriptionId, string uhid, DateTime issuedAt, string signature, int doctorId = 0, string contentDigest = "")
        {
            if (string.IsNullOrWhiteSpace(signature)) return false;

            var expected = GenerateSignature(prescriptionId, uhid, issuedAt, doctorId, contentDigest);
            var expectedBytes = Encoding.UTF8.GetBytes(expected);
            var actualBytes = Encoding.UTF8.GetBytes(signature.Trim().ToUpperInvariant());

            if (expectedBytes.Length != actualBytes.Length)
            {
                return false;
            }

            return CryptographicOperations.FixedTimeEquals(expectedBytes, actualBytes);
        }

        public string GenerateQrSvg(string payload, int pixelsPerModule = 4)
        {
            using var qrGenerator = new QRCodeGenerator();
            using var qrCodeData = qrGenerator.CreateQrCode(payload, QRCodeGenerator.ECCLevel.M);
            var qrCode = new SvgQRCode(qrCodeData);
            return qrCode.GetGraphic(pixelsPerModule);
        }

        public PrescriptionVerificationData GenerateVerificationData(Prescription prescription, string? baseUrl = null)
        {
            var uhid = prescription.Patient?.Uhid ?? "";
            var issuedAt = NormalizeTimestampUtc(prescription.CreatedAt != default
                ? prescription.CreatedAt
                : DateTime.UtcNow);
            var contentDigest = ComputeContentDigest(prescription);

            var signature = GenerateSignature(prescription.Id, uhid, issuedAt, prescription.DoctorId, contentDigest);
            var basePrefix = string.IsNullOrWhiteSpace(baseUrl) ? "" : baseUrl.TrimEnd('/');
            var ticks = issuedAt.Ticks;
            var verificationUrl = $"{basePrefix}/Verify/Prescription?id={prescription.Id}&uhid={Uri.EscapeDataString(uhid)}&ts={ticks}&sig={signature}";

            var svg = GenerateQrSvg(verificationUrl);

            return new PrescriptionVerificationData(
                prescription.Id,
                uhid,
                issuedAt,
                signature,
                verificationUrl,
                svg);
        }
    }
}
