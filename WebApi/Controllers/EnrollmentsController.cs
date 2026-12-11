using System.Globalization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using WebApi.Contracts;
using WebApi.Services;

namespace WebApi.Controllers;

[ApiController]
[Authorize]
[Route("enrollments")]
public sealed class EnrollmentsController(EnrollmentService service) : BaseApiController
{
    [HttpPost]
    public async Task<IActionResult> Create([FromBody] CreateEnrollmentRequest? request, [FromHeader(Name = "Idempotency-Key")] string? key, CancellationToken ct)
    {
        if (request?.ClassId is null || request.Seats is null || request.Seats < 1) throw new ApiException(400, "Invalid request");
        var result = await service.CreateAsync(CurrentUserId, request.ClassId.Value, request.Seats.Value, key ?? "", ct);
        return StatusCode(result.Status, result.Body);
    }

    [HttpPost("{id}/seats")]
    public async Task<IActionResult> ChangeSeats(string id, [FromBody] ChangeSeatsRequest? request, CancellationToken ct)
    {
        if (!long.TryParse(id, NumberStyles.Integer, CultureInfo.InvariantCulture, out var enrollmentId)) throw new ApiException(400, "Invalid identifier");
        if (request?.Seats is null || request.Seats < 1) throw new ApiException(400, "Invalid request");
        return Ok(await service.ChangeSeatsAsync(CurrentUserId, enrollmentId, request.Seats.Value, ct));
    }

    [HttpPost("{id}/cancel")]
    public async Task<IActionResult> Cancel(string id, CancellationToken ct)
    {
        if (!long.TryParse(id, NumberStyles.Integer, CultureInfo.InvariantCulture, out var enrollmentId)) throw new ApiException(400, "Invalid identifier");
        return Ok(await service.CancelAsync(CurrentUserId, enrollmentId, ct));
    }

    [HttpGet("{id}")]
    public async Task<IActionResult> Get(string id, CancellationToken ct)
    {
        if (!long.TryParse(id, NumberStyles.Integer, CultureInfo.InvariantCulture, out var enrollmentId)) throw new ApiException(400, "Invalid identifier");
        return Ok(await service.GetCardAsync(CurrentUserId, enrollmentId, ct));
    }

    [HttpPost("waitlist")]
    public async Task<IActionResult> JoinWaitlist([FromBody] CreateEnrollmentRequest? request, [FromHeader(Name = "Idempotency-Key")] string? key, CancellationToken ct)
    {
        if (request?.ClassId is null || request.Seats is null || request.Seats < 1) throw new ApiException(400, "Invalid request");
        var result = await service.JoinWaitlistAsync(CurrentUserId, request.ClassId.Value, request.Seats.Value, key ?? "", ct);
        return StatusCode(result.Status, result.Body);
    }

    [HttpPost("waitlist/{id}/cancel")]
    public async Task<IActionResult> CancelWaitlist(string id, CancellationToken ct)
    {
        if (!long.TryParse(id, NumberStyles.Integer, CultureInfo.InvariantCulture, out var entryId)) throw new ApiException(400, "Invalid identifier");
        return Ok(await service.CancelWaitlistAsync(CurrentUserId, entryId, ct));
    }
}
