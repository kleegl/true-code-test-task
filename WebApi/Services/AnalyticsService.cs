using System.Data;
using DataAccessLayer;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using NpgsqlTypes;
using WebApi.Contracts;

namespace WebApi.Services;

public sealed class AnalyticsService(ClubDbContext db)
{
    public async Task<AnalyticsResponse> GetAsync(DateOnly from, DateOnly to, long? roomId, CancellationToken ct)
    {
        // решение: фильтруем индексируемый timestamp полуоткрытым UTC-интервалом, а UTC-день вычисляем только для группировки.
        var fromUtc = new DateTimeOffset(from.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc));
        DateTimeOffset? toExclusive = to == DateOnly.MaxValue ? null : new DateTimeOffset(to.AddDays(1).ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc));
        var sql = """
            WITH period_classes AS (
                SELECT c.id, c.room_id, c.starts_at, c.capacity,
                       (c.starts_at AT TIME ZONE 'UTC')::date AS utc_date
                FROM classes c
                WHERE c.is_cancelled = false AND c.starts_at >= @fromUtc
                  AND c.starts_at < COALESCE(@toUtc, '10000-01-01 00:00:00+00'::timestamptz)
                  AND (@roomId IS NULL OR c.room_id = @roomId)
            ), booking_totals AS (
                SELECT e.class_id, SUM(e.seats)::bigint AS seats
                FROM enrollments e JOIN period_classes pc ON pc.id = e.class_id
                WHERE e.status = 'active'
                GROUP BY e.class_id
            )
            SELECT pc.utc_date, r.id, r.name, COUNT(*)::integer AS classes_count,
                   SUM(pc.capacity)::integer AS total_capacity,
                   COALESCE(SUM(bt.seats), 0)::integer AS booked_seats
            FROM period_classes pc
            JOIN rooms r ON r.id = pc.room_id
            LEFT JOIN booking_totals bt ON bt.class_id = pc.id
            GROUP BY pc.utc_date, r.id, r.name
            ORDER BY pc.utc_date, r.id
            """;
        var connection = (NpgsqlConnection)db.Database.GetDbConnection();
        if (connection.State != ConnectionState.Open) await connection.OpenAsync(ct);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("fromUtc", NpgsqlDbType.TimestampTz, fromUtc);
        command.Parameters.AddWithValue("toUtc", NpgsqlDbType.TimestampTz, (object?)toExclusive ?? DBNull.Value);
        command.Parameters.AddWithValue("roomId", NpgsqlDbType.Bigint, (object?)roomId ?? DBNull.Value);
        var items = new List<AnalyticsItemResponse>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            items.Add(new AnalyticsItemResponse(reader.GetFieldValue<DateOnly>(0), new RoomResponse(reader.GetInt64(1), reader.GetString(2)),
                reader.GetInt32(3), reader.GetInt32(4), reader.GetInt32(5)));
        return new AnalyticsResponse(items);
    }
}
