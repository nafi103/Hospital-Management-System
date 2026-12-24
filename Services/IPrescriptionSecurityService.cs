using System;
using HospitalManagementSystem.Models;

namespace HospitalManagementSystem.Services
{
    public record PrescriptionVerificationData(
        int PrescriptionId,
        string Uhid,
        DateTime IssuedAt,
        string Signature,
        string VerificationUrl,
        string QrSvg);

    public interface IPrescriptionSecurityService
    {
        string ComputeContentDigest(Prescription prescription);
        string GenerateSignature(int prescriptionId, string uhid, DateTime issuedAt, int doctorId = 0, string contentDigest = "");
        bool VerifySignature(int prescriptionId, string uhid, DateTime issuedAt, string signature, int doctorId = 0, string contentDigest = "");
        string GenerateQrSvg(string payload, int pixelsPerModule = 4);
        PrescriptionVerificationData GenerateVerificationData(Prescription prescription, string? baseUrl = null);
    }
}
