using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Security.Claims;
using System.Text;
using DataAccessLayer;
using DataAccessLayer.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;

namespace WebApi.Tests;

[TestClass]
public sealed class EnrollmentContractTests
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
    public async Task AllEnrollmentRoutes_RequireAuthentication()
    {
        var requests = new (HttpMethod Method, string Path, HttpContent? Body)[]
        {
            (HttpMethod.Post, "/enrollments", Json("{\"classId\":1,\"seats\":1}")),
            (HttpMethod.Post, "/enrollments/1/seats", Json("{\"seats\":1}")),
            (HttpMethod.Post, "/enrollments/1/cancel", null),
            (HttpMethod.Get, "/enrollments/1", null),
            (HttpMethod.Get, "/schedule?from=2030-01-01T00:00:00Z&to=2030-01-02T00:00:00Z", null),
            (HttpMethod.Get, "/analytics/load?from=2030-01-01&to=2030-01-02", null),
            (HttpMethod.Post, "/enrollments/waitlist", Json("{\"classId\":1,\"seats\":1}")),
            (HttpMethod.Post, "/enrollments/waitlist/1/cancel", null)
        };

        foreach (var (method, path, body) in requests)
        {
            using var request = new HttpRequestMessage(method, path) { Content = body };
            using var response = await _client.SendAsync(request);
            Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode, $"{method} {path}");
        }
    }

    [TestMethod]
    public async Task EnrollmentRoutes_RejectNonNumericIdentifiers()
    {
        _client.DefaultRequestHeaders.Authorization = new("Bearer", CreateToken(9_000_001, "user"));
        var paths = new[]
        {
            "/enrollments/not-a-number", "/enrollments/not-a-number/seats",
            "/enrollments/not-a-number/cancel", "/enrollments/waitlist/not-a-number/cancel"
        };

        foreach (var path in paths)
        {
            using var request = path.EndsWith("/not-a-number")
                ? new HttpRequestMessage(HttpMethod.Get, path)
                : new HttpRequestMessage(HttpMethod.Post, path) { Content = path.EndsWith("/seats") ? Json("{\"seats\":1}") : null };
            using var response = await _client.SendAsync(request);
            Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode, path);
        }
    }

    [TestMethod]
    public async Task RequiredBodiesFieldsAndIdempotencyHeaderAreValidated()
    {
        _client.DefaultRequestHeaders.Authorization = new("Bearer", CreateToken(TestRecords.NewUniqueUserId(), "user"));
        var requests = new (string Body, string? Key)[]
        {
            ("{\"classId\":1,\"seats\":1}", null),
            ("{\"classId\":1,\"seats\":1}", "   "),
            ("{\"seats\":1}", "missing-class"),
            ("{\"classId\":1}", "missing-seats"),
            ("{invalid", "malformed-json"),
            ("", "missing-body")
        };

        foreach (var (body, key) in requests)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "/enrollments")
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            };
            if (key is not null) request.Headers.Add("Idempotency-Key", key);
            using var response = await _client.SendAsync(request);
            Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode, $"body={body}, key={key}");
        }
    }

    [TestMethod]
    public async Task NumericMissingEnrollmentIdsReturnNotFound()
    {
        _client.DefaultRequestHeaders.Authorization = new("Bearer", CreateToken(TestRecords.NewUniqueUserId(), "user"));
        using var card = await _client.GetAsync("/enrollments/9223372036854775807");
        Assert.AreEqual(HttpStatusCode.NotFound, card.StatusCode);
        using var change = await _client.PostAsync("/enrollments/9223372036854775807/seats", Json("{\"seats\":1}"));
        Assert.AreEqual(HttpStatusCode.NotFound, change.StatusCode);
        using var cancel = await _client.PostAsync("/enrollments/9223372036854775807/cancel", null);
        Assert.AreEqual(HttpStatusCode.NotFound, cancel.StatusCode);
        using var waitlistCancel = await _client.PostAsync("/enrollments/waitlist/9223372036854775807/cancel", null);
        Assert.AreEqual(HttpStatusCode.NotFound, waitlistCancel.StatusCode);
    }

    [TestMethod]
    public async Task OneUserMayHoldMultipleIndependentActiveEnrollmentsForSameClass()
    {
        var (userId, classId, initialVisits) = await SeedBookableClassAsync();
        _client.DefaultRequestHeaders.Authorization = new("Bearer", CreateToken(userId, "user"));
        foreach (var key in new[] { Guid.NewGuid().ToString("N"), Guid.NewGuid().ToString("N") })
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "/enrollments")
            {
                Content = Json($"{{\"classId\":{classId},\"seats\":1}}")
            };
            request.Headers.Add("Idempotency-Key", key);
            using var response = await _client.SendAsync(request);
            Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        }

        await using var db = CreateDbContext();
        Assert.AreEqual(2, await db.Enrollments.CountAsync(x => x.UserId == userId && x.ClassId == classId && x.Status == "active"));
        Assert.AreEqual(initialVisits - 2, (await db.Passes.SingleAsync(x => x.UserId == userId)).RemainingVisits);
    }

    [TestMethod]
    public async Task Analytics_IsForbiddenForRegularUsers()
    {
        _client.DefaultRequestHeaders.Authorization = new("Bearer", CreateToken(9_000_002, "user"));
        using var response = await _client.GetAsync("/analytics/load?from=2030-01-01&to=2030-01-02");
        Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [TestMethod]
    public async Task Schedule_AcceptsAuthorizedUtcPeriod_AndReturnsContractEnvelope()
    {
        _client.DefaultRequestHeaders.Authorization = new("Bearer", CreateToken(9_000_003, "user"));
        using var response = await _client.GetAsync("/schedule?from=2030-01-01T00:00:00Z&to=2030-01-02T00:00:00Z&limit=1");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        using var json = System.Text.Json.JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        CollectionAssert.AreEquivalent(new[] { "items", "continuationToken" },
            json.RootElement.EnumerateObject().Select(x => x.Name).ToArray());
    }

    [TestMethod]
    public async Task EnrollmentCard_IncludesClubCancelledClass()
    {
        var (userId, enrollmentId) = await SeedCancelledClassEnrollmentAsync();
        _client.DefaultRequestHeaders.Authorization = new("Bearer", CreateToken(userId, "user"));

        using var response = await _client.GetAsync($"/enrollments/{enrollmentId}");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        using var json = System.Text.Json.JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.IsTrue(json.RootElement.GetProperty("class").GetProperty("isCancelled").GetBoolean());
        Assert.AreEqual("active", json.RootElement.GetProperty("status").GetString());
        Assert.AreEqual("Room", json.RootElement.GetProperty("class").GetProperty("room").GetProperty("name").GetString());
    }

    [TestMethod]
    public async Task CreateEnrollment_ChargesRequestedSeatsAndIgnoresUnknownRequestFields()
    {
        var (userId, classId, initialVisits) = await SeedBookableClassAsync();
        _client.DefaultRequestHeaders.Authorization = new("Bearer", CreateToken(userId, "user"));
        var key = "long-key-" + new string('k', 2048);
        using var request = new HttpRequestMessage(HttpMethod.Post, "/enrollments")
        {
            Content = Json($"{{\"classId\":{classId},\"seats\":2,\"unexpected\":\"ignored\"}}")
        };
        request.Headers.Add("Idempotency-Key", key);

        using var response = await _client.SendAsync(request);
        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        using var json = System.Text.Json.JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        CollectionAssert.AreEquivalent(new[] { "id", "classId", "seats", "status", "createdAt" },
            json.RootElement.EnumerateObject().Select(x => x.Name).ToArray());
        Assert.AreEqual(2, json.RootElement.GetProperty("seats").GetInt32());
        Assert.AreEqual("active", json.RootElement.GetProperty("status").GetString());
        var firstResponseBody = await response.Content.ReadAsStringAsync();

        using var replayRequest = new HttpRequestMessage(HttpMethod.Post, "/enrollments")
        {
            Content = Json($"{{\"classId\":{classId},\"seats\":2}}")
        };
        replayRequest.Headers.Add("Idempotency-Key", key);
        using var replayResponse = await _client.SendAsync(replayRequest);
        Assert.AreEqual(HttpStatusCode.Created, replayResponse.StatusCode);
        Assert.AreEqual(firstResponseBody, await replayResponse.Content.ReadAsStringAsync());

        using var changedPayload = new HttpRequestMessage(HttpMethod.Post, "/enrollments")
        {
            Content = Json($"{{\"classId\":{classId},\"seats\":3}}")
        };
        changedPayload.Headers.Add("Idempotency-Key", key);
        using var keyConflict = await _client.SendAsync(changedPayload);
        Assert.AreEqual(HttpStatusCode.Conflict, keyConflict.StatusCode);
        using (var conflict = System.Text.Json.JsonDocument.Parse(await keyConflict.Content.ReadAsStringAsync()))
            Assert.AreEqual("idempotency-key-reused", conflict.RootElement.GetProperty("reason").GetString());

        using var change = await _client.PostAsync($"/enrollments/{json.RootElement.GetProperty("id").GetInt64()}/seats", Json("{\"seats\":3}"));
        Assert.AreEqual(HttpStatusCode.OK, change.StatusCode);
        using var cancellation = await _client.PostAsync($"/enrollments/{json.RootElement.GetProperty("id").GetInt64()}/cancel", null);
        Assert.AreEqual(HttpStatusCode.OK, cancellation.StatusCode);
        using var replayAfterMutation = new HttpRequestMessage(HttpMethod.Post, "/enrollments")
        {
            Content = Json($"{{\"classId\":{classId},\"seats\":2}}")
        };
        replayAfterMutation.Headers.Add("Idempotency-Key", key);
        using var oldResponse = await _client.SendAsync(replayAfterMutation);
        Assert.AreEqual(HttpStatusCode.Created, oldResponse.StatusCode);
        Assert.AreEqual(firstResponseBody, await oldResponse.Content.ReadAsStringAsync());

        await using var db = CreateDbContext();
        var pass = await db.Passes.SingleAsync(x => x.UserId == userId);
        Assert.AreEqual(initialVisits, pass.RemainingVisits);
        Assert.AreEqual(1, await db.Enrollments.CountAsync(x => x.UserId == userId && x.ClassId == classId));
    }

    [DataTestMethod]
    [DataRow("capacity-exceeded")]
    [DataRow("pass-exhausted")]
    [DataRow("pass-expired")]
    [DataRow("class-started")]
    [DataRow("class-cancelled")]
    public async Task CreateEnrollment_ConflictReasonsLeavePassAndBookingsUnchanged(string reason)
    {
        var (userId, classId, initialVisits) = await SeedBookingConflictAsync(reason);
        _client.DefaultRequestHeaders.Authorization = new("Bearer", CreateToken(userId, "user"));
        using var request = new HttpRequestMessage(HttpMethod.Post, "/enrollments")
        {
            Content = Json($"{{\"classId\":{classId},\"seats\":{(reason == "capacity-exceeded" ? 2 : 1)}}}")
        };
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString("N"));

        using var response = await _client.SendAsync(request);
        Assert.AreEqual(HttpStatusCode.Conflict, response.StatusCode);
        using var error = System.Text.Json.JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.AreEqual(reason, error.RootElement.GetProperty("reason").GetString());

        await using var db = CreateDbContext();
        Assert.AreEqual(initialVisits, (await db.Passes.SingleAsync(x => x.UserId == userId)).RemainingVisits);
        Assert.AreEqual(0, await db.Enrollments.CountAsync(x => x.UserId == userId && x.ClassId == classId));
    }

    private static StringContent Json(string value) => new(value, Encoding.UTF8, "application/json");

    private static ClubDbContext CreateDbContext() => new(new DbContextOptionsBuilder<ClubDbContext>()
        .UseNpgsql(TestDatabase.PostgresConnectionString).Options);

    private static async Task<(long UserId, long ClassId, int Visits)> SeedBookableClassAsync()
    {
        await using var db = CreateDbContext();
        var room = new Room { Name = "Test room " + Guid.NewGuid().ToString("N") };
        var user = NewUser();
        db.AddRange(room, user);
        await db.SaveChangesAsync();
        const int visits = 6;
        db.Passes.Add(new Pass { UserId = user.Id, RemainingVisits = visits, ValidUntil = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(2) });
        var scheduledClass = new DataAccessLayer.Entities.Class
        {
            RoomId = room.Id, Title = "Test class", StartsAt = DateTime.UtcNow.AddDays(2), DurationMinutes = 45,
            Capacity = 5, IsCancelled = false
        };
        db.Classes.Add(scheduledClass);
        await db.SaveChangesAsync();
        return (user.Id, scheduledClass.Id, visits);
    }

    private static async Task<(long UserId, long ClassId, int Visits)> SeedBookingConflictAsync(string reason)
    {
        await using var db = CreateDbContext();
        var room = new Room { Name = "Conflict room " + Guid.NewGuid().ToString("N") };
        var user = NewUser();
        db.AddRange(room, user);
        await db.SaveChangesAsync();
        var visits = reason == "pass-exhausted" ? 0 : 6;
        var validUntil = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(reason == "pass-expired" ? -1 : 2);
        db.Passes.Add(new Pass { UserId = user.Id, RemainingVisits = visits, ValidUntil = validUntil });
        var scheduledClass = new DataAccessLayer.Entities.Class
        {
            RoomId = room.Id, Title = "Conflict class", StartsAt = DateTime.UtcNow.AddHours(reason == "class-started" ? -1 : 48),
            DurationMinutes = 45, Capacity = reason == "capacity-exceeded" ? 1 : 5, IsCancelled = reason == "class-cancelled"
        };
        db.Classes.Add(scheduledClass);
        await db.SaveChangesAsync();
        return (user.Id, scheduledClass.Id, visits);
    }

    private static async Task<(long UserId, long EnrollmentId)> SeedCancelledClassEnrollmentAsync()
    {
        await using var db = CreateDbContext();
        var room = new Room { Name = "Room" };
        var user = NewUser();
        db.AddRange(room, user);
        await db.SaveChangesAsync();
        db.Passes.Add(new Pass { UserId = user.Id, RemainingVisits = 3, ValidUntil = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(2) });
        var scheduledClass = new DataAccessLayer.Entities.Class
        {
            RoomId = room.Id, Title = "Cancelled class", StartsAt = DateTime.UtcNow.AddDays(1), DurationMinutes = 45,
            Capacity = 5, IsCancelled = true
        };
        db.Classes.Add(scheduledClass);
        await db.SaveChangesAsync();
        var enrollment = new Enrollment { UserId = user.Id, ClassId = scheduledClass.Id, Seats = 1, Status = "active", CreatedAt = DateTime.UtcNow };
        db.Enrollments.Add(enrollment);
        await db.SaveChangesAsync();
        return (user.Id, enrollment.Id);
    }

    private static User NewUser() => new()
    {
        Id = TestRecords.NewUniqueUserId(), Email = "test-" + Guid.NewGuid().ToString("N") + "@club.test", PasswordHash = "unused", Role = "user", CreatedAt = DateTime.UtcNow
        };
    private static string CreateToken(long userId, string role)
    {
        const string key = "5f2a9c41e7b84d0ba63c8e19d472af5c0916b3ed7c8241a5fe36b90d4c17e28a";
        var claims = new[]
        {
            new Claim(ClaimTypes.NameIdentifier, userId.ToString()),
            new Claim(ClaimTypes.Role, role)
        };
        var token = new JwtSecurityToken("club-api", "club-api", claims, DateTime.UtcNow,
            DateTime.UtcNow.AddMinutes(10), new SigningCredentials(new SymmetricSecurityKey(Encoding.UTF8.GetBytes(key)), SecurityAlgorithms.HmacSha256));
        return new JwtSecurityTokenHandler().WriteToken(token);
    }
}
