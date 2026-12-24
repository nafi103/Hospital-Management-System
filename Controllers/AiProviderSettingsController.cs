using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using HospitalManagementSystem.Models;
using HospitalManagementSystem.Services;
using HospitalManagementSystem.Services.Providers;

namespace HospitalManagementSystem.Controllers
{
    public class AiProviderRow
    {
        public AiProviderType Provider { get; set; }
        public int? Id { get; set; }
        public bool IsConfigured => Id.HasValue;
        public string ModelId { get; set; } = string.Empty;
        public bool IsEnabled { get; set; }
        public int Priority { get; set; }
    }

    [Authorize(Roles = "Admin")]
    public class AiProviderSettingsController : Controller
    {
        private static readonly Regex ValidModelIdRegex = new(@"^[a-zA-Z0-9][a-zA-Z0-9._:/-]{1,127}$", RegexOptions.Compiled);

        // Suggested defaults shown as placeholder text when a provider has never been
        // configured - purely a UI convenience, not read anywhere else.
        private static readonly Dictionary<AiProviderType, string> DefaultModelSuggestion = new()
        {
            [AiProviderType.Gemini] = "gemini-3.8-flash",
            [AiProviderType.Groq] = "openai/gpt-oss-20b",
            [AiProviderType.Anthropic] = "claude-opus-5"
        };

        private readonly ApplicationDbContext _context;
        private readonly ApiKeyProtector _protector;
        private readonly IEnumerable<IAiTextProvider> _providers;

        public AiProviderSettingsController(
            ApplicationDbContext context,
            ApiKeyProtector protector,
            IEnumerable<IAiTextProvider> providers)
        {
            _context = context;
            _protector = protector;
            _providers = providers;
        }

        private int? CurrentUserId()
        {
            var claim = User.Claims.FirstOrDefault(c => c.Type == "UserId")?.Value;
            return int.TryParse(claim, out int id) ? id : null;
        }

        public async Task<IActionResult> Index()
        {
            var settings = await _context.AiProviderSettings.OrderBy(s => s.Priority).ToListAsync();

            var rows = settings.Select(s => new AiProviderRow
            {
                Provider = s.Provider,
                Id = s.Id,
                ModelId = s.ModelId,
                IsEnabled = s.IsEnabled,
                Priority = s.Priority
            }).ToList();

            foreach (AiProviderType type in Enum.GetValues<AiProviderType>())
            {
                if (rows.All(r => r.Provider != type))
                {
                    rows.Add(new AiProviderRow { Provider = type, ModelId = DefaultModelSuggestion[type] });
                }
            }

            ViewBag.DefaultModelSuggestion = DefaultModelSuggestion;
            return View(rows);
        }

        // POST: AiProviderSettings/Save
        // apiKey blank + already configured => keep the existing encrypted key, only
        // update model/enabled. apiKey filled => replace it. A brand-new provider is
        // appended after the current lowest priority (tried last by default).
        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> Save(AiProviderType provider, string? apiKey, string modelId, bool isEnabled)
        {
            if (string.IsNullOrWhiteSpace(modelId) || !ValidModelIdRegex.IsMatch(modelId.Trim()))
            {
                TempData["ErrorMessage"] = "Invalid model id format. Use letters, digits, dots, slashes, colons, or hyphens only.";
                return RedirectToAction(nameof(Index));
            }

            var existing = await _context.AiProviderSettings.FirstOrDefaultAsync(s => s.Provider == provider);
            var userId = CurrentUserId();
            var now = DateTime.UtcNow;

            string? keyToUse = !string.IsNullOrWhiteSpace(apiKey) ? apiKey.Trim() : null;

            if (existing == null && string.IsNullOrWhiteSpace(keyToUse))
            {
                TempData["ErrorMessage"] = "An API key is required to add a new provider.";
                return RedirectToAction(nameof(Index));
            }

            // Only decrypt the stored key when actually needed (saving as enabled without providing a new key).
            // Allows admins to disable or rotate a corrupted/undecryptable key safely.
            if (isEnabled && string.IsNullOrWhiteSpace(keyToUse) && existing != null)
            {
                try
                {
                    keyToUse = _protector.Unprotect(existing.EncryptedApiKey);
                }
                catch (CryptographicException)
                {
                    TempData["ErrorMessage"] = $"Stored API key for {provider} could not be decrypted with the current DataProtection keyring. Please enter a fresh API key (or disable this provider).";
                    return RedirectToAction(nameof(Index));
                }
            }

            // Pre-flight connectivity check if the provider is being saved as enabled
            if (isEnabled && !string.IsNullOrWhiteSpace(keyToUse))
            {
                var providerImpl = _providers.FirstOrDefault(p => p.Type == provider);
                if (providerImpl != null)
                {
                    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                    var (success, errorMsg) = await providerImpl.PingAsync(keyToUse, modelId.Trim(), cts.Token);
                    if (!success)
                    {
                        TempData["ErrorMessage"] = $"Pre-flight connectivity check failed for {provider} (model: {modelId.Trim()}): {errorMsg}";
                        return RedirectToAction(nameof(Index));
                    }
                }
            }

            if (existing == null)
            {
                var maxPriority = await _context.AiProviderSettings.Select(s => (int?)s.Priority).MaxAsync() ?? -1;
                _context.AiProviderSettings.Add(new AiProviderSetting
                {
                    Provider = provider,
                    EncryptedApiKey = _protector.Protect(keyToUse!),
                    ModelId = modelId.Trim(),
                    IsEnabled = isEnabled,
                    Priority = maxPriority + 1,
                    UpdatedById = userId,
                    CreatedAt = now,
                    UpdatedAt = now
                });
                TempData["SuccessMessage"] = $"{provider} verified and added successfully.";
            }
            else
            {
                if (!string.IsNullOrWhiteSpace(apiKey))
                {
                    existing.EncryptedApiKey = _protector.Protect(keyToUse!);
                }
                existing.ModelId = modelId.Trim();
                existing.IsEnabled = isEnabled;
                existing.UpdatedById = userId;
                existing.UpdatedAt = now;
                TempData["SuccessMessage"] = isEnabled
                    ? $"{provider} verified and updated successfully."
                    : $"{provider} updated (disabled).";
            }

            await _context.SaveChangesAsync();
            return RedirectToAction(nameof(Index));
        }

        // POST: AiProviderSettings/Test
        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> Test(AiProviderType provider, string? apiKey, string modelId)
        {
            if (string.IsNullOrWhiteSpace(modelId) || !ValidModelIdRegex.IsMatch(modelId.Trim()))
            {
                TempData["ErrorMessage"] = "Invalid model id format.";
                return RedirectToAction(nameof(Index));
            }

            var existing = await _context.AiProviderSettings.FirstOrDefaultAsync(s => s.Provider == provider);
            string? keyToTest = !string.IsNullOrWhiteSpace(apiKey) ? apiKey.Trim() : null;
            if (string.IsNullOrWhiteSpace(keyToTest) && existing != null)
            {
                try
                {
                    keyToTest = _protector.Unprotect(existing.EncryptedApiKey);
                }
                catch (CryptographicException)
                {
                    TempData["ErrorMessage"] = $"Stored API key for {provider} could not be decrypted. Please enter a new API key to replace it.";
                    return RedirectToAction(nameof(Index));
                }
            }

            if (string.IsNullOrWhiteSpace(keyToTest))
            {
                TempData["ErrorMessage"] = $"Cannot test {provider}: no API key provided or configured.";
                return RedirectToAction(nameof(Index));
            }

            var providerImpl = _providers.FirstOrDefault(p => p.Type == provider);
            if (providerImpl == null)
            {
                TempData["ErrorMessage"] = $"Provider implementation for {provider} not found.";
                return RedirectToAction(nameof(Index));
            }

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var (success, errorMsg) = await providerImpl.PingAsync(keyToTest, modelId.Trim(), cts.Token);

            if (success)
            {
                TempData["SuccessMessage"] = $"Connectivity to {provider} (model: {modelId.Trim()}) verified successfully!";
            }
            else
            {
                TempData["ErrorMessage"] = $"Connectivity test failed for {provider}: {errorMsg}";
            }

            return RedirectToAction(nameof(Index));
        }

        // POST: AiProviderSettings/Remove/5
        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> Remove(int id)
        {
            var setting = await _context.AiProviderSettings.FindAsync(id);
            if (setting == null) return NotFound();

            _context.AiProviderSettings.Remove(setting);
            await _context.SaveChangesAsync();
            await NormalizePrioritiesAsync();

            TempData["SuccessMessage"] = $"{setting.Provider} removed.";
            return RedirectToAction(nameof(Index));
        }

        // POST: AiProviderSettings/MoveUp/5
        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> MoveUp(int id)
        {
            await SwapWithNeighborAsync(id, moveUp: true);
            return RedirectToAction(nameof(Index));
        }

        // POST: AiProviderSettings/MoveDown/5
        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> MoveDown(int id)
        {
            await SwapWithNeighborAsync(id, moveUp: false);
            return RedirectToAction(nameof(Index));
        }

        private async Task SwapWithNeighborAsync(int id, bool moveUp)
        {
            await using var transaction = await _context.Database.BeginTransactionAsync();
            var ordered = await _context.AiProviderSettings.OrderBy(s => s.Priority).ToListAsync();
            var index = ordered.FindIndex(s => s.Id == id);
            if (index < 0)
            {
                await transaction.RollbackAsync();
                return;
            }

            var neighborIndex = moveUp ? index - 1 : index + 1;
            if (neighborIndex < 0 || neighborIndex >= ordered.Count)
            {
                await transaction.RollbackAsync();
                return;
            }

            (ordered[index].Priority, ordered[neighborIndex].Priority) = (ordered[neighborIndex].Priority, ordered[index].Priority);
            await _context.SaveChangesAsync();
            await transaction.CommitAsync();
        }

        // Closes any gap left by a removal so priorities stay a clean 0,1,2,... sequence.
        private async Task NormalizePrioritiesAsync()
        {
            await using var transaction = await _context.Database.BeginTransactionAsync();
            var ordered = await _context.AiProviderSettings.OrderBy(s => s.Priority).ToListAsync();
            for (var i = 0; i < ordered.Count; i++)
            {
                ordered[i].Priority = i;
            }
            await _context.SaveChangesAsync();
            await transaction.CommitAsync();
        }
    }
}
