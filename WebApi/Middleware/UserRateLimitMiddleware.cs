using System.Security.Claims;
using StackExchange.Redis;
using WebApi.Services;

namespace WebApi.Middleware;

public sealed class UserRateLimitMiddleware(RequestDelegate next, IConnectionMultiplexer redis, ILogger<UserRateLimitMiddleware> logger)
{
    // решение: Redis TIME задаёт общее окно для экземпляров, а Sorted Set хранит rolling window атомарно.
    private const string Script = """
        local t = redis.call('TIME')
        local now = tonumber(t[1]) * 1000 + math.floor(tonumber(t[2]) / 1000)
        local cutoff = now - 60000
        redis.call('ZREMRANGEBYSCORE', KEYS[1], '-inf', cutoff)
        local count = redis.call('ZCARD', KEYS[1])
        if count >= 60 then return 0 end
        redis.call('ZADD', KEYS[1], now, ARGV[1])
        redis.call('PEXPIRE', KEYS[1], 61000)
        return 1
        """;

    public async Task InvokeAsync(HttpContext context)
    {
        if (!IsLimitedEndpoint(context) || context.User.Identity?.IsAuthenticated != true)
        {
            await next(context);
            return;
        }
        var userId = context.User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrEmpty(userId))
        {
            await next(context);
            return;
        }
        try
        {
            var db = redis.GetDatabase();
            var key = (RedisKey)$"rate-limit:v1:user:{userId}";
            var member = $"{context.TraceIdentifier}:{Guid.NewGuid():N}";
            var allowed = (long)await db.ScriptEvaluateAsync(Script, [key], [member]) == 1;
            if (!allowed) throw new ApiException(429, "Rate limit exceeded");
        }
        catch (ApiException) { throw; }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Redis rate limiter unavailable");
            // решение: при сбое общего счётчика возвращаем 503; 429 допустим только при подтверждённом превышении лимита.
            throw new ApiException(503, "Rate limiter unavailable");
        }
        await next(context);
    }

    private static bool IsLimitedEndpoint(HttpContext context)
    {
        var method = context.Request.Method;
        var path = context.Request.Path.Value?.TrimEnd('/') ?? "";
        if (method == HttpMethods.Get && (Equal(path, "/schedule") || Equal(path, "/analytics/load"))) return true;
        if (method == HttpMethods.Get)
        {
            var getParts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (getParts.Length == 2 && Equal(getParts[0], "enrollments")) return true;
        }
        if (method != HttpMethods.Post) return false;
        if (Equal(path, "/enrollments") || Equal(path, "/enrollments/waitlist")) return true;
        var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length == 3 && Equal(parts[0], "enrollments") && (Equal(parts[2], "cancel") || Equal(parts[2], "seats"))
            || parts.Length == 4 && Equal(parts[0], "enrollments") && Equal(parts[1], "waitlist") && Equal(parts[3], "cancel");
    }

    private static bool Equal(string left, string right) => string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
}
