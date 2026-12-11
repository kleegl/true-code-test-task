using Common.Database.Interfaces;

namespace DataAccessLayer.Entities;

public class WaitlistEntry : IEntity
{
    public long Id { get; set; }
    public long UserId { get; set; }
    public long ClassId { get; set; }
    public int Seats { get; set; }
    public string Status { get; set; } = null!;
    public DateTime CreatedAt { get; set; }
    public DateTime? CancelledAt { get; set; }
    public long? PromotedEnrollmentId { get; set; }
    public string? ResolutionReason { get; set; }
}
