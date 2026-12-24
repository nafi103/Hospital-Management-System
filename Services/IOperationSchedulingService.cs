using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using HospitalManagementSystem.Models;
using HospitalManagementSystem.Models.ViewModels;

namespace HospitalManagementSystem.Services
{
    public record OperationScheduleResult<T>(
        bool Succeeded,
        T? Value = default,
        Dictionary<string, string>? FieldErrors = null,
        string? ErrorMessage = null,
        bool IsNotFound = false)
    {
        public static OperationScheduleResult<T> Ok(T value) => new(true, value);
        public static OperationScheduleResult<T> NotFound() => new(false, default, IsNotFound: true);
        public static OperationScheduleResult<T> Fail(string error) => new(false, default, ErrorMessage: error);
        public static OperationScheduleResult<T> ValidationFailed(Dictionary<string, string> errors) => new(false, default, errors);
    }

    public interface IOperationSchedulingService
    {
        Task<OperationScheduleResult<(Operation Operation, Patient Patient, Bed RecoveryBed)>> ScheduleOperationAsync(
            OperationCreateViewModel model,
            CancellationToken ct = default);

        Task<OperationScheduleResult<Operation>> UpdateStatusAsync(
            int operationId,
            OperationStatus newStatus,
            CancellationToken ct = default);
    }
}
