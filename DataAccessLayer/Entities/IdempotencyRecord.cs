using Common.Database.Interfaces;

namespace DataAccessLayer.Entities;

public class IdempotencyRecord : IEntity
{
    public long Id { get; set; }
    public long UserId { get; set; }
    public string Operation { get; set; } = null!;
    public byte[] KeyHash { get; set; } = null!;
    public string KeyValue { get; set; } = null!;
    public byte[] RequestHash { get; set; } = null!;
    public int? ResponseStatus { get; set; }
    public string? ResponseBody { get; set; }
    public DateTime CreatedAt { get; set; }
}
