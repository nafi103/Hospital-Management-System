using HospitalManagementSystem.Models;
using HospitalManagementSystem.Services;

namespace HospitalManagementSystem.Tests;

public class PrescriptionSafetyCheckerTests
{
    private static readonly MedicineInfo Napa = new(1, "Napa 500mg", "Paracetamol", "500mg", 1000);
    private static readonly MedicineInfo Ace = new(2, "Ace 500mg", "Paracetamol", "500mg", 1500);
    private static readonly MedicineInfo Zithromax = new(3, "Zithromax 500mg", "Azithromycin", "500mg", 50);
    private static readonly MedicineInfo Azithral = new(4, "Azithral 500mg", "Azithromycin", "500mg", 300);
    private static readonly MedicineInfo Zmax = new(5, "Zmax 500mg", "Azithromycin", "500mg", 0);
    private static readonly MedicineInfo Seclo = new(6, "Seclo 20mg", "Omeprazole", "20mg", 600);

    private static readonly List<MedicineInfo> Formulary = new() { Napa, Ace, Zithromax, Azithral, Zmax, Seclo };

    private static List<SafetyWarning> CheckNoAllergiesNoChild(params SafetyCheckItem[] items) =>
        PrescriptionSafetyChecker.Check(patientIsChild: false, allergies: [], items: items, allMedicines: Formulary);

    [Fact]
    public void SingleItem_NoIssues_RaisesNoWarnings()
    {
        var warnings = CheckNoAllergiesNoChild(new SafetyCheckItem(Napa.Id, 10, DoseUnit.Tablet));
        Assert.Empty(warnings);
    }

    [Fact]
    public void TwoItemsSameGeneric_RaisesDuplicateTherapyWarning()
    {
        var warnings = CheckNoAllergiesNoChild(
            new SafetyCheckItem(Napa.Id, 10, DoseUnit.Tablet),
            new SafetyCheckItem(Ace.Id, 10, DoseUnit.Tablet));

        var warning = Assert.Single(warnings);
        Assert.Equal("Duplicate Therapy", warning.Category);
        Assert.Equal(SafetyWarningSeverity.Warning, warning.Severity);
        Assert.Contains("Paracetamol", warning.Message);
    }

    [Fact]
    public void ThreeItemsSameGeneric_StillRaisesOnlyOneDuplicateWarning()
    {
        var warnings = PrescriptionSafetyChecker.Check(
            patientIsChild: false,
            allergies: [],
            items: [
                new SafetyCheckItem(Zithromax.Id, 6, DoseUnit.Tablet),
                new SafetyCheckItem(Azithral.Id, 6, DoseUnit.Tablet),
                new SafetyCheckItem(Zmax.Id, 6, DoseUnit.Tablet)
            ],
            allMedicines: Formulary);

        Assert.Single(warnings, w => w.Category == "Duplicate Therapy");
    }

    [Fact]
    public void ItemMatchingPatientAllergyGeneric_RaisesCriticalAllergyConflict()
    {
        var allergies = new List<SafetyCheckAllergy> { new("Paracetamol", "Paracetamol", AllergySeverity.Mild) };
        var warnings = PrescriptionSafetyChecker.Check(
            patientIsChild: false, allergies: allergies,
            items: [new SafetyCheckItem(Napa.Id, 10, DoseUnit.Tablet)],
            allMedicines: Formulary);

        var warning = Assert.Single(warnings);
        Assert.Equal("Allergy Conflict", warning.Category);
        Assert.Equal(SafetyWarningSeverity.Critical, warning.Severity);
    }

    [Fact]
    public void AllergyWithNoAllergenGenericName_NeverMatchesAnyItem()
    {
        // Mirrors a real seeded case: Karim's Penicillin allergy has no matching formulary
        // generic, so AllergenGenericName is null and must never accidentally match.
        var allergies = new List<SafetyCheckAllergy> { new("Penicillin", null, AllergySeverity.Moderate) };
        var warnings = PrescriptionSafetyChecker.Check(
            patientIsChild: false, allergies: allergies,
            items: [new SafetyCheckItem(Napa.Id, 10, DoseUnit.Tablet)],
            allMedicines: Formulary);

        Assert.Empty(warnings);
    }

    [Fact]
    public void AllergyMatch_IsCaseInsensitive()
    {
        var allergies = new List<SafetyCheckAllergy> { new("azithromycin", "AZITHROMYCIN", AllergySeverity.Severe) };
        var warnings = PrescriptionSafetyChecker.Check(
            patientIsChild: false, allergies: allergies,
            items: [new SafetyCheckItem(Zithromax.Id, 6, DoseUnit.Tablet)],
            allMedicines: Formulary);

        Assert.Contains(warnings, w => w.Category == "Allergy Conflict");
    }

    [Fact]
    public void RequestedQuantityWithinStock_RaisesNoStockWarning()
    {
        var warnings = CheckNoAllergiesNoChild(new SafetyCheckItem(Zithromax.Id, 6, DoseUnit.Tablet));
        Assert.Empty(warnings);
    }

    [Fact]
    public void RequestedQuantityExceedsStock_RaisesWarningWithAlternatives()
    {
        // Zmax has zero stock; Zithromax and Azithral share its generic and are both
        // in stock, so both should be offered.
        var warnings = CheckNoAllergiesNoChild(new SafetyCheckItem(Zmax.Id, 1, DoseUnit.Tablet));

        var warning = Assert.Single(warnings);
        Assert.Equal("Insufficient Stock", warning.Category);
        Assert.Contains("Zithromax", warning.Message);
        Assert.Contains("Azithral", warning.Message);
    }

    [Fact]
    public void RequestedQuantityExceedsStock_NoAlternativeAvailable_SaysSo()
    {
        var isolated = new List<MedicineInfo> { Zmax }; // no in-stock sibling in this formulary
        var warnings = PrescriptionSafetyChecker.Check(
            patientIsChild: false, allergies: [],
            items: [new SafetyCheckItem(Zmax.Id, 1, DoseUnit.Tablet)],
            allMedicines: isolated);

        var warning = Assert.Single(warnings);
        Assert.Contains("No in-stock alternative", warning.Message);
    }

    [Fact]
    public void AdultTabletFor500mg_ForChildPatient_RaisesPediatricWarning()
    {
        var warnings = PrescriptionSafetyChecker.Check(
            patientIsChild: true, allergies: [],
            items: [new SafetyCheckItem(Ace.Id, 1, DoseUnit.Tablet)],
            allMedicines: Formulary);

        var warning = Assert.Single(warnings);
        Assert.Equal("Pediatric Dose", warning.Category);
    }

    [Fact]
    public void SameItem_ForAdultPatient_RaisesNoPediatricWarning()
    {
        var warnings = PrescriptionSafetyChecker.Check(
            patientIsChild: false, allergies: [],
            items: [new SafetyCheckItem(Ace.Id, 1, DoseUnit.Tablet)],
            allMedicines: Formulary);

        Assert.DoesNotContain(warnings, w => w.Category == "Pediatric Dose");
    }

    [Fact]
    public void LowerStrengthTablet_ForChildPatient_RaisesNoPediatricWarning()
    {
        var seclo = Seclo with { }; // 20mg, below the 500mg heuristic threshold
        var warnings = PrescriptionSafetyChecker.Check(
            patientIsChild: true, allergies: [],
            items: [new SafetyCheckItem(seclo.Id, 1, DoseUnit.Tablet)],
            allMedicines: Formulary);

        Assert.Empty(warnings);
    }

    [Fact]
    public void AdultStrengthLiquidForm_ForChildPatient_RaisesNoPediatricWarning()
    {
        // The heuristic only applies to solid oral forms (Tablet/Capsule) - a syrup at the
        // same nominal strength is dosed by volume, not by whole units, so it's out of scope.
        var syrup = Ace with { Id = 99, StockQuantity = 100 };
        var warnings = PrescriptionSafetyChecker.Check(
            patientIsChild: true, allergies: [],
            items: [new SafetyCheckItem(syrup.Id, 1, DoseUnit.Ml)],
            allMedicines: [syrup]);

        Assert.Empty(warnings);
    }

    [Fact]
    public void MizanurRahmanScenario_NapaAndAceTogether_RaisesDuplicateAndOneAllergyWarningPerItem()
    {
        // The exact seeded demo scenario: Mizanur Rahman is allergic to Paracetamol, and
        // prescribing both Napa and Ace together is also duplicate therapy - one submission,
        // three warnings: one duplicate-therapy warning, plus one allergy-conflict warning
        // for each of the two Paracetamol items (each names its own drug).
        var allergies = new List<SafetyCheckAllergy> { new("Paracetamol", "Paracetamol", AllergySeverity.Mild) };
        var warnings = PrescriptionSafetyChecker.Check(
            patientIsChild: false, allergies: allergies,
            items: [
                new SafetyCheckItem(Napa.Id, 10, DoseUnit.Tablet),
                new SafetyCheckItem(Ace.Id, 10, DoseUnit.Tablet)
            ],
            allMedicines: Formulary);

        Assert.Equal(3, warnings.Count);
        Assert.Single(warnings, w => w.Category == "Duplicate Therapy");
        var allergyWarnings = warnings.Where(w => w.Category == "Allergy Conflict").ToList();
        Assert.Equal(2, allergyWarnings.Count);
        Assert.All(allergyWarnings, w => Assert.Equal(SafetyWarningSeverity.Critical, w.Severity));
        Assert.Contains(allergyWarnings, w => w.Message.Contains("Napa"));
        Assert.Contains(allergyWarnings, w => w.Message.Contains("Ace"));
    }

    [Fact]
    public void UnknownMedicineId_IsIgnoredRatherThanThrowing()
    {
        var exception = Record.Exception(() => CheckNoAllergiesNoChild(new SafetyCheckItem(9999, 1, DoseUnit.Tablet)));
        Assert.Null(exception);
    }

    [Fact]
    public void NewItem_DuplicatesActiveDispensedMedication_RaisesDuplicateTherapyWarning()
    {
        var activeMeds = new List<ActiveMedicationInfo>
        {
            new(Ace.Id, Ace.Name, Ace.GenericName, DateTime.UtcNow.AddDays(-2), 7, 101)
        };

        var warnings = PrescriptionSafetyChecker.Check(
            patientIsChild: false,
            allergies: [],
            items: [new SafetyCheckItem(Napa.Id, 10, DoseUnit.Tablet)],
            allMedicines: Formulary,
            activeMedications: activeMeds);

        var warning = Assert.Single(warnings);
        Assert.Equal("Duplicate Therapy", warning.Category);
        Assert.Equal(SafetyWarningSeverity.Warning, warning.Severity);
        Assert.Contains("Paracetamol", warning.Message);
        Assert.Contains("Prescription #101", warning.Message);
        Assert.Contains(Ace.Name, warning.Message);
        Assert.Contains(Napa.Name, warning.Message);
    }

    [Fact]
    public void NewItem_DifferentGenericFromActiveMedication_RaisesNoDuplicateWarning()
    {
        var activeMeds = new List<ActiveMedicationInfo>
        {
            new(Seclo.Id, Seclo.Name, Seclo.GenericName, DateTime.UtcNow.AddDays(-2), 14, 102)
        };

        var warnings = PrescriptionSafetyChecker.Check(
            patientIsChild: false,
            allergies: [],
            items: [new SafetyCheckItem(Napa.Id, 10, DoseUnit.Tablet)],
            allMedicines: Formulary,
            activeMedications: activeMeds);

        Assert.Empty(warnings);
    }

    [Fact]
    public void ActiveMedication_ConflictsWithPatientAllergy_RaisesAllergyConflict()
    {
        var allergies = new List<SafetyCheckAllergy> { new("Paracetamol", "Paracetamol", AllergySeverity.Severe) };
        var activeMeds = new List<ActiveMedicationInfo>
        {
            new(Ace.Id, Ace.Name, Ace.GenericName, DateTime.UtcNow.AddDays(-1), 7, 103)
        };

        var warnings = PrescriptionSafetyChecker.Check(
            patientIsChild: false,
            allergies: allergies,
            items: [new SafetyCheckItem(Seclo.Id, 14, DoseUnit.Capsule)],
            allMedicines: Formulary,
            activeMedications: activeMeds);

        var warning = Assert.Single(warnings);
        Assert.Equal("Allergy Conflict", warning.Category);
        Assert.Equal(SafetyWarningSeverity.Critical, warning.Severity);
        Assert.Contains("Ace 500mg", warning.Message);
        Assert.Contains("Prescription #103", warning.Message);
    }

    [Fact]
    public void AllergyConflict_FreeTextSubstanceFallback_MatchesGenericOrBrand()
    {
        var allergies = new List<SafetyCheckAllergy> { new("Omeprazole", null, AllergySeverity.Severe) };
        var warnings = PrescriptionSafetyChecker.Check(
            patientIsChild: false,
            allergies: allergies,
            items: [new SafetyCheckItem(Seclo.Id, 14, DoseUnit.Capsule)],
            allMedicines: Formulary);

        var warning = Assert.Single(warnings);
        Assert.Equal("Allergy Conflict", warning.Category);
        Assert.Equal(SafetyWarningSeverity.Critical, warning.Severity);
        Assert.Contains("Seclo", warning.Message);
    }

    [Fact]
    public void AtcGraph_PenicillinAllergy_CrossReactsWithAmoxicillinViaBetaLactamParent()
    {
        var amoxicillin = new MedicineInfo(10, "Moxacil 500mg", "Amoxicillin", "500mg", 100);
        var formulary = new List<MedicineInfo> { amoxicillin };
        var allergies = new List<SafetyCheckAllergy> { new("Penicillin", null, AllergySeverity.Severe) };

        var warnings = PrescriptionSafetyChecker.Check(
            patientIsChild: false,
            allergies: allergies,
            items: [new SafetyCheckItem(amoxicillin.Id, 10, DoseUnit.Capsule)],
            allMedicines: formulary);

        var warning = Assert.Single(warnings);
        Assert.Equal("Allergy Conflict", warning.Category);
        Assert.Equal(SafetyWarningSeverity.Critical, warning.Severity);
        Assert.Contains("Moxacil 500mg", warning.Message);
    }

    [Fact]
    public void AtcGraph_DdiMatrix_WarfarinAndIbuprofen_TriggersSevereBleedingCriticalWarning()
    {
        var warfarin = new MedicineInfo(20, "Coumadin 5mg", "Warfarin", "5mg", 100);
        var ibuprofen = new MedicineInfo(21, "Brufen 400mg", "Ibuprofen", "400mg", 100);
        var formulary = new List<MedicineInfo> { warfarin, ibuprofen };

        var warnings = PrescriptionSafetyChecker.Check(
            patientIsChild: false,
            allergies: [],
            items: [
                new SafetyCheckItem(warfarin.Id, 30, DoseUnit.Tablet),
                new SafetyCheckItem(ibuprofen.Id, 10, DoseUnit.Tablet)
            ],
            allMedicines: formulary);

        var ddiWarning = Assert.Single(warnings, w => w.Category == "Drug-Drug Interaction");
        Assert.Equal(SafetyWarningSeverity.Critical, ddiWarning.Severity);
        Assert.Contains("Severe Bleeding Risk", ddiWarning.Message);
        Assert.Contains("Warfarin", ddiWarning.Message);
        Assert.Contains("Ibuprofen", ddiWarning.Message);
    }

    [Fact]
    public void AtcGraph_DdiMatrix_ActiveSildenafil_NewNitroglycerin_TriggersCriticalHypotensionWarning()
    {
        var nitroglycerin = new MedicineInfo(30, "Nitrostat 0.4mg", "Nitroglycerin", "0.4mg", 100);
        var sildenafil = new MedicineInfo(31, "Viagra 50mg", "Sildenafil", "50mg", 50);
        var formulary = new List<MedicineInfo> { nitroglycerin, sildenafil };

        var activeMeds = new List<ActiveMedicationInfo>
        {
            new(sildenafil.Id, sildenafil.Name, sildenafil.GenericName, DateTime.UtcNow.AddDays(-2), 30, 201)
        };

        var warnings = PrescriptionSafetyChecker.Check(
            patientIsChild: false,
            allergies: [],
            items: [new SafetyCheckItem(nitroglycerin.Id, 1, DoseUnit.Tablet)],
            allMedicines: formulary,
            activeMedications: activeMeds);

        var ddiWarning = Assert.Single(warnings, w => w.Category == "Drug-Drug Interaction");
        Assert.Equal(SafetyWarningSeverity.Critical, ddiWarning.Severity);
        Assert.Contains("Hypotension", ddiWarning.Message);
        Assert.Contains("Prescription #201", ddiWarning.Message);
    }

    [Fact]
    public void AtcGraph_DdiMatrix_RaasAndPotassiumSparing_TriggersCriticalHyperkalemiaWarning()
    {
        var losartan = new MedicineInfo(40, "Cozaar 50mg", "Losartan", "50mg", 100);
        var spironolactone = new MedicineInfo(41, "Aldactone 25mg", "Spironolactone", "25mg", 100);
        var formulary = new List<MedicineInfo> { losartan, spironolactone };

        var warnings = PrescriptionSafetyChecker.Check(
            patientIsChild: false,
            allergies: [],
            items: [
                new SafetyCheckItem(losartan.Id, 30, DoseUnit.Tablet),
                new SafetyCheckItem(spironolactone.Id, 30, DoseUnit.Tablet)
            ],
            allMedicines: formulary);

        var ddiWarning = Assert.Single(warnings, w => w.Category == "Drug-Drug Interaction");
        Assert.Equal(SafetyWarningSeverity.Critical, ddiWarning.Severity);
        Assert.Contains("Hyperkalemia", ddiWarning.Message);
    }

    [Fact]
    public void AtcGraph_LosartanPotassium_DoesNotSelfCollideAsPotassiumSupplement()
    {
        var losartanK = new MedicineInfo(50, "Losart 50mg", "Losartan Potassium", "50mg", 100);
        var nodes = AtcClassificationGraph.FindNodes(losartanK.GenericName);
        Assert.DoesNotContain(nodes, n => n.Code == "A12BA01");
        Assert.Contains(nodes, n => n.Code == "C09CA01");
    }

    [Fact]
    public void AtcGraph_CombinationDrug_MultiIngredientDetectsSerotoninSyndrome()
    {
        var combo = new MedicineInfo(60, "Ultracet", "Paracetamol + Tramadol", "325mg", 100);
        var sertraline = new MedicineInfo(61, "Zoloft 50mg", "Sertraline", "50mg", 100);

        var warnings = PrescriptionSafetyChecker.Check(
            patientIsChild: false,
            allergies: [],
            items: [
                new SafetyCheckItem(combo.Id, 10, DoseUnit.Tablet),
                new SafetyCheckItem(sertraline.Id, 30, DoseUnit.Tablet)
            ],
            allMedicines: [combo, sertraline]);

        var ddi = Assert.Single(warnings, w => w.Category == "Drug-Drug Interaction");
        Assert.Equal(SafetyWarningSeverity.Critical, ddi.Severity);
        Assert.Contains("Serotonin", ddi.Message);
    }

    [Fact]
    public void AtcGraph_NewCriticalDdis_WarfarinAndOpioidBenzodiazepine_AreDetected()
    {
        var warfarin = new MedicineInfo(70, "Coumadin 5mg", "Warfarin", "5mg", 100);
        var aspirin = new MedicineInfo(71, "Ecosprin 75mg", "Aspirin", "75mg", 100);
        var azithro = new MedicineInfo(72, "Zithromax 500mg", "Azithromycin", "500mg", 100);
        var cipro = new MedicineInfo(73, "Cipro 500mg", "Ciprofloxacin", "500mg", 100);
        var morphine = new MedicineInfo(74, "Morphine 10mg", "Morphine", "10mg", 100);
        var diazepam = new MedicineInfo(75, "Valium 5mg", "Diazepam", "5mg", 100);

        Assert.NotEmpty(AtcClassificationGraph.EvaluateInteraction(warfarin.Name, warfarin.GenericName, aspirin.Name, aspirin.GenericName));
        Assert.NotEmpty(AtcClassificationGraph.EvaluateInteraction(warfarin.Name, warfarin.GenericName, azithro.Name, azithro.GenericName));
        Assert.NotEmpty(AtcClassificationGraph.EvaluateInteraction(warfarin.Name, warfarin.GenericName, cipro.Name, cipro.GenericName));

        var opioidBenzo = AtcClassificationGraph.EvaluateInteraction(morphine.Name, morphine.GenericName, diazepam.Name, diazepam.GenericName).ToList();
        var critical = Assert.Single(opioidBenzo);
        Assert.Equal(SafetyWarningSeverity.Critical, critical.Severity);
        Assert.Contains("Respiratory Depression", critical.Message);
    }

    [Fact]
    public void PediatricStrength_ParsesGramsAndDecimalsCorrectly()
    {
        // 1g == 1000mg (adult strength -> must warn for child)
        var gramMed = new MedicineInfo(80, "Amox 1g", "Amoxicillin", "1g", 100);
        var gramWarnings = PrescriptionSafetyChecker.Check(
            patientIsChild: true,
            allergies: [],
            items: [new SafetyCheckItem(gramMed.Id, 10, DoseUnit.Tablet)],
            allMedicines: [gramMed]);
        Assert.Contains(gramWarnings, w => w.Category == "Pediatric Dose");

        // 0.25mg Digoxin is < 5mg threshold (must not throw; parses decimal cleanly)
        var decimalDigoxin = new MedicineInfo(81, "Digoxin 0.25mg", "Digoxin", "0.25mg", 100);
        var decWarnings = PrescriptionSafetyChecker.Check(
            patientIsChild: true,
            allergies: [],
            items: [new SafetyCheckItem(decimalDigoxin.Id, 10, DoseUnit.Tablet)],
            allMedicines: [decimalDigoxin]);
        Assert.DoesNotContain(decWarnings, w => w.Category == "Pediatric Dose");

        // 500000mcg == 500mg (must warn for child)
        var mcgMed = new MedicineInfo(82, "TestMed", "Paracetamol", "500000mcg", 100);
        var mcgWarnings = PrescriptionSafetyChecker.Check(
            patientIsChild: true,
            allergies: [],
            items: [new SafetyCheckItem(mcgMed.Id, 10, DoseUnit.Tablet)],
            allMedicines: [mcgMed]);
        Assert.Contains(mcgWarnings, w => w.Category == "Pediatric Dose");
    }

    [Fact]
    public void AllergyConflict_WordBoundaryPreventsSubstringFalsePositive()
    {
        var allergies = new List<SafetyCheckAllergy> { new("Ace", null, AllergySeverity.Severe) };
        var paracetamol = new MedicineInfo(90, "Acetaminophen 500mg", "Paracetamol", "500mg", 100);

        var warnings = PrescriptionSafetyChecker.Check(
            patientIsChild: false,
            allergies: allergies,
            items: [new SafetyCheckItem(paracetamol.Id, 10, DoseUnit.Tablet)],
            allMedicines: [paracetamol]);

        Assert.DoesNotContain(warnings, w => w.Category == "Allergy Conflict");
    }
}

