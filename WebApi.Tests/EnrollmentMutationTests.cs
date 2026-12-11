using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Security.Claims;
using System.Text;
using DataAccessLayer;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;

namespace WebApi.Tests;

[TestClass]
public sealed class EnrollmentMutationTests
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
    public async Task ChangeSeats_IncreaseAndDecrease_ChargesAndReturnsOnlyDifference()
    {
        var (userId, classId, enrollmentId, now) = await SeedAsync(passVisits: 5, seats: 2);
        Authorize(userId);

        using var increase = await _client.PostAsync($"/enrollments/{enrollmentId}/seats", Json("{\"seats\":5}"));
        Assert.AreEqual(HttpStatusCode.OK, increase.StatusCode);
        using (var db = TestRecords.OpenDb())
        {
            Assert.AreEqual(2, (await db.Passes.SingleAsync(x => x.UserId == userId)).RemainingVisits);
            Assert.AreEqual(5, (await db.Enrollments.SingleAsync(x => x.Id == enrollmentId)).Seats);
        }

        using var decrease = await _client.PostAsync($"/enrollments/{enrollmentId}/seats", Json("{\"seats\":3}"));
        Assert.AreEqual(HttpStatusCode.OK, decrease.StatusCode);
        using var dbAfter = TestRecords.OpenDb();
        Assert.AreEqual(4, (await dbAfter.Passes.SingleAsync(x => x.UserId == userId)).RemainingVisits);
        Assert.AreEqual(3, (await dbAfter.Enrollments.SingleAsync(x => x.Id == enrollmentId)).Seats);
    }

    [DataTestMethod]
    [DataRow(-1, 0)]
    [DataRow(2, 0)]
    public async Task ChangeSeats_DecreaseWorksForExpiredOrExhaustedPass(int daysUntilExpiry, int initialVisits)
    {
        var (userId, _, enrollmentId, _) = await SeedAsync(passVisits: initialVisits, seats: 3, validUntil: DateOnly.FromDateTime(DateTime.UtcNow).AddDays(daysUntilExpiry));
        Authorize(userId);

        using var response = await _client.PostAsync($"/enrollments/{enrollmentId}/seats", Json("{\"seats\":1}"));
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        using var db = TestRecords.OpenDb();
        Assert.AreEqual(initialVisits + 2, (await db.Passes.SingleAsync(x => x.UserId == userId)).RemainingVisits);
        Assert.AreEqual(1, (await db.Enrollments.SingleAsync(x => x.Id == enrollmentId)).Seats);
    }

    [TestMethod]
    public async Task ChangeSeats_SameCountStillSucceedsWithoutChangingPass()
    {
        var (userId, _, enrollmentId, _) = await SeedAsync(passVisits: 0, seats: 2, validUntil: DateOnly.FromDateTime(DateTime.UtcNow).AddDays(-1));
        Authorize(userId);

        using var response = await _client.PostAsync($"/enrollments/{enrollmentId}/seats", Json("{\"seats\":2}"));
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        using var db = TestRecords.OpenDb();
        Assert.AreEqual(0, (await db.Passes.SingleAsync(x => x.UserId == userId)).RemainingVisits);
    }

    [TestMethod]
    public async Task EnrollmentPassRemainsValidThroughItsExpirationDate()
    {
        var now = DateTimeOffset.UtcNow.AddMinutes(-1);
        _factory.Clock.SetUtcNow(now);
        long userId, classId;
        await using (var db = TestRecords.OpenDb())
        {
            userId = await TestRecords.CreateUserAsync(db, 2, DateOnly.FromDateTime(now.UtcDateTime));
            classId = await TestRecords.CreateClassAsync(db, now.AddDays(1).UtcDateTime, capacity: 2);
        }
        Authorize(userId);
        using var created = await CreateAsync(classId, Guid.NewGuid().ToString("N"));
        Assert.AreEqual(HttpStatusCode.Created, created.StatusCode);
        await using var verify = TestRecords.OpenDb();
        Assert.AreEqual(1, (await verify.Passes.SingleAsync(x => x.UserId == userId)).RemainingVisits);
    }

    [DataTestMethod]
    [DataRow(8, 1, 4, "pass-exhausted")]
    [DataRow(3, 10, 4, "capacity-exceeded")]
    public async Task ChangeSeats_IncreaseConflictIsAtomic(int capacity, int visits, int targetSeats, string reason)
    {
        var (userId, classId, enrollmentId, _) = await SeedAsync(passVisits: visits, seats: 2, capacity: capacity);
        Authorize(userId);

        using var response = await _client.PostAsync($"/enrollments/{enrollmentId}/seats", Json($"{{\"seats\":{targetSeats}}}"));
        Assert.AreEqual(HttpStatusCode.Conflict, response.StatusCode);
        using var body = System.Text.Json.JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.AreEqual(reason, body.RootElement.GetProperty("reason").GetString());
        using var db = TestRecords.OpenDb();
        Assert.AreEqual(visits, (await db.Passes.SingleAsync(x => x.UserId == userId)).RemainingVisits);
        Assert.AreEqual(2, (await db.Enrollments.SingleAsync(x => x.Id == enrollmentId)).Seats);
        Assert.AreEqual(2, await db.Enrollments.Where(x => x.ClassId == classId && x.Status == "active").SumAsync(x => x.Seats));
    }

    [DataTestMethod]
    [DataRow("started", false, "class-started")]
    [DataRow("cancelled-class", false, "class-cancelled")]
    [DataRow("cancelled-enrollment", true, "enrollment-cancelled")]
    public async Task ChangeSeats_RejectsInvalidStateWithoutChangingPassOrSeats(string state, bool enrollmentCancelled, string reason)
    {
        var (userId, _, enrollmentId, _) = await SeedAsync(passVisits: 4, seats: 2,
            startsInHours: state == "started" ? 0 : 48, classCancelled: state == "cancelled-class");
        if (enrollmentCancelled)
        {
            await using var mutate = TestRecords.OpenDb();
            (await mutate.Enrollments.SingleAsync(x => x.Id == enrollmentId)).Status = "cancelled";
            await mutate.SaveChangesAsync();
        }
        Authorize(userId);

        using var response = await _client.PostAsync($"/enrollments/{enrollmentId}/seats", Json("{\"seats\":3}"));
        Assert.AreEqual(HttpStatusCode.Conflict, response.StatusCode);
        using var body = System.Text.Json.JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.AreEqual(reason, body.RootElement.GetProperty("reason").GetString());
        await using var db = TestRecords.OpenDb();
        Assert.AreEqual(4, (await db.Passes.SingleAsync(x => x.UserId == userId)).RemainingVisits);
        Assert.AreEqual(2, (await db.Enrollments.SingleAsync(x => x.Id == enrollmentId)).Seats);
    }

    [TestMethod]
    public async Task PreviouslyReadCardReflectsPassChangeFromAnotherEnrollment()
    {
        var (userId, classId, enrollmentId, now) = await SeedAsync(passVisits: 5, seats: 1);
        Authorize(userId);
        using var before = await _client.GetAsync($"/enrollments/{enrollmentId}");
        Assert.AreEqual(HttpStatusCode.OK, before.StatusCode);

        long secondClass;
        await using (var db = TestRecords.OpenDb())
        {
            secondClass = await TestRecords.CreateClassAsync(db, now.AddDays(3).UtcDateTime, capacity: 4);
        }
        using var request = new HttpRequestMessage(HttpMethod.Post, "/enrollments")
        {
            Content = Json($"{{\"classId\":{secondClass},\"seats\":2}}")
        };
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString("N"));
        using var created = await _client.SendAsync(request);
        Assert.AreEqual(HttpStatusCode.Created, created.StatusCode);

        using var after = await _client.GetAsync($"/enrollments/{enrollmentId}");
        using var card = System.Text.Json.JsonDocument.Parse(await after.Content.ReadAsStringAsync());
        Assert.AreEqual(3, card.RootElement.GetProperty("pass").GetProperty("remainingVisits").GetInt32());
    }

    [TestMethod]
    public async Task FailedIdempotentBookingCanSucceedAfterBusinessConditionIsCorrected()
    {
        var (userId, classId, enrollmentId, _) = await SeedAsync(passVisits: 0, seats: 1);
        await using (var seed = TestRecords.OpenDb())
        {
            (await seed.Enrollments.SingleAsync(x => x.Id == enrollmentId)).Status = "cancelled";
            await seed.SaveChangesAsync();
        }
        Authorize(userId);
        var key = Guid.NewGuid().ToString("N");
        using var rejected = await CreateAsync(classId, key);
        Assert.AreEqual(HttpStatusCode.Conflict, rejected.StatusCode);
        using (var error = System.Text.Json.JsonDocument.Parse(await rejected.Content.ReadAsStringAsync()))
            Assert.AreEqual("pass-exhausted", error.RootElement.GetProperty("reason").GetString());

        await using (var db = TestRecords.OpenDb())
        {
            (await db.Passes.SingleAsync(x => x.UserId == userId)).RemainingVisits = 2;
            await db.SaveChangesAsync();
        }
        using var accepted = await CreateAsync(classId, key);
        Assert.AreEqual(HttpStatusCode.Created, accepted.StatusCode);
        await using var verify = TestRecords.OpenDb();
        Assert.AreEqual(1, (await verify.Passes.SingleAsync(x => x.UserId == userId)).RemainingVisits);
        Assert.AreEqual(1, await verify.Enrollments.CountAsync(x => x.UserId == userId && x.ClassId == classId && x.Status == "active"));
    }

    [TestMethod]
    public async Task EnrollmentCardChangeAndCancelAreOwnerScoped()
    {
        var (ownerId, _, enrollmentId, _) = await SeedAsync(passVisits: 3, seats: 2);
        var otherId = await CreateUserAsync(3);
        Authorize(otherId);
        using var card = await _client.GetAsync($"/enrollments/{enrollmentId}");
        Assert.AreEqual(HttpStatusCode.NotFound, card.StatusCode);
        using var change = await _client.PostAsync($"/enrollments/{enrollmentId}/seats", Json("{\"seats\":1}"));
        Assert.AreEqual(HttpStatusCode.NotFound, change.StatusCode);
        using var cancel = await _client.PostAsync($"/enrollments/{enrollmentId}/cancel", null);
        Assert.AreEqual(HttpStatusCode.NotFound, cancel.StatusCode);

        await using var db = TestRecords.OpenDb();
        Assert.AreEqual(3, (await db.Passes.SingleAsync(x => x.UserId == ownerId)).RemainingVisits);
        Assert.AreEqual("active", (await db.Enrollments.SingleAsync(x => x.Id == enrollmentId)).Status);
    }

    [TestMethod]
    public async Task ChangeSeats_IncreaseDoesNotLockWaitlistPasses()
    {
        var (ownerId, classId, enrollmentId, now) = await SeedAsync(passVisits: 5, seats: 1, capacity: 2);
        var waiterId = await CreateUserAsync(5);
        await using (var seed = TestRecords.OpenDb())
            await TestRecords.CreateWaitlistAsync(seed, waiterId, classId, 2, now.UtcDateTime);
        Authorize(ownerId);

        await using var blocker = TestRecords.OpenDb();
        await using var transaction = await blocker.Database.BeginTransactionAsync();
        await blocker.Passes.FromSqlInterpolated($"SELECT * FROM passes WHERE user_id = {waiterId} FOR UPDATE").SingleAsync();
        var responseTask = _client.PostAsync($"/enrollments/{enrollmentId}/seats", Json("{\"seats\":2}"));
        var finishedBeforeUnlock = await Task.WhenAny(responseTask, Task.Delay(TimeSpan.FromSeconds(3))) == responseTask;
        await transaction.RollbackAsync();
        using var response = await responseTask;

        Assert.IsTrue(finishedBeforeUnlock, "An increase must not wait on unrelated waitlist passes.");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
    }

    [TestMethod]
    public async Task ChangeSeats_SameCountDoesNotLockPass()
    {
        var (userId, _, enrollmentId, _) = await SeedAsync(passVisits: 5, seats: 2);
        Authorize(userId);

        await using var blocker = TestRecords.OpenDb();
        await using var transaction = await blocker.Database.BeginTransactionAsync();
        await blocker.Passes.FromSqlInterpolated($"SELECT * FROM passes WHERE user_id = {userId} FOR UPDATE").SingleAsync();
        var responseTask = _client.PostAsync($"/enrollments/{enrollmentId}/seats", Json("{\"seats\":2}"));
        var finishedBeforeUnlock = await Task.WhenAny(responseTask, Task.Delay(TimeSpan.FromSeconds(3))) == responseTask;
        await transaction.RollbackAsync();
        using var response = await responseTask;

        Assert.IsTrue(finishedBeforeUnlock, "An unchanged seat count does not lock the pass row.");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
    }

    [DataTestMethod]
    [DataRow(3, false, 200, 2)]
    [DataRow(2, false, 200, 2)]
    [DataRow(1, false, 200, 0)]
    [DataRow(-1, false, 409, -1)]
    [DataRow(-1, true, 200, 2)]
    public async Task CancelEnrollment_UsesContractTimeBoundariesAndIsIdempotent(int startsInHours, bool classCancelled, int expectedStatus, int expectedRefund)
    {
        var (userId, _, enrollmentId, now) = await SeedAsync(passVisits: 1, seats: 2,
            startsInHours: startsInHours, classCancelled: classCancelled);
        _factory.Clock.SetUtcNow(now);
        Authorize(userId);

        using var response = await _client.PostAsync($"/enrollments/{enrollmentId}/cancel", null);
        Assert.AreEqual((HttpStatusCode)expectedStatus, response.StatusCode);
        if (expectedStatus == 409)
        {
            using var error = System.Text.Json.JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            Assert.AreEqual("class-started", error.RootElement.GetProperty("reason").GetString());
            using var unchanged = TestRecords.OpenDb();
            Assert.AreEqual(1, (await unchanged.Passes.SingleAsync(x => x.UserId == userId)).RemainingVisits);
            Assert.AreEqual("active", (await unchanged.Enrollments.SingleAsync(x => x.Id == enrollmentId)).Status);
            return;
        }

        using var first = System.Text.Json.JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.AreEqual(expectedRefund, first.RootElement.GetProperty("refundedVisits").GetInt32());
        var firstBody = await response.Content.ReadAsStringAsync();
        using var repeat = await _client.PostAsync($"/enrollments/{enrollmentId}/cancel", null);
        Assert.AreEqual(HttpStatusCode.OK, repeat.StatusCode);
        Assert.AreEqual(firstBody, await repeat.Content.ReadAsStringAsync());
        using var db = TestRecords.OpenDb();
        Assert.AreEqual(1 + expectedRefund, (await db.Passes.SingleAsync(x => x.UserId == userId)).RemainingVisits);
        var enrollment = await db.Enrollments.SingleAsync(x => x.Id == enrollmentId);
        Assert.AreEqual("cancelled", enrollment.Status);
        Assert.AreEqual(2, enrollment.Seats);
    }

    private async Task<(long UserId, long ClassId, long EnrollmentId, DateTimeOffset Now)> SeedAsync(
        int passVisits, int seats, int capacity = 10, DateOnly? validUntil = null, int? startsInHours = null, bool classCancelled = false)
    {
        var now = DateTimeOffset.UtcNow.AddMinutes(-1);
        _factory.Clock.SetUtcNow(now);
        await using var db = TestRecords.OpenDb();
        var userId = await TestRecords.CreateUserAsync(db, passVisits, validUntil ?? DateOnly.FromDateTime(now.UtcDateTime).AddDays(2));
        var classStart = startsInHours.HasValue ? now.AddHours(startsInHours.Value).UtcDateTime : now.AddDays(2).UtcDateTime;
        var classId = await TestRecords.CreateClassAsync(db, classStart, capacity, classCancelled);
        var enrollmentId = await TestRecords.CreateEnrollmentAsync(db, userId, classId, seats, now.UtcDateTime);
        return (userId, classId, enrollmentId, now);
    }

    private void Authorize(long userId) => _client.DefaultRequestHeaders.Authorization = new("Bearer", CreateToken(userId));

    private async Task<long> CreateUserAsync(int visits)
    {
        await using var db = TestRecords.OpenDb();
        return await TestRecords.CreateUserAsync(db, visits, DateOnly.FromDateTime(DateTime.UtcNow).AddDays(3));
    }

    private async Task<HttpResponseMessage> CreateAsync(long classId, string key)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/enrollments")
        {
            Content = Json($"{{\"classId\":{classId},\"seats\":1}}")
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
