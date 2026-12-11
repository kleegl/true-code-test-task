using DataAccessLayer;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using WebApi.Services;

namespace WebApi.Tests;

[TestClass]
public sealed class ServiceLayerTests
{
    private ApiApplicationFactory _factory = null!;

    [TestInitialize]
    public void Initialize() => _factory = new ApiApplicationFactory();

    [TestCleanup]
    public void Cleanup() => _factory.Dispose();

    [TestMethod]
    public async Task EnrollmentService_CreatesChangesReadsAndCancelsInDatabaseTransaction()
    {
        var now = DateTimeOffset.UtcNow.AddMinutes(-1);
        _factory.Clock.SetUtcNow(now);
        long userId, classId;
        await using (var db = TestRecords.OpenDb())
        {
            userId = await TestRecords.CreateUserAsync(db, 4, DateOnly.FromDateTime(now.UtcDateTime).AddDays(1));
            classId = await TestRecords.CreateClassAsync(db, now.AddHours(4).UtcDateTime, capacity: 5);
        }

        await using var scope = _factory.Services.CreateAsyncScope();
        var service = scope.ServiceProvider.GetRequiredService<EnrollmentService>();
        var (status, created) = await service.CreateAsync(userId, classId, 2, Guid.NewGuid().ToString("N"), CancellationToken.None);
        Assert.AreEqual(201, status);
        Assert.IsNotNull(created);
        var changed = await service.ChangeSeatsAsync(userId, created.Id, 3, CancellationToken.None);
        Assert.AreEqual(3, changed.Seats);
        Assert.AreEqual(1, changed.Pass.RemainingVisits);
        var cancelled = await service.CancelAsync(userId, created.Id, CancellationToken.None);
        Assert.AreEqual(3, cancelled.RefundedVisits);
        var replay = await service.CancelAsync(userId, created.Id, CancellationToken.None);
        Assert.AreEqual(cancelled, replay);

        await using var verify = TestRecords.OpenDb();
        Assert.AreEqual(4, (await verify.Passes.SingleAsync(x => x.UserId == userId)).RemainingVisits);
        Assert.AreEqual("cancelled", (await verify.Enrollments.SingleAsync(x => x.Id == created.Id)).Status);
    }

    [TestMethod]
    public async Task ScheduleAndAnalyticsServices_ExecuteTheirDatabaseQueriesDirectly()
    {
        var userId = TestRecords.NewUniqueUserId();
        var roomId = 0L;
        long classId;
        var from = new DateTime(2038, 8, 10, 0, 0, 0, DateTimeKind.Utc);
        await using (var db = TestRecords.OpenDb())
        {
            userId = await TestRecords.CreateUserAsync(db, 5, DateOnly.FromDateTime(from).AddDays(10));
            roomId = await TestRecords.CreateRoomAsync(db, "Service test room");
            classId = await TestRecords.CreateClassInRoomAsync(db, roomId, from.AddHours(12), capacity: 8);
            await TestRecords.CreateEnrollmentAsync(db, userId, classId, 2, from.AddDays(-1));
        }

        await using var scope = _factory.Services.CreateAsyncScope();
        var schedule = await scope.ServiceProvider.GetRequiredService<ScheduleService>()
            .GetAsync(userId, from, from.AddDays(1), roomId, 20, null, CancellationToken.None);
        Assert.AreEqual(1, schedule.Items.Count);
        Assert.AreEqual(6, schedule.Items[0].FreeSeats);
        Assert.AreEqual(2, schedule.Items[0].MySeats);

        var analytics = await scope.ServiceProvider.GetRequiredService<AnalyticsService>()
            .GetAsync(DateOnly.FromDateTime(from), DateOnly.FromDateTime(from), roomId, CancellationToken.None);
        Assert.AreEqual(1, analytics.Items.Count);
        Assert.AreEqual(8, analytics.Items[0].TotalCapacity);
        Assert.AreEqual(2, analytics.Items[0].BookedSeats);
    }
}
