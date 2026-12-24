using HospitalManagementSystem.Models;
using HospitalManagementSystem.Services;

namespace HospitalManagementSystem.Tests;

public class PhiScrubberTests
{
    private readonly PhiScrubber _scrubber = new();

    private static Patient MakePatient(string? fullName, string uhid = "PT-202609-0001", string? emergencyContactName = null)
    {
        return new Patient
        {
            Id = 1,
            Uhid = uhid,
            FullName = fullName,
            EmergencyContactName = emergencyContactName,
            Gender = "Male",
            BloodGroup = "O+",
            DateOfBirth = new DateTime(1990, 1, 1)
        };
    }

    [Fact]
    public void Scrub_ReplacesPatientNameWithOpaqueTokenWithoutUhid()
    {
        var patient = MakePatient("Rahim Uddin");
        var result = _scrubber.Scrub($"Patient Rahim Uddin ({patient.Uhid}) presented with fever.", patient);

        Assert.DoesNotContain("Rahim", result.ScrubbedText);
        Assert.DoesNotContain("Uddin", result.ScrubbedText);
        Assert.DoesNotContain(patient.Uhid, result.ScrubbedText);
        Assert.Contains("[PATIENT]", result.ScrubbedText);
        Assert.Contains("[MRN-REDACTED]", result.ScrubbedText);
    }

    [Fact]
    public void Scrub_ReplacesEmergencyContactNameWithOpaqueToken()
    {
        var patient = MakePatient("Rahim Uddin", emergencyContactName: "Karim Uddin");
        var result = _scrubber.Scrub("Contact Karim Uddin was notified.", patient);

        Assert.DoesNotContain("Karim", result.ScrubbedText);
        Assert.DoesNotContain(patient.Uhid, result.ScrubbedText);
        Assert.Contains("[EMERGENCY_CONTACT]", result.ScrubbedText);
    }

    [Fact]
    public void Scrub_RedactsPhoneNumbers_Emails_AndNids()
    {
        var patient = MakePatient("Rahim Uddin");
        var result = _scrubber.Scrub(
            "Call +880-1712-345678 or 01712-345678 or 01712345678. Email rahim@example.com. NID 19902691234567890.",
            patient);

        Assert.DoesNotContain("01712345678", result.ScrubbedText);
        Assert.DoesNotContain("1712-345678", result.ScrubbedText);
        Assert.DoesNotContain("rahim@example.com", result.ScrubbedText);
        Assert.DoesNotContain("19902691234567890", result.ScrubbedText);
        Assert.Contains("[phone-redacted]", result.ScrubbedText);
        Assert.Contains("[email-redacted]", result.ScrubbedText);
        Assert.Contains("[id-redacted]", result.ScrubbedText);
    }

    [Fact]
    public void Scrub_IsCaseInsensitiveForPatientNameAndPartialTokens()
    {
        var patient = MakePatient("Rahim Uddin");
        var result = _scrubber.Scrub("patient RAHIM UDDIN and Mr. Rahim were seen today.", patient);

        Assert.DoesNotContain("RAHIM", result.ScrubbedText, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("UDDIN", result.ScrubbedText, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Rehydrate_ReversesTheSubstitutionExactly()
    {
        var patient = MakePatient("Rahim Uddin", emergencyContactName: "Karim Ahmed");
        var original = "Patient Rahim Uddin was seen; contact Karim Ahmed was informed.";

        var scrubResult = _scrubber.Scrub(original, patient);
        var rehydrated = _scrubber.Rehydrate(scrubResult.ScrubbedText, scrubResult.Map);

        Assert.Equal(original, rehydrated);
    }

    [Fact]
    public void Scrub_DoesNotThrowOrPseudonymizeWhenChildPatientHasNoFullName()
    {
        var patient = MakePatient(fullName: null, emergencyContactName: "Fatema Begum");
        patient.IsChild = true;
        patient.GuardianPatient = MakePatient("Rahim Guardian", uhid: "PT-G-1");

        var result = _scrubber.Scrub("The baby is stable. Father Rahim Guardian waited outside.", patient);

        Assert.DoesNotContain("[PATIENT]", result.ScrubbedText);
        Assert.DoesNotContain("Rahim Guardian", result.ScrubbedText);
        Assert.Contains("[GUARDIAN]", result.ScrubbedText);
    }

    [Fact]
    public void Scrub_DoesNotCorruptUnrelatedWordsSharingThePatientsNameAsASubstring()
    {
        var patient = MakePatient("Ali", uhid: "PT-202609-0002");
        var result = _scrubber.Scrub("Ali was seen. Alia Rahman, a different person, was not.", patient);

        Assert.Contains("Alia Rahman", result.ScrubbedText);
        Assert.Contains("[PATIENT]", result.ScrubbedText);
    }
}
