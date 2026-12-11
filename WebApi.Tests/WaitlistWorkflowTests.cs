using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Security.Claims;
using System.Text;
using DataAccessLayer;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;

namespace WebApi.Tests;

[TestClass]
public sealed class WaitlistWorkflowTests
{
    private ApiApplicationFactory _factory = null!;
    private HttpClient _client = null!;

    [TestInitialize]
    public void Initialize()
    {
        _factory = new ApiApplicationFactory();
        _client = _factory.CreateClient();
    }

    [TestCleanup]
    public void Cleanup()
    {
        _client.Dispose();
        _factory.Dispose();
    }

    [TestMethod]
    public async Task JoinWaitlist_EnforcesCapacityUniquenessAndIdempotency()
    {
        var (ownerId, classId, _) = await SeedClassAsync(capacity: 2, occupied: 2);
        var waitingId = await CreateUserAsync(5);
        Authorize(waitingId);
        var key = Guid.NewGuid().ToString("N");

        using var first = await JoinAsync(classId, 1, key);
        Assert.AreEqual(HttpStatusCode.Created, first.StatusCode);
        var firstJson = System.Text.Json.JsonDocument.Parse(await first.Content.ReadAsStringAsync());
        var entryId = firstJson.RootElement.GetProperty("id").GetInt64();
        Assert.AreEqual(1, firstJson.RootElement.GetProperty("position").GetInt32());
        var firstBody = await first.Content.ReadAsStringAsync();
        var nextId = await CreateUserAsync(5);
        Authorize(nextId);
        using (var next = await JoinAsync(classId, 1, Guid.NewGuid().ToString("N")))
        {
            Assert.AreEqual(HttpStatusCode.Created, next.StatusCode);
            using var nextJson = System.Text.Json.JsonDocument.Parse(await next.Content.ReadAsStringAsync());
            Assert.AreEqual(2, nextJson.RootElement.GetProperty("position").GetInt32());
        }
        Authorize(waitingId);
        using var replay = await JoinAsync(classId, 1, key);
        Assert.AreEqual(HttpStatusCode.Created, replay.StatusCode);
        Assert.AreEqual(firstBody, await replay.Content.ReadAsStringAsync());

        using var duplicate = await JoinAsync(classId, 1, Guid.NewGuid().ToString("N"));
        Assert.AreEqual(HttpStatusCode.Conflict, duplicate.StatusCode);
        using (var body = System.Text.Json.JsonDocument.Parse(await duplicate.Content.ReadAsStringAsync()))
            Assert.AreEqual("already-waiting", body.RootElement.GetProperty("reason").GetString());

        using (var left = await _client.PostAsync($"/enrollments/waitlist/{entryId}/cancel", null))
            Assert.AreEqual(HttpStatusCode.OK, left.StatusCode);
        var thirdId = await CreateUserAsync(5);
        Authorize(thirdId);
        using (var third = await JoinAsync(classId, 1, Guid.NewGuid().ToString("N")))
        {
            Assert.AreEqual(HttpStatusCode.Created, third.StatusCode);
            using var thirdJson = System.Text.Json.JsonDocument.Parse(await third.Content.ReadAsStringAsync());
            Assert.AreEqual(2, thirdJson.RootElement.GetProperty("position").GetInt32());
        }

        using var db = TestRecords.OpenDb();
        Assert.AreEqual("cancelled", (await db.WaitlistEntries.SingleAsync(x => x.Id == entryId)).Status);
        Assert.AreEqual("waiting", (await db.WaitlistEntries.SingleAsync(x => x.UserId == nextId && x.ClassId == classId)).Status);
        Assert.AreEqual("waiting", (await db.WaitlistEntries.SingleAsync(x => x.UserId == thirdId && x.ClassId == classId)).Status);
        Assert.AreEqual(5, (await db.Passes.SingleAsync(x => x.UserId == waitingId)).RemainingVisits);
        Assert.IsTrue(ownerId > 0);
        Assert.IsTrue(entryId > 0);
    }

    [TestMethod]
    public async Task JoinWaitlist_RejectsWhenEnoughSeatsAreAvailable()
    {
        var (_, classId, _) = await SeedClassAsync(capacity: 3, occupied: 1);
        var userId = await CreateUserAsync(5);
        Authorize(userId);

        using var response = await JoinAsync(classId, 2, Guid.NewGuid().ToString("N"));
        Assert.AreEqual(HttpStatusCode.Conflict, response.StatusCode);
        using var body = System.Text.Json.JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.AreEqual("seats-available", body.RootElement.GetProperty("reason").GetString());
    }

    [TestMethod]
    public async Task CancelWaitlist_IsIdempotentAndOwnerScoped()
    {
        var (_, classId, _) = await SeedClassAsync(capacity: 1, occupied: 1);
        var waitingId = await CreateUserAsync(5);
        var otherId = await CreateUserAsync(5);
        var entryId = await CreateWaitingEntryAsync(waitingId, classId, 1);

        Authorize(otherId);
        using (var чужой = await _client.PostAsync($"/enrollments/waitlist/{entryId}/cancel", null))
            Assert.AreEqual(HttpStatusCode.NotFound, чужой.StatusCode);

        Authorize(waitingId);
        using var first = await _client.PostAsync($"/enrollments/waitlist/{entryId}/cancel", null);
        Assert.AreEqual(HttpStatusCode.OK, first.StatusCode);
        var body = await first.Content.ReadAsStringAsync();
        using var repeated = await _client.PostAsync($"/enrollments/waitlist/{entryId}/cancel", null);
        Assert.AreEqual(HttpStatusCode.OK, repeated.StatusCode);
        Assert.AreEqual(body, await repeated.Content.ReadAsStringAsync());
        using var db = TestRecords.OpenDb();
        Assert.AreEqual("cancelled", (await db.WaitlistEntries.SingleAsync(x => x.Id == entryId)).Status);
        Assert.AreEqual(0, await db.Enrollments.CountAsync(x => x.UserId == waitingId && x.ClassId == classId));
    }

    [TestMethod]
    public async Task CancelBooking_PromotesWaitingClientsInFifoOrderAndDebitsPasses()
    {
        var (ownerId, classId, ownerEnrollmentId) = await SeedClassAsync(capacity: 3, occupied: 3);
        var firstId = await CreateUserAsync(4);
        var secondId = await CreateUserAsync(4);
        var firstEntry = await CreateWaitingEntryAsync(firstId, classId, 1, _factory.Clock.GetUtcNow().UtcDateTime.AddMinutes(-2));
        var secondEntry = await CreateWaitingEntryAsync(secondId, classId, 1, _factory.Clock.GetUtcNow().UtcDateTime.AddMinutes(-1));

        Authorize(ownerId);
        using var response = await _client.PostAsync($"/enrollments/{ownerEnrollmentId}/cancel", null);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        using var db = TestRecords.OpenDb();
        var first = await db.WaitlistEntries.SingleAsync(x => x.Id == firstEntry);
        var second = await db.WaitlistEntries.SingleAsync(x => x.Id == secondEntry);
        Assert.AreEqual("promoted", first.Status);
        Assert.AreEqual("promoted", second.Status);
        Assert.IsNotNull(first.PromotedEnrollmentId);
        Assert.IsNotNull(second.PromotedEnrollmentId);
        Assert.AreEqual(3, (await db.Passes.SingleAsync(x => x.UserId == firstId)).RemainingVisits);
        Assert.AreEqual(3, (await db.Passes.SingleAsync(x => x.UserId == secondId)).RemainingVisits);
        Assert.AreEqual(2, await db.Enrollments.CountAsync(x => x.ClassId == classId && x.Status == "active"));
    }

    [TestMethod]
    public async Task CancelBooking_DoesNotSkipFifoEntryThatNeedsMoreThanAvailableSeats()
    {
        var (ownerId, classId, ownerEnrollmentId) = await SeedClassAsync(capacity: 4, occupied: 2);
        var otherOccupant = await CreateUserAsync(4);
        await using (var seed = TestRecords.OpenDb())
            await TestRecords.CreateEnrollmentAsync(seed, otherOccupant, classId, 2, _factory.Clock.GetUtcNow().UtcDateTime);
        var firstId = await CreateUserAsync(4);
        var secondId = await CreateUserAsync(4);
        var firstEntry = await CreateWaitingEntryAsync(firstId, classId, 3, _factory.Clock.GetUtcNow().UtcDateTime.AddMinutes(-2));
        var secondEntry = await CreateWaitingEntryAsync(secondId, classId, 1, _factory.Clock.GetUtcNow().UtcDateTime.AddMinutes(-1));

        Authorize(ownerId);
        using var response = await _client.PostAsync($"/enrollments/{ownerEnrollmentId}/cancel", null);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        using var db = TestRecords.OpenDb();
        Assert.AreEqual("waiting", (await db.WaitlistEntries.SingleAsync(x => x.Id == firstEntry)).Status);
        Assert.AreEqual("waiting", (await db.WaitlistEntries.SingleAsync(x => x.Id == secondEntry)).Status);
        Assert.AreEqual(2, await db.Enrollments.Where(x => x.ClassId == classId && x.Status == "active").SumAsync(x => x.Seats));
    }

    [TestMethod]
    public async Task CancelBooking_SkipsExpiredFirstEntryAndPromotesNextEligibleClient()
    {
        var (ownerId, classId, ownerEnrollmentId) = await SeedClassAsync(capacity: 2, occupied: 1);
        var expiredId = await CreateUserAsync(4, DateOnly.FromDateTime(_factory.Clock.GetUtcNow().UtcDateTime).AddDays(-1));
        var eligibleId = await CreateUserAsync(4);
        var expiredEntry = await CreateWaitingEntryAsync(expiredId, classId, 1, _factory.Clock.GetUtcNow().UtcDateTime.AddMinutes(-2));
        var eligibleEntry = await CreateWaitingEntryAsync(eligibleId, classId, 1, _factory.Clock.GetUtcNow().UtcDateTime.AddMinutes(-1));

        Authorize(ownerId);
        using var response = await _client.PostAsync($"/enrollments/{ownerEnrollmentId}/cancel", null);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        using var db = TestRecords.OpenDb();
        var expired = await db.WaitlistEntries.SingleAsync(x => x.Id == expiredEntry);
        Assert.AreEqual("skipped", expired.Status);
        Assert.AreEqual("pass-expired", expired.ResolutionReason);
        Assert.AreEqual("promoted", (await db.WaitlistEntries.SingleAsync(x => x.Id == eligibleEntry)).Status);
        Assert.AreEqual(3, (await db.Passes.SingleAsync(x => x.UserId == eligibleId)).RemainingVisits);
    }

    [TestMethod]
    public async Task CancelBooking_SkipsExhaustedFirstEntryAndPromotesNextEligibleClient()
    {
        var (ownerId, classId, ownerEnrollmentId) = await SeedClassAsync(capacity: 2, occupied: 1);
        var exhaustedId = await CreateUserAsync(0);
        var eligibleId = await CreateUserAsync(4);
        var exhaustedEntry = await CreateWaitingEntryAsync(exhaustedId, classId, 1, _factory.Clock.GetUtcNow().UtcDateTime.AddMinutes(-2));
        var eligibleEntry = await CreateWaitingEntryAsync(eligibleId, classId, 1, _factory.Clock.GetUtcNow().UtcDateTime.AddMinutes(-1));

        Authorize(ownerId);
        using var response = await _client.PostAsync($"/enrollments/{ownerEnrollmentId}/cancel", null);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        using var db = TestRecords.OpenDb();
        var exhausted = await db.WaitlistEntries.SingleAsync(x => x.Id == exhaustedEntry);
        Assert.AreEqual("skipped", exhausted.Status);
        Assert.AreEqual("pass-exhausted", exhausted.ResolutionReason);
        Assert.AreEqual("promoted", (await db.WaitlistEntries.SingleAsync(x => x.Id == eligibleEntry)).Status);
    }

    [TestMethod]
    public async Task ReducingBooking_PromotesWaitingEntryAndPromotedEntryCannotBeCancelledAsWaitlist()
    {
        var (ownerId, classId, ownerEnrollmentId) = await SeedClassAsync(capacity: 4, occupied: 3);
        var waitingId = await CreateUserAsync(3);
        var entryId = await CreateWaitingEntryAsync(waitingId, classId, 1);
        Authorize(ownerId);

        using var changed = await _client.PostAsync($"/enrollments/{ownerEnrollmentId}/seats", Json("{\"seats\":2}"));
        Assert.AreEqual(HttpStatusCode.OK, changed.StatusCode);
        using var db = TestRecords.OpenDb();
        var entry = await db.WaitlistEntries.SingleAsync(x => x.Id == entryId);
        Assert.AreEqual("promoted", entry.Status);
        Assert.AreEqual(8, (await db.Passes.SingleAsync(x => x.UserId == ownerId)).RemainingVisits);
        Assert.AreEqual(3, await db.Enrollments.Where(x => x.ClassId == classId && x.Status == "active").SumAsync(x => x.Seats));

        Authorize(waitingId);
        using var waitlistCancel = await _client.PostAsync($"/enrollments/waitlist/{entryId}/cancel", null);
        Assert.AreEqual(HttpStatusCode.Conflict, waitlistCancel.StatusCode);
        using var error = System.Text.Json.JsonDocument.Parse(await waitlistCancel.Content.ReadAsStringAsync());
        Assert.AreEqual("already-promoted", error.RootElement.GetProperty("reason").GetString());
    }

    [TestMethod]
    public async Task OrdinaryBookingMayUseAvailableSeatsEvenWhileAnotherClientWaits()
    {
        var (ownerId, classId, _) = await SeedClassAsync(capacity: 3, occupied: 2);
        var waitingId = await CreateUserAsync(4);
        var bookingId = await CreateUserAsync(4);
        await CreateWaitingEntryAsync(waitingId, classId, 2);
        Authorize(bookingId);

        using var request = new HttpRequestMessage(HttpMethod.Post, "/enrollments")
        {
            Content = Json($"{{\"classId\":{classId},\"seats\":1}}")
        };
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString("N"));
        using var response = await _client.SendAsync(request);
        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        using var db = TestRecords.OpenDb();
        Assert.AreEqual(3, await db.Enrollments.Where(x => x.ClassId == classId && x.Status == "active").SumAsync(x => x.Seats));
        Assert.AreEqual("waiting", (await db.WaitlistEntries.SingleAsync(x => x.UserId == waitingId)).Status);
        Assert.IsTrue(ownerId > 0);
    }

    [TestMethod]
    public async Task WaitlistPostAndCancellationHandleStartedOrCancelledClasses()
    {
        foreach (var (hours, cancelled, reason) in new[]
        {
            (-1, false, "class-started"), (12, true, "class-cancelled")
        })
        {
            var (ownerId, classId, _) = await SeedClassAsync(capacity: 1, occupied: 1, startsInHours: hours, cancelled: cancelled);
            var userId = await CreateUserAsync(3);
            Authorize(userId);
            using var joined = await JoinAsync(classId, 1, Guid.NewGuid().ToString("N"));
            Assert.AreEqual(HttpStatusCode.Conflict, joined.StatusCode);
            using var error = System.Text.Json.JsonDocument.Parse(await joined.Content.ReadAsStringAsync());
            Assert.AreEqual(reason, error.RootElement.GetProperty("reason").GetString());

            if (cancelled)
            {
                var existing = await CreateWaitingEntryAsync(userId, classId, 1);
                Authorize(ownerId);
                using var ownerCancel = await _client.PostAsync($"/enrollments/{GetEnrollmentIdForUser(ownerId, classId)}/cancel", null);
                Assert.AreEqual(HttpStatusCode.OK, ownerCancel.StatusCode);
                using var db = TestRecords.OpenDb();
                Assert.AreEqual("cancelled", (await db.WaitlistEntries.SingleAsync(x => x.Id == existing)).Status);
            }
            else
            {
                var existing = await CreateWaitingEntryAsync(userId, classId, 1);
                Authorize(userId);
                using var left = await _client.PostAsync($"/enrollments/waitlist/{existing}/cancel", null);
                Assert.AreEqual(HttpStatusCode.OK, left.StatusCode);
                using var db = TestRecords.OpenDb();
                Assert.AreEqual("cancelled", (await db.WaitlistEntries.SingleAsync(x => x.Id == existing)).Status);
            }
        }
    }

    [TestMethod]
    public async Task WaitlistRequestLargerThanClassCapacityReturnsDocumentedDecisionReason()
    {
        var (_, classId, _) = await SeedClassAsync(capacity: 2, occupied: 2);
        var userId = await CreateUserAsync(5);
        Authorize(userId);
        using var response = await JoinAsync(classId, 3, Guid.NewGuid().ToString("N"));
        Assert.AreEqual(HttpStatusCode.Conflict, response.StatusCode);
        using var body = System.Text.Json.JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.AreEqual("capacity-exceeded", body.RootElement.GetProperty("reason").GetString());
    }

    [TestMethod]
    public async Task IdempotentWaitlistReplayAfterPromotionReturnsOriginalResponseWithoutChangingState()
    {
        var (ownerId, classId, ownerEnrollmentId) = await SeedClassAsync(capacity: 2, occupied: 2);
        var waitingId = await CreateUserAsync(3);
        Authorize(waitingId);
        var key = Guid.NewGuid().ToString("N");
        using var join = await JoinAsync(classId, 1, key);
        Assert.AreEqual(HttpStatusCode.Created, join.StatusCode);
        var original = await join.Content.ReadAsStringAsync();
        using var joined = System.Text.Json.JsonDocument.Parse(original);
        var entryId = joined.RootElement.GetProperty("id").GetInt64();

        Authorize(ownerId);
        using var cancel = await _client.PostAsync($"/enrollments/{ownerEnrollmentId}/cancel", null);
        Assert.AreEqual(HttpStatusCode.OK, cancel.StatusCode);
        Authorize(waitingId);
        using var replay = await JoinAsync(classId, 1, key);
        Assert.AreEqual(HttpStatusCode.Created, replay.StatusCode);
        Assert.AreEqual(original, await replay.Content.ReadAsStringAsync());
        using var db = TestRecords.OpenDb();
        Assert.AreEqual("promoted", (await db.WaitlistEntries.SingleAsync(x => x.Id == entryId)).Status);
        Assert.AreEqual(2, (await db.Passes.SingleAsync(x => x.UserId == waitingId)).RemainingVisits);
        Assert.AreEqual(1, await db.Enrollments.CountAsync(x => x.UserId == waitingId && x.ClassId == classId && x.Status == "active"));
    }

    [TestMethod]
    public async Task IdempotencyKeyIsScopedByOperationAndUser()
    {
        var (ownerId, classId, ownerEnrollmentId) = await SeedClassAsync(capacity: 3, occupied: 3);
        var waiterId = await CreateUserAsync(3);
        var anotherUserId = await CreateUserAsync(3);
        var sharedKey = "shared-operation-key-" + Guid.NewGuid().ToString("N");
        Authorize(waiterId);
        using var waiting = await JoinAsync(classId, 1, sharedKey);
        Assert.AreEqual(HttpStatusCode.Created, waiting.StatusCode);

        Authorize(ownerId);
        using var cancel = await _client.PostAsync($"/enrollments/{ownerEnrollmentId}/cancel", null);
        Assert.AreEqual(HttpStatusCode.OK, cancel.StatusCode);

        Authorize(anotherUserId);
        using var booking = new HttpRequestMessage(HttpMethod.Post, "/enrollments")
        {
            Content = Json($"{{\"classId\":{classId},\"seats\":1}}")
        };
        booking.Headers.Add("Idempotency-Key", sharedKey);
        using var created = await _client.SendAsync(booking);
        Assert.AreEqual(HttpStatusCode.Created, created.StatusCode);
        using var db = TestRecords.OpenDb();
        Assert.AreEqual(2, await db.IdempotencyRecords.CountAsync(x => x.KeyValue == sharedKey));
    }

    private async Task<(long OwnerId, long ClassId, long EnrollmentId)> SeedClassAsync(int capacity, int occupied, int startsInHours = 24, bool cancelled = false)
    {
        var now = DateTimeOffset.UtcNow.AddMinutes(-1);
        _factory.Clock.SetUtcNow(now);
        await using var db = TestRecords.OpenDb();
        var ownerId = await TestRecords.CreateUserAsync(db, 10 - occupied, DateOnly.FromDateTime(now.UtcDateTime).AddDays(5));
        var classId = await TestRecords.CreateClassAsync(db, now.AddHours(startsInHours).UtcDateTime, capacity, cancelled);
        var enrollmentId = await TestRecords.CreateEnrollmentAsync(db, ownerId, classId, occupied, now.UtcDateTime);
        return (ownerId, classId, enrollmentId);
    }

    private async Task<long> CreateUserAsync(int visits, DateOnly? validUntil = null)
    {
        await using var db = TestRecords.OpenDb();
        return await TestRecords.CreateUserAsync(db, visits, validUntil ?? DateOnly.FromDateTime(_factory.Clock.GetUtcNow().UtcDateTime).AddDays(5));
    }

    private async Task<long> CreateWaitingEntryAsync(long userId, long classId, int seats, DateTime? createdAt = null)
    {
        await using var db = TestRecords.OpenDb();
        return await TestRecords.CreateWaitlistAsync(db, userId, classId, seats, createdAt ?? _factory.Clock.GetUtcNow().UtcDateTime);
    }

    private long GetEnrollmentIdForUser(long userId, long classId)
    {
        using var db = TestRecords.OpenDb();
        return db.Enrollments.Single(x => x.UserId == userId && x.ClassId == classId).Id;
    }

    private void Authorize(long userId) => _client.DefaultRequestHeaders.Authorization = new("Bearer", CreateToken(userId));

    private async Task<HttpResponseMessage> JoinAsync(long classId, int seats, string key)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/enrollments/waitlist")
        {
            Content = Json($"{{\"classId\":{classId},\"seats\":{seats}}}")
        };
        request.Headers.Add("Idempotency-Key", key);
        return await _client.SendAsync(request);
    }

    private static StringContent Json(string body) => new(body, Encoding.UTF8, "application/json");

    private static string CreateToken(long userId)
    {
        const string key = "5f2a9c41e7b84d0ba63c8e19d472af5c0916b3ed7c8241a5fe36b90d4c17e28a";
        var claims = new[] { new Claim(ClaimTypes.NameIdentifier, userId.ToString()), new Claim(ClaimTypes.Role, "user") };
        var token = new JwtSecurityToken("club-api", "club-api", claims, DateTime.UtcNow, DateTime.UtcNow.AddMinutes(10),
            new SigningCredentials(new SymmetricSecurityKey(Encoding.UTF8.GetBytes(key)), SecurityAlgorithms.HmacSha256));
        return new JwtSecurityTokenHandler().WriteToken(token);
    }
}
