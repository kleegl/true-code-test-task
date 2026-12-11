using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Security.Claims;
using System.Text;
using DataAccessLayer;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;

namespace WebApi.Tests;

[TestClass]
public sealed class ScheduleAnalyticsTests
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
    public async Task Schedule_UsesHalfOpenUtcRangeAndAggregatesAllActiveUserBookings()
    {
        var (userId, startId, hiddenId, roomId) = await SeedScheduleAggregateAsync();
        Authorize(userId);
        using var response = await _client.GetAsync("/schedule?from=2035-01-01T00:00:00Z&to=2035-01-02T00:00:00Z&roomId=" + roomId);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        using var json = System.Text.Json.JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var items = json.RootElement.GetProperty("items").EnumerateArray().ToArray();
        Assert.AreEqual(2, items.Length);
        Assert.AreEqual(startId, items[0].GetProperty("classId").GetInt64());
        Assert.AreEqual("2035-01-01T00:00:00Z", items[0].GetProperty("startsAt").GetDateTime().ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'"));
        Assert.AreEqual(3, items[0].GetProperty("mySeats").GetInt32());
        Assert.AreEqual(3, items[0].GetProperty("freeSeats").GetInt32());
        CollectionAssert.DoesNotContain(items.Select(x => x.GetProperty("classId").GetInt64()).ToArray(), hiddenId);
        CollectionAssert.AreEquivalent(new[] { "classId", "title", "startsAt", "durationMinutes", "room", "capacity", "freeSeats", "mySeats" },
            items[0].EnumerateObject().Select(x => x.Name).ToArray());

        using var offset = await _client.GetAsync("/schedule?from=2035-01-01T03%3A00%3A00%2B03%3A00&to=2035-01-02T03%3A00%3A00%2B03%3A00");
        Assert.AreEqual(HttpStatusCode.OK, offset.StatusCode);
        using var offsetJson = System.Text.Json.JsonDocument.Parse(await offset.Content.ReadAsStringAsync());
        Assert.IsTrue(offsetJson.RootElement.GetProperty("items").EnumerateArray().Any(x => x.GetProperty("classId").GetInt64() == startId));

        using var emptyRoom = await _client.GetAsync("/schedule?from=2035-01-01T00:00:00Z&to=2035-01-02T00:00:00Z&roomId=9223372036854775807");
        Assert.AreEqual(0, System.Text.Json.JsonDocument.Parse(await emptyRoom.Content.ReadAsStringAsync()).RootElement.GetProperty("items").GetArrayLength());

        using var emptyPeriod = await _client.GetAsync("/schedule?from=2050-01-01T00:00:00Z&to=2050-01-02T00:00:00Z");
        using var emptyJson = System.Text.Json.JsonDocument.Parse(await emptyPeriod.Content.ReadAsStringAsync());
        Assert.AreEqual(0, emptyJson.RootElement.GetProperty("items").GetArrayLength());
    }

    [TestMethod]
    public async Task Schedule_KeysetPaginationHasNoDuplicateOrMissingIdsForTiedStarts()
    {
        var userId = await CreateUserAsync(5);
        var start = new DateTime(2036, 6, 1, 10, 0, 0, DateTimeKind.Utc);
        long[] ids;
        await using (var db = TestRecords.OpenDb())
        {
            var room = await TestRecords.CreateRoomAsync(db);
            ids = new long[5];
            for (var i = 0; i < ids.Length; i++)
                ids[i] = await TestRecords.CreateClassInRoomAsync(db, room, start, 8, title: $"Tie {i}");
        }
        Authorize(userId);
        var found = new List<long>();
        string? token = null;
        var pageSize = 2;
        do
        {
            var suffix = token is null ? "" : "&continuationToken=" + Uri.EscapeDataString(token);
            using var page = await _client.GetAsync($"/schedule?from=2036-06-01T00:00:00Z&to=2036-06-02T00:00:00Z&limit={pageSize}{suffix}");
            Assert.AreEqual(HttpStatusCode.OK, page.StatusCode);
            using var json = System.Text.Json.JsonDocument.Parse(await page.Content.ReadAsStringAsync());
            found.AddRange(json.RootElement.GetProperty("items").EnumerateArray().Select(x => x.GetProperty("classId").GetInt64()));
            token = json.RootElement.GetProperty("continuationToken").GetString();
            pageSize = 1;
        } while (token is not null);
        CollectionAssert.AreEqual(ids.Order().ToArray(), found.ToArray());
    }

    [TestMethod]
    public async Task Schedule_RejectsMalformedOrMismatchedContinuationAndInvalidLimits()
    {
        Authorize(TestRecords.NewUniqueUserId());
        await using (var db = TestRecords.OpenDb())
        {
            var room = await TestRecords.CreateRoomAsync(db);
            await TestRecords.CreateClassInRoomAsync(db, room, new DateTime(2036, 6, 1, 10, 0, 0, DateTimeKind.Utc));
            await TestRecords.CreateClassInRoomAsync(db, room, new DateTime(2036, 6, 1, 11, 0, 0, DateTimeKind.Utc));
        }
        var prefix = "/schedule?from=2036-06-01T00:00:00Z&to=2036-06-02T00:00:00Z";
        foreach (var query in new[]
        {
            prefix + "&continuationToken=%%%", prefix + "&limit=0", prefix + "&limit=101",
            "/schedule?from=2036-06-01T00:00:00Z&to=2036-06-01T00:00:00Z", prefix + "&roomId=abc"
        })
        {
            using var response = await _client.GetAsync(query);
            Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode, query);
        }

        using var first = await _client.GetAsync(prefix + "&limit=1");
        using var firstJson = System.Text.Json.JsonDocument.Parse(await first.Content.ReadAsStringAsync());
        var continuation = firstJson.RootElement.GetProperty("continuationToken").GetString();
        if (continuation is not null)
        {
            using var mismatch = await _client.GetAsync(prefix + "&roomId=123&continuationToken=" + Uri.EscapeDataString(continuation));
            Assert.AreEqual(HttpStatusCode.BadRequest, mismatch.StatusCode);
        }
    }

    [TestMethod]
    public async Task Analytics_GroupsUtcDayAndRoomWithoutMultiplyingCountsOrCapacity()
    {
        var adminId = await CreateUserAsync(5, "admin");
        long roomId;
        long classOne;
        long classTwo;
        await using (var db = TestRecords.OpenDb())
        {
            roomId = await TestRecords.CreateRoomAsync(db, "Analytics room");
            var bookingOwner = await TestRecords.CreateUserAsync(db, 10, DateOnly.FromDateTime(DateTime.UtcNow).AddDays(30));
            var utcStart = new DateTime(2037, 2, 1, 23, 30, 0, DateTimeKind.Utc);
            classOne = await TestRecords.CreateClassInRoomAsync(db, roomId, utcStart, capacity: 10);
            classTwo = await TestRecords.CreateClassInRoomAsync(db, roomId, utcStart.AddMinutes(15), capacity: 12);
            var cancelledClass = await TestRecords.CreateClassInRoomAsync(db, roomId, utcStart.AddMinutes(20), capacity: 100, cancelled: true);
            await TestRecords.CreateEnrollmentAsync(db, bookingOwner, classOne, 1, utcStart.AddDays(-1));
            await TestRecords.CreateEnrollmentAsync(db, bookingOwner, classOne, 2, utcStart.AddDays(-1));
            var cancelled = await TestRecords.CreateEnrollmentAsync(db, bookingOwner, classOne, 7, utcStart.AddDays(-1));
            (await db.Enrollments.SingleAsync(x => x.Id == cancelled)).Status = "cancelled";
            await TestRecords.CreateEnrollmentAsync(db, bookingOwner, classTwo, 2, utcStart.AddDays(-1));
            await TestRecords.CreateEnrollmentAsync(db, bookingOwner, cancelledClass, 8, utcStart.AddDays(-1));
            await db.SaveChangesAsync();
        }
        Authorize(adminId, "admin");

        using var response = await _client.GetAsync("/analytics/load?from=2037-02-01&to=2037-02-01&roomId=" + roomId);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        using var json = System.Text.Json.JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var items = json.RootElement.GetProperty("items").EnumerateArray().ToArray();
        Assert.AreEqual(1, items.Length);
        Assert.AreEqual("2037-02-01", items[0].GetProperty("date").GetString());
        Assert.AreEqual(2, items[0].GetProperty("classesCount").GetInt32());
        Assert.AreEqual(22, items[0].GetProperty("totalCapacity").GetInt32());
        Assert.AreEqual(5, items[0].GetProperty("bookedSeats").GetInt32());

        using var invalidDate = await _client.GetAsync("/analytics/load?from=2037-02-01T00%3A00%3A00Z&to=2037-02-01");
        Assert.AreEqual(HttpStatusCode.BadRequest, invalidDate.StatusCode);
        using var missingRoom = await _client.GetAsync("/analytics/load?from=2037-02-01&to=2037-02-01&roomId=9223372036854775807");
        using var missingRoomJson = System.Text.Json.JsonDocument.Parse(await missingRoom.Content.ReadAsStringAsync());
        Assert.AreEqual(0, missingRoomJson.RootElement.GetProperty("items").GetArrayLength());
    }

    private async Task<(long UserId, long StartId, long HiddenId, long RoomId)> SeedScheduleAggregateAsync()
    {
        await using var db = TestRecords.OpenDb();
        var userId = await TestRecords.CreateUserAsync(db, 10, DateOnly.FromDateTime(DateTime.UtcNow).AddDays(30));
        var otherUserId = await TestRecords.CreateUserAsync(db, 10, DateOnly.FromDateTime(DateTime.UtcNow).AddDays(30));
        var roomId = await TestRecords.CreateRoomAsync(db);
        var startId = await TestRecords.CreateClassInRoomAsync(db, roomId, new DateTime(2035, 1, 1, 0, 0, 0, DateTimeKind.Utc), capacity: 8);
        var interiorId = await TestRecords.CreateClassInRoomAsync(db, roomId, new DateTime(2035, 1, 1, 12, 0, 0, DateTimeKind.Utc), capacity: 5);
        var endId = await TestRecords.CreateClassInRoomAsync(db, roomId, new DateTime(2035, 1, 2, 0, 0, 0, DateTimeKind.Utc), capacity: 6);
        var hiddenId = await TestRecords.CreateClassInRoomAsync(db, roomId, new DateTime(2035, 1, 1, 18, 0, 0, DateTimeKind.Utc), capacity: 5, cancelled: true);
        await TestRecords.CreateEnrollmentAsync(db, userId, startId, 1, DateTime.UtcNow);
        await TestRecords.CreateEnrollmentAsync(db, userId, startId, 2, DateTime.UtcNow);
        await TestRecords.CreateEnrollmentAsync(db, otherUserId, startId, 2, DateTime.UtcNow);
        var cancelled = await TestRecords.CreateEnrollmentAsync(db, otherUserId, startId, 4, DateTime.UtcNow);
        (await db.Enrollments.SingleAsync(x => x.Id == cancelled)).Status = "cancelled";
        await db.SaveChangesAsync();
        return (userId, startId, hiddenId, roomId);
    }

    private async Task<long> CreateUserAsync(int visits, string role = "user")
    {
        await using var db = TestRecords.OpenDb();
        return await TestRecords.CreateUserAsync(db, visits, DateOnly.FromDateTime(DateTime.UtcNow).AddDays(30), role);
    }

    private void Authorize(long userId, string role = "user") => _client.DefaultRequestHeaders.Authorization = new("Bearer", CreateToken(userId, role));

    private static string CreateToken(long userId, string role)
    {
        const string key = "5f2a9c41e7b84d0ba63c8e19d472af5c0916b3ed7c8241a5fe36b90d4c17e28a";
        var claims = new[] { new Claim(ClaimTypes.NameIdentifier, userId.ToString()), new Claim(ClaimTypes.Role, role) };
        var token = new JwtSecurityToken("club-api", "club-api", claims, DateTime.UtcNow, DateTime.UtcNow.AddMinutes(10),
            new SigningCredentials(new SymmetricSecurityKey(Encoding.UTF8.GetBytes(key)), SecurityAlgorithms.HmacSha256));
        return new JwtSecurityTokenHandler().WriteToken(token);
    }
}
