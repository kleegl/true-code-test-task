using System.Globalization;
using System.Text;
using System.Text.Json;
using DataAccessLayer;
using Microsoft.EntityFrameworkCore;
using WebApi.Contracts;

namespace WebApi.Services;

public sealed class ScheduleService(ClubDbContext db)
{
    private sealed record Cursor(int Version, DateTime StartsAt, long Id, long FromTicks, long ToTicks, long? RoomId);

    public async Task<ScheduleResponse> GetAsync(long userId, DateTime from, DateTime to, long? roomId, int limit, string? continuationToken, CancellationToken ct)
    {
        Cursor? cursor = null;
        if (!string.IsNullOrEmpty(continuationToken))
        {
            try
            {
                var json = Encoding.UTF8.GetString(FromBase64Url(continuationToken));
                cursor = JsonSerializer.Deserialize<Cursor>(json);
            }
            catch { throw new ApiException(400, "Invalid continuation token"); }
            // решение: limit намеренно не входит в курсор, чтобы клиент мог менять размер следующих страниц.
            if (cursor is null || cursor.Version != 1 || cursor.StartsAt.Kind != DateTimeKind.Utc || cursor.Id <= 0 ||
                cursor.FromTicks != from.Ticks || cursor.ToTicks != to.Ticks || cursor.RoomId != roomId)
                throw new ApiException(400, "Continuation token does not match the query");
        }

        var page = db.Classes.AsNoTracking().Where(c => c.StartsAt >= from && c.StartsAt < to && (!roomId.HasValue || c.RoomId == roomId));
        if (cursor is not null) page = page.Where(c => c.StartsAt > cursor.StartsAt || (c.StartsAt == cursor.StartsAt && c.Id > cursor.Id));
        var rows = await (from c in page.OrderBy(c => c.StartsAt).ThenBy(c => c.Id).Take(limit + 1)
                          join r in db.Rooms.AsNoTracking() on c.RoomId equals r.Id
                          select new
                          {
                              C = c,
                              RoomName = r.Name,
                              Booked = db.Enrollments.Where(e => e.ClassId == c.Id && e.Status == "active").Sum(e => (int?)e.Seats) ?? 0,
                              Mine = db.Enrollments.Where(e => e.ClassId == c.Id && e.UserId == userId && e.Status == "active").Sum(e => (int?)e.Seats) ?? 0
                          }).ToListAsync(ct);
        var more = rows.Count > limit;
        if (more) rows.RemoveAt(rows.Count - 1);
        var items = rows.Select(x => new ScheduleItemResponse(x.C.Id, x.C.Title, x.C.StartsAt, x.C.DurationMinutes,
            new RoomResponse(x.C.RoomId, x.RoomName), x.C.Capacity, Math.Max(0, x.C.Capacity - x.Booked), x.Mine)).ToList();
        string? next = null;
        if (more && rows.Count != 0)
        {
            var last = rows[^1].C;
            var payload = JsonSerializer.Serialize(new Cursor(1, last.StartsAt, last.Id, from.Ticks, to.Ticks, roomId));
            next = ToBase64Url(Encoding.UTF8.GetBytes(payload));
        }
        return new ScheduleResponse(items, next);
    }

    private static byte[] FromBase64Url(string value)
    {
        if (value.Length > 4096 || value.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))) throw new FormatException();
        var s = value.Replace('-', '+').Replace('_', '/');
        s += new string('=', (4 - s.Length % 4) % 4);
        return Convert.FromBase64String(s);
    }

    private static string ToBase64Url(byte[] value) => Convert.ToBase64String(value).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
