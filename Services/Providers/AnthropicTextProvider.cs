using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using Anthropic;
using Anthropic.Exceptions;
using Anthropic.Models.Messages;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using HospitalManagementSystem.Models;
using AnthropicRole = Anthropic.Models.Messages.Role;

namespace HospitalManagementSystem.Services.Providers
{
    public class AnthropicTextProvider : IAiTextProvider
    {
        // Bounded evicting client cache: reuses underlying HttpClients per API key
        // while capping memory if keys are rotated frequently.
        private static readonly MemoryCache _clients = new(new MemoryCacheOptions { SizeLimit = 16 });

        private readonly ILogger<AnthropicTextProvider> _logger;

        public AnthropicTextProvider(ILogger<AnthropicTextProvider> logger)
        {
            _logger = logger;
        }

        public AiProviderType Type => AiProviderType.Anthropic;

        private static AnthropicClient GetClient(string apiKey)
        {
            return _clients.GetOrCreate(apiKey, entry =>
            {
                entry.Size = 1;
                entry.SlidingExpiration = TimeSpan.FromMinutes(30);
                entry.RegisterPostEvictionCallback((_, value, _, _) =>
                {
                    if (value is IDisposable disposable)
                    {
                        disposable.Dispose();
                    }
                });
                return new AnthropicClient { ApiKey = apiKey };
            })!;
        }

        public async IAsyncEnumerable<AiStreamChunk> StreamAsync(
            string apiKey, string modelId, string systemInstruction, string userContent,
            [EnumeratorCancellation] CancellationToken ct)
        {
            var client = GetClient(apiKey);
            var parameters = new MessageCreateParams
            {
                Model = modelId,
                MaxTokens = 4096,
                System = systemInstruction,
                Messages = [new() { Role = AnthropicRole.User, Content = userContent }]
            };

            IAsyncEnumerator<RawMessageStreamEvent> enumerator;
            try
            {
                enumerator = client.Messages.CreateStreaming(parameters).GetAsyncEnumerator(ct);
            }
            catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
            {
                _logger.LogError(ex, "Anthropic streaming request timed out for model {Model}", modelId);
                throw new ClinicalAiException(AiFailureReason.Timeout, "The AI service did not respond in time.", ex);
            }
            catch (Exception ex) when (ex is not ClinicalAiException)
            {
                throw MapException(ex, modelId);
            }

            await using (enumerator)
            {
                while (true)
                {
                    RawMessageStreamEvent streamEvent;
                    try
                    {
                        if (!await enumerator.MoveNextAsync())
                        {
                            break;
                        }
                        streamEvent = enumerator.Current;
                    }
                    catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
                    {
                        _logger.LogError(ex, "Anthropic streaming request timed out for model {Model}", modelId);
                        throw new ClinicalAiException(AiFailureReason.Timeout, "The AI service did not respond in time.", ex);
                    }
                    catch (Exception ex) when (ex is not ClinicalAiException)
                    {
                        throw MapException(ex, modelId);
                    }

                    if (streamEvent.TryPickStart(out var startEvent))
                    {
                        yield return new AiStreamChunk(
                            null, startEvent.Message.Model, (int)startEvent.Message.Usage.InputTokens, null, null);
                    }
                    else if (streamEvent.TryPickContentBlockDelta(out var blockDelta) &&
                             blockDelta.Delta.TryPickText(out var textDelta))
                    {
                        yield return new AiStreamChunk(textDelta.Text, null, null, null, null);
                    }
                    else if (streamEvent.TryPickDelta(out var messageDelta))
                    {
                        yield return new AiStreamChunk(
                            null, null, null, (int)messageDelta.Usage.OutputTokens, null);
                    }
                }
            }
        }

        private ClinicalAiException MapException(Exception ex, string modelId)
        {
            var reason = ex switch
            {
                AnthropicRateLimitException => AiFailureReason.RateLimited,
                AnthropicUnauthorizedException => AiFailureReason.Unauthorized,
                AnthropicForbiddenException => AiFailureReason.Unauthorized,
                Anthropic5xxException => AiFailureReason.RateLimited,
                _ => AiFailureReason.Unknown
            };
            _logger.LogError(ex, "Anthropic streaming request failed for model {Model}: {Message}", modelId, ex.Message);
            return new ClinicalAiException(reason, "The AI service request failed.", ex);
        }

        public async Task<(bool Success, string? ErrorMessage)> PingAsync(string apiKey, string modelId, CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(apiKey)) return (false, "API key is required.");
            if (string.IsNullOrWhiteSpace(modelId)) return (false, "Model ID is required.");

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(10));

            try
            {
                var client = GetClient(apiKey);
                var parameters = new MessageCreateParams
                {
                    Model = modelId,
                    MaxTokens = 1,
                    Messages = [new() { Role = AnthropicRole.User, Content = "ping" }]
                };

                await using var enumerator = client.Messages.CreateStreaming(parameters).GetAsyncEnumerator(timeoutCts.Token);
                await enumerator.MoveNextAsync();
                return (true, null);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                return (false, "Request timed out.");
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Anthropic ping failed for model {Model}", modelId);
                return (false, ex.Message);
            }
        }
    }
}
