using System.Globalization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using WebApi.Services;

namespace WebApi.Controllers;

[ApiController]
[Authorize(Roles = "admin")]
[Route("analytics/load")]
public sealed class AnalyticsController(AnalyticsService service) : BaseApiController
{
    [HttpGet]
    public async Task<IActionResult> Get([FromQuery] string? from, [FromQuery] string? to, [FromQuery] string? roomId, CancellationToken ct)
    {
        if (!DateOnly.TryParseExact(from, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var fromDate) ||
            !DateOnly.TryParseExact(to, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var toDate) ||
            (roomId is not null && !long.TryParse(roomId, NumberStyles.Integer, CultureInfo.InvariantCulture, out _)))
            throw new ApiException(400, "Invalid query parameters");
        if (toDate < fromDate) throw new ApiException(400, "to must not be earlier than from");
        long? room = roomId is null ? null : long.Parse(roomId, CultureInfo.InvariantCulture);
        return Ok(await service.GetAsync(fromDate, toDate, room, ct));
    }
}
