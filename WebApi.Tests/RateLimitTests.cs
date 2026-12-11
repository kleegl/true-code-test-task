using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Security.Claims;
using System.Text;
using Microsoft.IdentityModel.Tokens;
using StackExchange.Redis;

namespace WebApi.Tests;

[TestClass]
public sealed class RateLimitTests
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
    public async Task SixtyRequestsAreAllowedAndSixtyFirstIsRejectedAcrossRoutes()
    {
        var userId = TestRecords.NewUniqueUserId();
        _client.DefaultRequestHeaders.Authorization = new("Bearer", CreateToken(userId));
        for (var i = 0; i < 59; i++)
        {
            using var response = await _client.GetAsync("/schedule?from=2040-01-01T00:00:00Z&to=2040-01-02T00:00:00Z");
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, $"request {i + 1}");
        }

        using (var card = await _client.GetAsync("/enrollments/9223372036854775807"))
            Assert.AreEqual(HttpStatusCode.NotFound, card.StatusCode, "The 60th request uses a second limited endpoint.");
        using var sixtyFirst = await _client.GetAsync("/schedule?from=2040-01-01T00:00:00Z&to=2040-01-02T00:00:00Z");
        Assert.AreEqual((HttpStatusCode)429, sixtyFirst.StatusCode);

        _client.DefaultRequestHeaders.Authorization = new("Bearer", CreateToken(TestRecords.NewUniqueUserId()));
        using var otherUser = await _client.GetAsync("/schedule?from=2040-01-01T00:00:00Z&to=2040-01-02T00:00:00Z");
        Assert.AreEqual(HttpStatusCode.OK, otherUser.StatusCode);
    }

    [TestMethod]
    public async Task ParallelRequestsRespectAtomicLimitAndInfrastructureRoutesAreExempt()
    {
        var userId = TestRecords.NewUniqueUserId();
        var token = CreateToken(userId);
        var responses = await StartTogether(Enumerable.Range(0, 70).Select(_ => (Func<Task<HttpResponseMessage>>)(async () =>
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, "/schedule?from=2040-01-01T00:00:00Z&to=2040-01-02T00:00:00Z");
            request.Headers.Authorization = new("Bearer", token);
            return await _client.SendAsync(request);
        })).ToArray());
        try
        {
            Assert.AreEqual(60, responses.Count(x => x.StatusCode == HttpStatusCode.OK));
            Assert.AreEqual(10, responses.Count(x => (int)x.StatusCode == 429));
        }
        finally { foreach (var response in responses) response.Dispose(); }

        using var health = await _client.GetAsync("/health");
        Assert.AreEqual(HttpStatusCode.OK, health.StatusCode);
        using var swagger = await _client.GetAsync("/swagger/v1/swagger.json");
        Assert.AreEqual(HttpStatusCode.OK, swagger.StatusCode);
        using var login = await _client.PostAsync("/auth/login", new StringContent("{\"email\":\"missing@example.test\",\"password\":\"bad\"}", Encoding.UTF8, "application/json"));
        Assert.AreNotEqual((HttpStatusCode)429, login.StatusCode);
    }

    [TestMethod]
    public async Task RequestsAreAllowedAfterTheStoredWindowHasExpired()
    {
        var userId = TestRecords.NewUniqueUserId();
        var key = (RedisKey)$"rate-limit:v1:user:{userId}";
        using var redis = await ConnectionMultiplexer.ConnectAsync(TestDatabase.RedisConnectionString);
        var database = redis.GetDatabase();
        var staleScore = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - 61_000;
        var staleEntries = Enumerable.Range(0, 60)
            .Select(i => new SortedSetEntry($"expired-{i}", staleScore))
            .ToArray();
        await database.SortedSetAddAsync(key, staleEntries);
        try
        {
            _client.DefaultRequestHeaders.Authorization = new("Bearer", CreateToken(userId));
            using var response = await _client.GetAsync("/schedule?from=2040-01-01T00:00:00Z&to=2040-01-02T00:00:00Z");
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        }
        finally
        {
            await database.KeyDeleteAsync(key);
        }
    }

    [TestMethod]
    public async Task RedisFailureReturnsServiceUnavailableForLimitedRoute()
    {
        _client.Dispose();
        _factory.Dispose();
        _factory = new ApiApplicationFactory
        {
            RedisConnectionOverride = "localhost:6399,abortConnect=false,connectTimeout=500,syncTimeout=1000,asyncTimeout=1000"
        };
        _client = _factory.CreateClient();
        _client.DefaultRequestHeaders.Authorization = new("Bearer", CreateToken(TestRecords.NewUniqueUserId()));

        using var response = await _client.GetAsync("/schedule?from=2040-01-01T00:00:00Z&to=2040-01-02T00:00:00Z");
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, response.StatusCode);
    }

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
