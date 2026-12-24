using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using HospitalManagementSystem.Models;

namespace HospitalManagementSystem.Services
{
    public record ScrubResult(string ScrubbedText, IReadOnlyDictionary<string, string> Map);

    // Replaces identifying details with opaque per-request tokens before text leaves the
    // process for an external model call, and reverses the substitution on the way back.
    // Permanent identifiers (UHID/MRN, formatted phone numbers, NIDs, emails) are never
    // placed inside pseudonyms or sent to external providers.
    public class PhiScrubber
    {
        private static readonly Regex EmailPattern = new(
            @"\b[A-Za-z0-9._%+\-]+@[A-Za-z0-9.\-]+\.[A-Za-z]{2,}\b",
            RegexOptions.Compiled);

        // Bangladesh 13-digit or 17-digit National ID numbers (matched before phones)
        private static readonly Regex NidPattern = new(
            @"\b(?:\d{17}|\d{13})\b",
            RegexOptions.Compiled);

        // Matches local (01XXXXXXXXX), formatted (01712-345678 / 017 1234 5678 / 0171-234-5678),
        // international (+880-1712-345678 / +880 1712 345678), or bare 10-11 digit numbers.
        private static readonly Regex PhonePattern = new(
            @"(?<!\d)(?:\+?880[\s\-]?1[3-9](?:[\s\-]?\d){8}|01[3-9](?:[\s\-]?\d){8}|\d{10,11})(?!\d)",
            RegexOptions.Compiled);

        private static readonly HashSet<string> NameStopWords = new(StringComparer.OrdinalIgnoreCase)
        {
            "the", "and", "mrs", "miss", "baby", "child", "son", "daughter",
            "mother", "father", "wife", "husband", "patient", "doctor", "nurse",
            "contact", "family", "guardian", "mohammad", "muhammad"
        };

        public ScrubResult Scrub(string text, Patient patient)
        {
            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var scrubbed = text;

            // 1. One-way redaction of emails and permanent MRN/UHID strings
            scrubbed = EmailPattern.Replace(scrubbed, "[email-redacted]");
            if (!string.IsNullOrWhiteSpace(patient.Uhid))
            {
                scrubbed = ReplaceWholeWord(scrubbed, patient.Uhid.Trim(), "[MRN-REDACTED]");
            }

            // 2. Opaque token substitution for patient, emergency contact, and guardian names
            if (!string.IsNullOrWhiteSpace(patient.FullName))
            {
                const string pseudonym = "[PATIENT]";
                map[pseudonym] = patient.FullName;
                scrubbed = ScrubNameAndTokens(scrubbed, patient.FullName, pseudonym);
            }

            if (!string.IsNullOrWhiteSpace(patient.EmergencyContactName))
            {
                const string pseudonym = "[EMERGENCY_CONTACT]";
                map[pseudonym] = patient.EmergencyContactName;
                scrubbed = ScrubNameAndTokens(scrubbed, patient.EmergencyContactName, pseudonym);
            }

            var guardianName = patient.GuardianPatient?.FullName;
            if (!string.IsNullOrWhiteSpace(guardianName))
            {
                const string pseudonym = "[GUARDIAN]";
                map[pseudonym] = guardianName;
                scrubbed = ScrubNameAndTokens(scrubbed, guardianName, pseudonym);
            }

            // 3. One-way redaction of NIDs (13/17 digits) and formatted/raw phone numbers
            scrubbed = NidPattern.Replace(scrubbed, "[id-redacted]");
            scrubbed = PhonePattern.Replace(scrubbed, "[phone-redacted]");

            return new ScrubResult(scrubbed, map);
        }

        private static string ScrubNameAndTokens(string text, string fullName, string replacement)
        {
            var result = ReplaceWholeWord(text, fullName.Trim(), replacement);

            // Also scrub individual name parts (length >= 3, excluding common stop words)
            // so partial references like "Mr. Rahim" inside free-text notes don't leak.
            var tokens = fullName
                .Split(new[] { ' ', '-', '.', ',' }, StringSplitOptions.RemoveEmptyEntries)
                .Where(t => t.Length >= 3 && !NameStopWords.Contains(t))
                .Distinct(StringComparer.OrdinalIgnoreCase);

            foreach (var token in tokens)
            {
                result = ReplaceWholeWord(result, token, replacement);
            }

            return result;
        }

        // A plain string.Replace matches inside longer words - a patient named "Ali"
        // would corrupt the unrelated word "Alia" elsewhere in the same note. Word
        // boundaries confine the match to the whole name, not a substring of it.
        private static string ReplaceWholeWord(string text, string word, string replacement)
        {
            var pattern = $@"\b{Regex.Escape(word)}\b";
            return Regex.Replace(text, pattern, replacement, RegexOptions.IgnoreCase);
        }

        public string Rehydrate(string text, IReadOnlyDictionary<string, string> map)
        {
            foreach (var (pseudonym, real) in map.OrderByDescending(kv => kv.Key.Length))
            {
                text = text.Replace(pseudonym, real, StringComparison.OrdinalIgnoreCase);
            }
            return text;
        }
    }
}
