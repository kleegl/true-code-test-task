using DataAccessLayer;
using DataAccessLayer.Entities;
using Microsoft.EntityFrameworkCore;

namespace WebApi.Tests;

internal static class TestRecords
{
    public static ClubDbContext OpenDb() => new(new DbContextOptionsBuilder<ClubDbContext>()
        .UseNpgsql(TestDatabase.PostgresConnectionString).Options);

    public static async Task<long> CreateUserAsync(ClubDbContext db, int visits, DateOnly validUntil, string role = "user")
    {
        var user = new User
        {
            Id = NewUniqueUserId(), Email = $"test-{Guid.NewGuid():N}@club.test", PasswordHash = "unused", Role = role, CreatedAt = DateTime.UtcNow
        };
        db.Users.Add(user);
        await db.SaveChangesAsync();
        db.Passes.Add(new Pass { UserId = user.Id, RemainingVisits = visits, ValidUntil = validUntil });
        await db.SaveChangesAsync();
        return user.Id;
    }

    public static long NewUniqueUserId()
    {
        var bytes = Guid.NewGuid().ToByteArray();
        return (BitConverter.ToInt64(bytes, 0) & long.MaxValue) | (1L << 60);
    }

    public static async Task<long> CreateClassAsync(ClubDbContext db, DateTime startsAt, int capacity = 8, bool cancelled = false)
    {
        var room = new Room { Name = "Test room " + Guid.NewGuid().ToString("N") };
        db.Rooms.Add(room);
        await db.SaveChangesAsync();
        return await CreateClassInRoomAsync(db, room.Id, startsAt, capacity, cancelled);
    }

    public static async Task<long> CreateRoomAsync(ClubDbContext db, string? name = null)
    {
        var room = new Room { Name = name ?? "Test room " + Guid.NewGuid().ToString("N") };
        db.Rooms.Add(room);
        await db.SaveChangesAsync();
        return room.Id;
    }

    public static async Task<long> CreateClassInRoomAsync(ClubDbContext db, long roomId, DateTime startsAt, int capacity = 8, bool cancelled = false, string title = "Test class")
    {
        var scheduledClass = new Class
        {
            RoomId = roomId, Title = title, StartsAt = startsAt, DurationMinutes = 45,
            Capacity = capacity, IsCancelled = cancelled
        };
        db.Classes.Add(scheduledClass);
        await db.SaveChangesAsync();
        return scheduledClass.Id;
    }

    public static async Task<long> CreateEnrollmentAsync(ClubDbContext db, long userId, long classId, int seats, DateTime now)
    {
        var enrollment = new Enrollment { UserId = userId, ClassId = classId, Seats = seats, Status = "active", CreatedAt = now };
        db.Enrollments.Add(enrollment);
        await db.SaveChangesAsync();
        return enrollment.Id;
    }

    public static async Task<long> CreateWaitlistAsync(ClubDbContext db, long userId, long classId, int seats, DateTime now)
    {
        var entry = new WaitlistEntry { UserId = userId, ClassId = classId, Seats = seats, Status = "waiting", CreatedAt = now };
        db.WaitlistEntries.Add(entry);
        await db.SaveChangesAsync();
        return entry.Id;
    }
}
