using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using HospitalManagementSystem.Models;
using HospitalManagementSystem.Services;

namespace HospitalManagementSystem.Controllers
{
    [Authorize(Roles = "Admin,Pharmacist")]
    public class MedicinesController : Controller
    {
        private readonly ApplicationDbContext _context;
        private readonly IPharmacyDispenseService _pharmacyService;

        public MedicinesController(ApplicationDbContext context, IPharmacyDispenseService pharmacyService)
        {
            _context = context;
            _pharmacyService = pharmacyService;
        }

        // GET: Medicines
        public async Task<IActionResult> Index()
        {
            var medicines = await _context.Medicines.AsNoTracking().OrderBy(m => m.Name).ToListAsync();
            return View(medicines);
        }

        // GET: Medicines/Create
        public IActionResult Create()
        {
            return View();
        }

        // POST: Medicines/Create
        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> Create([Bind("Name,GenericName,Strength,TherapeuticClass,UnitPrice,StockQuantity")] Medicine medicine)
        {
            if (ModelState.IsValid)
            {
                medicine.CreatedAt = DateTime.UtcNow;
                medicine.UpdatedAt = DateTime.UtcNow;
                _context.Add(medicine);
                await _context.SaveChangesAsync();

                TempData["SuccessMessage"] = "Medicine added successfully.";
                return RedirectToAction(nameof(Index));
            }
            return View(medicine);
        }

        // GET: Medicines/Edit/5
        public async Task<IActionResult> Edit(int? id)
        {
            if (id == null) return NotFound();

            var medicine = await _context.Medicines.FindAsync(id);
            if (medicine == null) return NotFound();

            return View(medicine);
        }

        // POST: Medicines/Edit/5
        // StockQuantity is intentionally excluded from binding — stock changes flow
        // solely through FEFO batch intake/adjustment or dispensing so ledger & batches stay aligned.
        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> Edit(int id, [Bind("Id,Name,GenericName,Strength,TherapeuticClass,UnitPrice")] Medicine medicine)
        {
            if (id != medicine.Id) return NotFound();

            var tracked = await _context.Medicines.FindAsync(id);
            if (tracked == null) return NotFound();

            if (ModelState.IsValid)
            {
                try
                {
                    tracked.Name = medicine.Name;
                    tracked.GenericName = medicine.GenericName;
                    tracked.Strength = medicine.Strength;
                    tracked.TherapeuticClass = medicine.TherapeuticClass;
                    tracked.UnitPrice = medicine.UnitPrice;
                    tracked.UpdatedAt = DateTime.UtcNow;

                    await _context.SaveChangesAsync();
                    TempData["SuccessMessage"] = "Medicine updated successfully.";
                }
                catch (DbUpdateConcurrencyException)
                {
                    if (!MedicineExists(medicine.Id)) return NotFound();
                    else throw;
                }
                return RedirectToAction(nameof(Index));
            }
            medicine.StockQuantity = tracked.StockQuantity;
            return View(medicine);
        }

        // GET: Medicines/Batches/5
        public async Task<IActionResult> Batches(int? id)
        {
            if (id == null) return NotFound();

            var medicine = await _context.Medicines.FindAsync(id);
            if (medicine == null) return NotFound();

            var batches = await _context.MedicineBatches
                .Where(b => b.MedicineId == id.Value)
                .OrderBy(b => b.ExpiryDate)
                .ThenBy(b => b.Id)
                .ToListAsync();

            ViewBag.Medicine = medicine;
            return View(batches);
        }

        // POST: Medicines/ReceiveBatch
        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> ReceiveBatch(int medicineId, string batchNumber, DateTime expiryDate, int quantity)
        {
            var result = await _pharmacyService.ReceiveBatchAsync(medicineId, batchNumber, expiryDate, quantity);
            if (result.IsNotFound) return NotFound();

            if (result.Succeeded)
            {
                TempData["SuccessMessage"] = $"Batch '{result.Value!.BatchNumber}' received (+{quantity} units). Stock updated.";
            }
            else
            {
                TempData["ErrorMessage"] = result.ErrorMessage ?? "Unable to receive batch.";
            }

            return RedirectToAction(nameof(Batches), new { id = medicineId });
        }

        // POST: Medicines/AdjustBatch
        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> AdjustBatch(int batchId, int medicineId, int newQuantityRemaining, string reason)
        {
            var result = await _pharmacyService.AdjustBatchAsync(batchId, newQuantityRemaining, reason);
            if (result.IsNotFound) return NotFound();

            if (result.Succeeded)
            {
                TempData["SuccessMessage"] = $"Batch '{result.Value!.BatchNumber}' adjusted to {newQuantityRemaining} remaining units.";
            }
            else
            {
                TempData["ErrorMessage"] = result.ErrorMessage ?? "Unable to adjust batch.";
            }

            return RedirectToAction(nameof(Batches), new { id = medicineId });
        }

        // GET: Medicines/Delete/5
        public async Task<IActionResult> Delete(int? id)
        {
            if (id == null) return NotFound();

            var medicine = await _context.Medicines.FirstOrDefaultAsync(m => m.Id == id);
            if (medicine == null) return NotFound();

            var prescriptionCount = await _context.PrescriptionItems.CountAsync(pi => pi.MedicineId == id.Value);
            var batchCount = await _context.MedicineBatches.CountAsync(b => b.MedicineId == id.Value);
            ViewBag.PrescriptionCount = prescriptionCount;
            ViewBag.BatchCount = batchCount;
            ViewBag.IsReferenced = prescriptionCount > 0 || batchCount > 0;

            return View(medicine);
        }

        // POST: Medicines/Delete/5
        [HttpPost, ActionName("Delete")]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> DeleteConfirmed(int id)
        {
            var isReferenced = await _context.PrescriptionItems.AnyAsync(pi => pi.MedicineId == id);
            if (isReferenced)
            {
                TempData["ErrorMessage"] = "Cannot delete this medicine because it is referenced in historical patient prescriptions. Discontinue the medicine or set stock to 0 instead to maintain medical history.";
                return RedirectToAction(nameof(Index));
            }

            var hasBatches = await _context.MedicineBatches.AnyAsync(b => b.MedicineId == id);
            if (hasBatches)
            {
                TempData["ErrorMessage"] = "Cannot delete this medicine because inventory batches are attached to it. Adjust remaining batch quantities to 0 instead to preserve audit history.";
                return RedirectToAction(nameof(Index));
            }

            var medicine = await _context.Medicines.FindAsync(id);
            if (medicine != null)
            {
                try
                {
                    _context.Medicines.Remove(medicine);
                    await _context.SaveChangesAsync();
                    TempData["SuccessMessage"] = "Medicine deleted successfully.";
                }
                catch (DbUpdateException)
                {
                    TempData["ErrorMessage"] = "Cannot delete this medicine because existing clinical records depend on it.";
                }
            }
            return RedirectToAction(nameof(Index));
        }

        private bool MedicineExists(int id)
        {
            return _context.Medicines.Any(e => e.Id == id);
        }
    }
}
