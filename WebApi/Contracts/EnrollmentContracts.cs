namespace WebApi.Contracts;

public sealed class CreateEnrollmentRequest { public long? ClassId { get; set; } public int? Seats { get; set; } }
public sealed class ChangeSeatsRequest { public int? Seats { get; set; } }
public sealed record CreateEnrollmentResponse(long Id, long ClassId, int Seats, string Status, DateTime CreatedAt);
public sealed record CancelEnrollmentResponse(long Id, string Status, int RefundedVisits);
public sealed record CancelWaitlistResponse(long Id, string Status);
public sealed record RoomResponse(long Id, string Name);
public sealed record ClassCardResponse(long Id, string Title, DateTime StartsAt, int DurationMinutes, bool IsCancelled, RoomResponse Room);
public sealed record PassCardResponse(int RemainingVisits, DateOnly ValidUntil);
public sealed record EnrollmentCardResponse(long Id, string Status, int Seats, DateTime CreatedAt, ClassCardResponse Class, PassCardResponse Pass);
public sealed record WaitlistResponse(long Id, long ClassId, int Seats, int Position, DateTime CreatedAt);
public sealed record ScheduleItemResponse(long ClassId, string Title, DateTime StartsAt, int DurationMinutes, RoomResponse Room, int Capacity, int FreeSeats, int MySeats);
public sealed record ScheduleResponse(IReadOnlyList<ScheduleItemResponse> Items, string? ContinuationToken);
public sealed record AnalyticsItemResponse(DateOnly Date, RoomResponse Room, int ClassesCount, int TotalCapacity, int BookedSeats);
public sealed record AnalyticsResponse(IReadOnlyList<AnalyticsItemResponse> Items);
