using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using WebApi.Services;

namespace WebApi.Controllers;

[ApiController]
[Authorize]
[Route("schedule")]
public sealed class ScheduleController(ScheduleService service) : BaseApiController
{
    [HttpGet]
    public async Task<IActionResult> Get([FromQuery] string? from, [FromQuery] string? to, [FromQuery] string? roomId,
        [FromQuery] string? limit, [FromQuery] string? continuationToken, CancellationToken ct)
    {
        if (!TryDateTime(from, out var fromUtc) || !TryDateTime(to, out var toUtc) || (roomId is not null && !long.TryParse(roomId, NumberStyles.Integer, CultureInfo.InvariantCulture, out _)))
            throw new ApiException(400, "Invalid query parameters");
        long? room = roomId is null ? null : long.Parse(roomId, CultureInfo.InvariantCulture);
        var pageSize = 20;
        if (limit is not null && (!int.TryParse(limit, NumberStyles.Integer, CultureInfo.InvariantCulture, out pageSize) || pageSize is < 1 or > 100)) throw new ApiException(400, "Invalid limit");
        if (toUtc <= fromUtc) throw new ApiException(400, "to must be later than from");
        return Ok(await service.GetAsync(CurrentUserId, fromUtc, toUtc, room, pageSize, continuationToken, ct));
    }

    private static bool TryDateTime(string? value, out DateTime utc)
    {
        utc = default;
        if (value is null || !Regex.IsMatch(value, @"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}(?::\d{2}(?:\.\d{1,7})?)?(?:Z|[+-]\d{2}:\d{2})?$", RegexOptions.CultureInvariant)) return false;
        if (!DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed)) return false;
        utc = parsed.UtcDateTime.TruncateMicroseconds();
        return true;
    }
}
