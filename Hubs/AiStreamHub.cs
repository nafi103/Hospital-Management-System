using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;

namespace HospitalManagementSystem.Hubs
{
    [Authorize(Roles = "Doctor")]
    public class AiStreamHub : Hub
    {
        // The browser generates a streamId before it kicks off generation and joins
        // this group first, so it never misses a chunk to a race against the POST.
        // Group name is scoped server-side with the authenticated doctor's UserId so
        // no clinician can eavesdrop another clinician's live rehydrated PHI stream.
        public async Task JoinStream(string streamId)
        {
            if (string.IsNullOrWhiteSpace(streamId))
            {
                return;
            }

            var userId = Context.User?.FindFirst("UserId")?.Value;
            if (string.IsNullOrWhiteSpace(userId))
            {
                throw new HubException("Unauthorized: missing user identity.");
            }

            await Groups.AddToGroupAsync(Context.ConnectionId, $"AiStream_{userId}_{streamId}");
        }
    }
}
