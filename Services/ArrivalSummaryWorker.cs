using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using HospitalManagementSystem.Hubs;

namespace HospitalManagementSystem.Services
{
    public sealed class ArrivalSummaryWorker : BackgroundService
    {
        private readonly IArrivalSummaryQueue _queue;
        private readonly IServiceScopeFactory _scopeFactory;
        private readonly IHubContext<NotificationHub> _hubContext;
        private readonly ILogger<ArrivalSummaryWorker> _logger;
        private readonly SemaphoreSlim _concurrencyGate = new(3, 3);

        public ArrivalSummaryWorker(
            IArrivalSummaryQueue queue,
            IServiceScopeFactory scopeFactory,
            IHubContext<NotificationHub> hubContext,
            ILogger<ArrivalSummaryWorker> logger)
        {
            _queue = queue;
            _scopeFactory = scopeFactory;
            _hubContext = hubContext;
            _logger = logger;
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            await foreach (var job in _queue.Reader.ReadAllAsync(stoppingToken))
            {
                await _concurrencyGate.WaitAsync(stoppingToken);
                _ = ProcessJobAsync(job, stoppingToken);
            }
        }

        private async Task ProcessJobAsync(ArrivalSummaryJob job, CancellationToken stoppingToken)
        {
            try
            {
                using var scope = _scopeFactory.CreateScope();
                var aiService = scope.ServiceProvider.GetRequiredService<IClinicalAiService>();

                var suggestion = await aiService.GenerateCaseSummaryAsync(
                    job.PatientId,
                    job.DoctorId,
                    Guid.NewGuid().ToString(),
                    stoppingToken);

                await _hubContext.Clients.Group($"Doctor_{job.DoctorId}")
                    .SendAsync("ArrivalAiReady", new { patientId = job.PatientId, suggestionId = suggestion.Id }, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                // Graceful shutdown
            }
            catch (ClinicalAiException ex)
            {
                _logger.LogInformation("Arrival AI summary skipped for patient {PatientId}: {Reason}", job.PatientId, ex.Reason);
                await _hubContext.Clients.Group($"Doctor_{job.DoctorId}")
                    .SendAsync("ArrivalAiFailed", new { patientId = job.PatientId }, CancellationToken.None);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Unexpected failure generating arrival AI summary for patient {PatientId}", job.PatientId);
                await _hubContext.Clients.Group($"Doctor_{job.DoctorId}")
                    .SendAsync("ArrivalAiFailed", new { patientId = job.PatientId }, CancellationToken.None);
            }
            finally
            {
                _queue.MarkCompleted(job.PatientId);
                _concurrencyGate.Release();
            }
        }

        public override void Dispose()
        {
            _concurrencyGate.Dispose();
            base.Dispose();
        }
    }
}
