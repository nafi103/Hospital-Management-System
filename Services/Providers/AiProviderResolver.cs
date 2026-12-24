using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using HospitalManagementSystem.Models;

namespace HospitalManagementSystem.Services.Providers
{
    public record ResolvedProvider(IAiTextProvider Provider, string ApiKey, string ModelId);

    // Replaces the old hardcoded "try Gemini then Groq" chain: reads enabled
    // AiProviderSetting rows in admin-assigned priority order and pairs each with its
    // IAiTextProvider implementation. Adding a new vendor is: implement IAiTextProvider,
    // register it in DI, done - no other code branches on provider type.
    public class AiProviderResolver
    {
        private readonly ApplicationDbContext _context;
        private readonly ApiKeyProtector _protector;
        private readonly IEnumerable<IAiTextProvider> _providers;
        private readonly ILogger<AiProviderResolver> _logger;

        public AiProviderResolver(
            ApplicationDbContext context,
            ApiKeyProtector protector,
            IEnumerable<IAiTextProvider> providers,
            ILogger<AiProviderResolver> logger)
        {
            _context = context;
            _protector = protector;
            _providers = providers;
            _logger = logger;
        }

        public async Task<List<ResolvedProvider>> GetOrderedProvidersAsync(CancellationToken ct)
        {
            var settings = await _context.AiProviderSettings
                .Where(s => s.IsEnabled)
                .OrderBy(s => s.Priority)
                .ToListAsync(ct);

            var resolved = new List<ResolvedProvider>();
            foreach (var setting in settings)
            {
                var impl = _providers.FirstOrDefault(p => p.Type == setting.Provider);
                if (impl == null || string.IsNullOrEmpty(setting.EncryptedApiKey))
                {
                    continue;
                }

                string apiKey;
                try
                {
                    apiKey = _protector.Unprotect(setting.EncryptedApiKey);
                }
                catch (CryptographicException ex)
                {
                    // Do not break the whole failover chain if one provider's encrypted key
                    // can no longer be decrypted (e.g., rotated DataProtection keys).
                    _logger.LogError(ex, "Failed to decrypt API key for AI provider {Provider} (#{SettingId}); skipping provider so failover can continue.",
                        setting.Provider, setting.Id);
                    continue;
                }

                resolved.Add(new ResolvedProvider(impl, apiKey, setting.ModelId));
            }
            return resolved;
        }
    }
}
