using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Channels;

namespace HospitalManagementSystem.Services
{
    public readonly record struct ArrivalSummaryJob(int PatientId, int DoctorId);

    public interface IArrivalSummaryQueue
    {
        bool TryEnqueue(ArrivalSummaryJob job);
        ChannelReader<ArrivalSummaryJob> Reader { get; }
        void MarkCompleted(int patientId);
    }

    public sealed class ArrivalSummaryQueue : IArrivalSummaryQueue
    {
        private readonly Channel<ArrivalSummaryJob> _channel;
        private readonly ConcurrentDictionary<int, byte> _inFlightPatients = new();

        public ArrivalSummaryQueue()
        {
            _channel = Channel.CreateBounded<ArrivalSummaryJob>(new BoundedChannelOptions(100)
            {
                FullMode = BoundedChannelFullMode.DropOldest,
                SingleReader = false,
                SingleWriter = false
            });
        }

        public ChannelReader<ArrivalSummaryJob> Reader => _channel.Reader;

        public bool TryEnqueue(ArrivalSummaryJob job)
        {
            // Per-patient deduplication: skip if a summary job for this patient is already queued or running
            if (!_inFlightPatients.TryAdd(job.PatientId, 0))
            {
                return false;
            }

            if (_channel.Writer.TryWrite(job))
            {
                return true;
            }

            _inFlightPatients.TryRemove(job.PatientId, out _);
            return false;
        }

        public void MarkCompleted(int patientId)
        {
            _inFlightPatients.TryRemove(patientId, out _);
        }
    }
}
