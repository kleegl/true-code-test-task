using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Security.Claims;
using System.Text;
using DataAccessLayer;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;

namespace WebApi.Tests;

[TestClass]
public sealed class ConcurrencyTests
{
    private ApiApplicationFactory _factory = null!;
    private HttpClient _client = null!;

    [TestInitialize]
    public void Initialize()
    {
        _factory = new ApiApplicationFactory();
        _client = _factory.CreateClient();
        _client.Timeout = TimeSpan.FromSeconds(15);
    }

    [TestCleanup]
    public void Cleanup()
    {
        _client.Dispose();
        _factory.Dispose();
    }

    [TestMethod]
    public async Task ConcurrentBookingsForLastSeat_OnlyOneSucceeds()
    {
        var (user1, user2, classId, _) = await SeedAsync(capacity: 1, occupied: 0, passVisits: 3);
        var responses = await StartTogether(() => BookAsync(user1, classId, 1, Guid.NewGuid().ToString("N")), () => BookAsync(user2, classId, 1, Guid.NewGuid().ToString("N")));
        try
        {
            CollectionAssert.AreEquivalent(new[] { HttpStatusCode.Created, HttpStatusCode.Conflict }, responses.Select(x => x.StatusCode).ToArray());
            var failed = responses.Single(x => x.StatusCode == HttpStatusCode.Conflict);
            using var error = System.Text.Json.JsonDocument.Parse(await failed.Content.ReadAsStringAsync());
            Assert.AreEqual("capacity-exceeded", error.RootElement.GetProperty("reason").GetString());
            using var db = TestRecords.OpenDb();
            Assert.AreEqual(1, await db.Enrollments.Where(x => x.ClassId == classId && x.Status == "active").SumAsync(x => x.Seats));
            Assert.AreEqual(5, await db.Passes.Where(x => x.UserId == user1 || x.UserId == user2).SumAsync(x => x.RemainingVisits));
        }
        finally { foreach (var response in responses) response.Dispose(); }
    }

    [TestMethod]
    public async Task ConcurrentBookingsAcrossClasses_CannotOverspendOnePass()
    {
        var (userId, _, class1, class2) = await SeedUserTwoClassesAsync(passVisits: 1);
        var responses = await StartTogether(
            () => BookAsync(userId, class1, 1, Guid.NewGuid().ToString("N")),
            () => BookAsync(userId, class2, 1, Guid.NewGuid().ToString("N")));
        try
        {
            CollectionAssert.AreEquivalent(new[] { HttpStatusCode.Created, HttpStatusCode.Conflict }, responses.Select(x => x.StatusCode).ToArray());
            var failed = responses.Single(x => x.StatusCode == HttpStatusCode.Conflict);
            using var error = System.Text.Json.JsonDocument.Parse(await failed.Content.ReadAsStringAsync());
            Assert.AreEqual("pass-exhausted", error.RootElement.GetProperty("reason").GetString());
            using var db = TestRecords.OpenDb();
            Assert.AreEqual(0, (await db.Passes.SingleAsync(x => x.UserId == userId)).RemainingVisits);
            Assert.AreEqual(1, await db.Enrollments.Where(x => x.UserId == userId && x.Status == "active").SumAsync(x => x.Seats));
        }
        finally { foreach (var response in responses) response.Dispose(); }
    }

    [TestMethod]
    public async Task ConcurrentSameIdempotencyKey_CreatesAndChargesOnlyOnce()
    {
        var (user1, _, classId, _) = await SeedAsync(capacity: 5, occupied: 0, passVisits: 5);
        var key = Guid.NewGuid().ToString("N");
        var responses = await StartTogether(() => BookAsync(user1, classId, 2, key), () => BookAsync(user1, classId, 2, key));
        try
        {
            Assert.IsTrue(responses.All(x => x.StatusCode == HttpStatusCode.Created));
            Assert.AreEqual(await responses[0].Content.ReadAsStringAsync(), await responses[1].Content.ReadAsStringAsync());
            using var db = TestRecords.OpenDb();
            Assert.AreEqual(1, await db.Enrollments.CountAsync(x => x.UserId == user1 && x.ClassId == classId));
            Assert.AreEqual(3, (await db.Passes.SingleAsync(x => x.UserId == user1)).RemainingVisits);
        }
        finally { foreach (var response in responses) response.Dispose(); }
    }

    [TestMethod]
    public async Task ConcurrentCancellation_RefundsOnlyOnce()
    {
        var (userId, _, classId, enrollmentId) = await SeedAsync(capacity: 3, occupied: 2, passVisits: 3);
        var responses = await StartTogether(() => CancelAsync(userId, enrollmentId), () => CancelAsync(userId, enrollmentId));
        try
        {
            Assert.IsTrue(responses.All(x => x.StatusCode == HttpStatusCode.OK));
            foreach (var response in responses)
            {
                using var body = System.Text.Json.JsonDocument.Parse(await response.Content.ReadAsStringAsync());
                Assert.AreEqual(2, body.RootElement.GetProperty("refundedVisits").GetInt32());
            }
            using var db = TestRecords.OpenDb();
            Assert.AreEqual(5, (await db.Passes.SingleAsync(x => x.UserId == userId)).RemainingVisits);
            Assert.AreEqual("cancelled", (await db.Enrollments.SingleAsync(x => x.Id == enrollmentId)).Status);
            Assert.AreEqual(0, await db.Enrollments.Where(x => x.ClassId == classId && x.Status == "active").SumAsync(x => x.Seats));
        }
        finally { foreach (var response in responses) response.Dispose(); }
    }

    [TestMethod]
    public async Task ConcurrentSeatChanges_LeaveOneValidSerializedResult()
    {
        var (userId, _, classId, enrollmentId) = await SeedAsync(capacity: 6, occupied: 1, passVisits: 5);
        var responses = await StartTogether(() => ChangeAsync(userId, enrollmentId, 2), () => ChangeAsync(userId, enrollmentId, 3));
        try
        {
            Assert.IsTrue(responses.All(x => x.StatusCode == HttpStatusCode.OK));
            using var db = TestRecords.OpenDb();
            var seats = (await db.Enrollments.SingleAsync(x => x.Id == enrollmentId)).Seats;
            Assert.IsTrue(seats is 2 or 3);
            Assert.AreEqual(6 - seats, (await db.Passes.SingleAsync(x => x.UserId == userId)).RemainingVisits);
            Assert.AreEqual(seats, await db.Enrollments.Where(x => x.ClassId == classId && x.Status == "active").SumAsync(x => x.Seats));
        }
        finally { foreach (var response in responses) response.Dispose(); }
    }

    [TestMethod]
    public async Task ConcurrentSeatChangeAndCancellation_CommitConsistentFinalState()
    {
        var (userId, _, _, enrollmentId) = await SeedAsync(capacity: 6, occupied: 2, passVisits: 4);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var responses = await StartTogether(() => ChangeAsync(userId, enrollmentId, 3, cts.Token), () => CancelAsync(userId, enrollmentId, cts.Token));
        try
        {
            Assert.AreEqual(HttpStatusCode.OK, responses.Single(x => x.RequestMessage?.RequestUri?.AbsolutePath.EndsWith("/cancel") == true).StatusCode);
            Assert.IsTrue(responses.All(x => x.StatusCode is HttpStatusCode.OK or HttpStatusCode.Conflict));
            using var db = TestRecords.OpenDb();
            Assert.AreEqual("cancelled", (await db.Enrollments.SingleAsync(x => x.Id == enrollmentId)).Status);
            Assert.AreEqual(6, (await db.Passes.SingleAsync(x => x.UserId == userId)).RemainingVisits);
        }
        finally { foreach (var response in responses) response.Dispose(); }
    }

    [TestMethod]
    public async Task ConcurrentWaitlistInsertions_EnforceOneActiveEntry()
    {
        var (_, userId, classId, _) = await SeedAsync(capacity: 1, occupied: 1, passVisits: 3);
        var responses = await StartTogether(() => JoinAsync(userId, classId, Guid.NewGuid().ToString("N")), () => JoinAsync(userId, classId, Guid.NewGuid().ToString("N")));
        try
        {
            CollectionAssert.AreEquivalent(new[] { HttpStatusCode.Created, HttpStatusCode.Conflict }, responses.Select(x => x.StatusCode).ToArray());
            using var db = TestRecords.OpenDb();
            Assert.AreEqual(1, await db.WaitlistEntries.CountAsync(x => x.UserId == userId && x.ClassId == classId && x.Status == "waiting"));
        }
        finally { foreach (var response in responses) response.Dispose(); }
    }

    [TestMethod]
    public async Task OrdinaryBookingRacingWithPromotion_PreservesCapacityAndPromotesOldestWaiter()
    {
        var (ownerId, bookerId, classId, enrollmentId) = await SeedAsync(capacity: 2, occupied: 2, passVisits: 3);
        var waiterId = await CreateUserAsync(3);
        var waitEntry = await CreateWaiterAsync(waiterId, classId);
        var responses = await StartTogether(() => CancelAsync(ownerId, enrollmentId), () => BookAsync(bookerId, classId, 1, Guid.NewGuid().ToString("N")));
        try
        {
            Assert.AreEqual(HttpStatusCode.OK, responses[0].StatusCode);
            Assert.IsTrue(responses[1].StatusCode is HttpStatusCode.Created or HttpStatusCode.Conflict);
            using var db = TestRecords.OpenDb();
            Assert.AreEqual("promoted", (await db.WaitlistEntries.SingleAsync(x => x.Id == waitEntry)).Status);
            var expectedOccupied = responses[1].StatusCode == HttpStatusCode.Created ? 2 : 1;
            Assert.AreEqual(expectedOccupied, await db.Enrollments.Where(x => x.ClassId == classId && x.Status == "active").SumAsync(x => x.Seats));
        }
        finally { foreach (var response in responses) response.Dispose(); }
    }

    [TestMethod]
    public async Task SameWaiterPromotedOnTwoClasses_UsesSharedPassWithoutLostUpdates()
    {
        var now = DateTimeOffset.UtcNow.AddMinutes(-1);
        _factory.Clock.SetUtcNow(now);
        long ownerA, ownerB, waiter, classX, classY, enrollmentA, enrollmentB;
        await using (var db = TestRecords.OpenDb())
        {
            ownerA = await TestRecords.CreateUserAsync(db, 3, DateOnly.FromDateTime(now.UtcDateTime).AddDays(3));
            ownerB = await TestRecords.CreateUserAsync(db, 3, DateOnly.FromDateTime(now.UtcDateTime).AddDays(3));
            waiter = await TestRecords.CreateUserAsync(db, 2, DateOnly.FromDateTime(now.UtcDateTime).AddDays(3));
            classX = await TestRecords.CreateClassAsync(db, now.AddHours(3).UtcDateTime, capacity: 1);
            classY = await TestRecords.CreateClassAsync(db, now.AddHours(3).UtcDateTime, capacity: 1);
            enrollmentA = await TestRecords.CreateEnrollmentAsync(db, ownerA, classX, 1, now.UtcDateTime);
            enrollmentB = await TestRecords.CreateEnrollmentAsync(db, ownerB, classY, 1, now.UtcDateTime);
            await TestRecords.CreateWaitlistAsync(db, waiter, classX, 1, now.UtcDateTime);
            await TestRecords.CreateWaitlistAsync(db, waiter, classY, 1, now.UtcDateTime);
        }

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var responses = await StartTogether(() => CancelAsync(ownerA, enrollmentA, timeout.Token), () => CancelAsync(ownerB, enrollmentB, timeout.Token));
        try
        {
            Assert.IsTrue(responses.All(x => x.StatusCode == HttpStatusCode.OK));
            using var db = TestRecords.OpenDb();
            Assert.AreEqual(2, await db.WaitlistEntries.CountAsync(x => x.UserId == waiter && x.Status == "promoted"));
            Assert.AreEqual(0, (await db.Passes.SingleAsync(x => x.UserId == waiter)).RemainingVisits);
            Assert.AreEqual(1, await db.Enrollments.Where(x => x.ClassId == classX && x.Status == "active").SumAsync(x => x.Seats));
            Assert.AreEqual(1, await db.Enrollments.Where(x => x.ClassId == classY && x.Status == "active").SumAsync(x => x.Seats));
        }
        finally { foreach (var response in responses) response.Dispose(); }
    }

    [TestMethod]
    public async Task CrossedWaitlistPromotions_CompleteWithoutDeadlockAndPreserveInvariants()
    {
        var now = DateTimeOffset.UtcNow.AddMinutes(-1);
        _factory.Clock.SetUtcNow(now);
        long userA, userB, classX, classY, enrollmentA, enrollmentB;
        await using (var db = TestRecords.OpenDb())
        {
            userA = await TestRecords.CreateUserAsync(db, 3, DateOnly.FromDateTime(now.UtcDateTime).AddDays(3));
            userB = await TestRecords.CreateUserAsync(db, 3, DateOnly.FromDateTime(now.UtcDateTime).AddDays(3));
            classX = await TestRecords.CreateClassAsync(db, now.AddHours(3).UtcDateTime, capacity: 1);
            classY = await TestRecords.CreateClassAsync(db, now.AddHours(3).UtcDateTime, capacity: 1);
            enrollmentA = await TestRecords.CreateEnrollmentAsync(db, userA, classX, 1, now.UtcDateTime);
            enrollmentB = await TestRecords.CreateEnrollmentAsync(db, userB, classY, 1, now.UtcDateTime);
            await TestRecords.CreateWaitlistAsync(db, userA, classY, 1, now.UtcDateTime);
            await TestRecords.CreateWaitlistAsync(db, userB, classX, 1, now.UtcDateTime);
        }
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var responses = await StartTogether(() => CancelAsync(userA, enrollmentA, timeout.Token), () => CancelAsync(userB, enrollmentB, timeout.Token));
        try
        {
            Assert.IsTrue(responses.All(x => x.StatusCode == HttpStatusCode.OK));
            using var db = TestRecords.OpenDb();
            foreach (var classId in new[] { classX, classY })
                Assert.IsTrue(await db.Enrollments.Where(x => x.ClassId == classId && x.Status == "active").SumAsync(x => x.Seats) <= 1);
            Assert.IsTrue(await db.Passes.AllAsync(x => x.RemainingVisits >= 0));
            Assert.AreEqual(2, await db.WaitlistEntries.CountAsync(x => (x.UserId == userA || x.UserId == userB) && x.Status == "promoted"));
        }
        finally { foreach (var response in responses) response.Dispose(); }
    }

    private async Task<(long User1, long User2, long ClassId, long EnrollmentId)> SeedAsync(int capacity, int occupied, int passVisits)
    {
        var now = DateTimeOffset.UtcNow.AddMinutes(-1);
        _factory.Clock.SetUtcNow(now);
        await using var db = TestRecords.OpenDb();
        var user1 = await TestRecords.CreateUserAsync(db, passVisits, DateOnly.FromDateTime(now.UtcDateTime).AddDays(3));
        var user2 = await TestRecords.CreateUserAsync(db, passVisits, DateOnly.FromDateTime(now.UtcDateTime).AddDays(3));
        var classId = await TestRecords.CreateClassAsync(db, now.AddDays(1).UtcDateTime, capacity);
        var enrollmentId = occupied == 0 ? 0 : await TestRecords.CreateEnrollmentAsync(db, user1, classId, occupied, now.UtcDateTime);
        return (user1, user2, classId, enrollmentId);
    }

    private async Task<(long UserId, long OtherId, long Class1, long Class2)> SeedUserTwoClassesAsync(int passVisits)
    {
        var now = DateTimeOffset.UtcNow.AddMinutes(-1);
        _factory.Clock.SetUtcNow(now);
        await using var db = TestRecords.OpenDb();
        var userId = await TestRecords.CreateUserAsync(db, passVisits, DateOnly.FromDateTime(now.UtcDateTime).AddDays(3));
        var other = await TestRecords.CreateUserAsync(db, 3, DateOnly.FromDateTime(now.UtcDateTime).AddDays(3));
        var class1 = await TestRecords.CreateClassAsync(db, now.AddDays(1).UtcDateTime, capacity: 3);
        var class2 = await TestRecords.CreateClassAsync(db, now.AddDays(1).UtcDateTime, capacity: 3);
        return (userId, other, class1, class2);
    }

    private async Task<long> CreateUserAsync(int visits)
    {
        await using var db = TestRecords.OpenDb();
        return await TestRecords.CreateUserAsync(db, visits, DateOnly.FromDateTime(_factory.Clock.GetUtcNow().UtcDateTime).AddDays(3));
    }

    private async Task<long> CreateWaiterAsync(long userId, long classId)
    {
        await using var db = TestRecords.OpenDb();
        return await TestRecords.CreateWaitlistAsync(db, userId, classId, 1, _factory.Clock.GetUtcNow().UtcDateTime);
    }

    private async Task<HttpResponseMessage> BookAsync(long userId, long classId, int seats, string key, CancellationToken ct = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/enrollments")
        {
            Content = Json($"{{\"classId\":{classId},\"seats\":{seats}}}")
        };
        request.Headers.Authorization = new("Bearer", CreateToken(userId));
        request.Headers.Add("Idempotency-Key", key);
        return await _client.SendAsync(request, ct);
    }

    private async Task<HttpResponseMessage> CancelAsync(long userId, long id, CancellationToken ct = default) =>
        await SendAuthorizedAsync(HttpMethod.Post, $"/enrollments/{id}/cancel", userId, null, ct);

    private async Task<HttpResponseMessage> ChangeAsync(long userId, long id, int seats, CancellationToken ct = default) =>
        await SendAuthorizedAsync(HttpMethod.Post, $"/enrollments/{id}/seats", userId, Json($"{{\"seats\":{seats}}}"), ct);

    private async Task<HttpResponseMessage> JoinAsync(long userId, long classId, string key)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/enrollments/waitlist")
        {
            Content = Json($"{{\"classId\":{classId},\"seats\":1}}")
        };
        request.Headers.Authorization = new("Bearer", CreateToken(userId));
        request.Headers.Add("Idempotency-Key", key);
        return await _client.SendAsync(request);
    }

    private async Task<HttpResponseMessage> SendAuthorizedAsync(HttpMethod method, string path, long userId, HttpContent? content, CancellationToken ct)
    {
        var request = new HttpRequestMessage(method, path) { Content = content };
        request.Headers.Authorization = new("Bearer", CreateToken(userId));
        return await _client.SendAsync(request, ct);
    }

    private static StringContent Json(string body) => new(body, Encoding.UTF8, "application/json");

    private static async Task<HttpResponseMessage[]> StartTogether(params Func<Task<HttpResponseMessage>>[] operations)
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var tasks = operations.Select(async operation =>
        {
            await gate.Task;
            return await operation();
        }).ToArray();
        gate.SetResult();
        return await Task.WhenAll(tasks);
    }

    private static string CreateToken(long userId)
    {
        const string key = "5f2a9c41e7b84d0ba63c8e19d472af5c0916b3ed7c8241a5fe36b90d4c17e28a";
        var claims = new[] { new Claim(ClaimTypes.NameIdentifier, userId.ToString()), new Claim(ClaimTypes.Role, "user") };
        var token = new JwtSecurityToken("club-api", "club-api", claims, DateTime.UtcNow, DateTime.UtcNow.AddMinutes(10),
            new SigningCredentials(new SymmetricSecurityKey(Encoding.UTF8.GetBytes(key)), SecurityAlgorithms.HmacSha256));
        return new JwtSecurityTokenHandler().WriteToken(token);
    }
}
