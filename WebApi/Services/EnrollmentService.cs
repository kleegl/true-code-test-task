using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DataAccessLayer;
using DataAccessLayer.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;
using WebApi.Contracts;

namespace WebApi.Services;

public sealed class EnrollmentService(ClubDbContext db, TimeProvider timeProvider)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public async Task<(int Status, CreateEnrollmentResponse? Body)> CreateAsync(long userId, long classId, int seats, string key, CancellationToken ct)
    {
        var now = UtcNow();
        var (transaction, replay) = await BeginIdempotentAsync(userId, "enrollment-create", key, $"{classId}:{seats}", now, ct);
        await using (transaction)
        {
            if (replay is not null) return (replay.Value.Status, JsonSerializer.Deserialize<CreateEnrollmentResponse>(replay.Value.Body, JsonOptions));
            var scheduledClass = await LockClassAsync(classId, ct);
            if (scheduledClass is null) throw new ApiException(404, "Class not found");
        var pass = (await LockPassesAsync([userId], ct)).SingleOrDefault(x => x.UserId == userId);
            var occupied = await db.Enrollments.Where(x => x.ClassId == classId && x.Status == "active").SumAsync(x => (int?)x.Seats, ct) ?? 0;
            // решение: обычная бронь занимает доступные места даже при ожидающих; контракт резервирования мест очереди не задаёт.
            EnsureBookable(scheduledClass, pass, seats, occupied, now);
            pass!.RemainingVisits = checked(pass.RemainingVisits - seats);
            var enrollment = new Enrollment { UserId = userId, ClassId = classId, Seats = seats, Status = "active", CreatedAt = now };
            db.Enrollments.Add(enrollment);
            await db.SaveChangesAsync(ct);
            var response = new CreateEnrollmentResponse(enrollment.Id, classId, seats, "active", enrollment.CreatedAt);
            await CompleteIdempotencyAsync(userId, "enrollment-create", key, $"{classId}:{seats}", 201, response, ct);
            await transaction.CommitAsync(ct);
            return (201, response);
        }
    }

    public async Task<EnrollmentCardResponse> ChangeSeatsAsync(long userId, long enrollmentId, int seats, CancellationToken ct)
    {
        var preliminary = await db.Enrollments.AsNoTracking().Where(x => x.Id == enrollmentId && x.UserId == userId).Select(x => new { x.ClassId, x.UserId }).SingleOrDefaultAsync(ct)
            ?? throw new ApiException(404, "Enrollment not found");
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var scheduledClass = await LockClassAsync(preliminary.ClassId, ct) ?? throw new ApiException(404, "Enrollment not found");
        var enrollment = await db.Enrollments.SingleOrDefaultAsync(x => x.Id == enrollmentId && x.UserId == userId, ct) ?? throw new ApiException(404, "Enrollment not found");
        if (enrollment.Status != "active") throw new ApiException(409, "Enrollment is cancelled", "enrollment-cancelled");
        var now = UtcNow();
        EnsureClassActive(scheduledClass, now);
        var delta = seats - enrollment.Seats;
        List<Pass> passes;
        if (delta > 0)
        {
            passes = await LockPassesAsync([userId], ct);
            var pass = passes.SingleOrDefault(x => x.UserId == userId) ?? throw new InvalidOperationException("Pass not found");
            var occupied = await db.Enrollments.Where(x => x.ClassId == scheduledClass.Id && x.Status == "active").SumAsync(x => (int?)x.Seats, ct) ?? 0;
            if (occupied + delta > scheduledClass.Capacity) throw new ApiException(409, "Capacity exceeded", "capacity-exceeded");
            if (pass.ValidUntil < DateOnly.FromDateTime(now)) throw new ApiException(409, "Pass expired", "pass-expired");
            if (pass.RemainingVisits < delta) throw new ApiException(409, "Pass exhausted", "pass-exhausted");
            pass.RemainingVisits = checked(pass.RemainingVisits - delta);
        }
        else if (delta < 0)
        {
            var queueUsers = await db.WaitlistEntries.AsNoTracking().Where(x => x.ClassId == scheduledClass.Id && x.Status == "waiting")
                .Select(x => x.UserId).Distinct().ToListAsync(ct);
            // решение: при освобождении мест заранее блокируем всех кандидатов и владельца в общем порядке, исключая циклы между продвижениями.
            passes = await LockPassesAsync(queueUsers.Append(userId).Distinct().ToArray(), ct);
            var pass = passes.SingleOrDefault(x => x.UserId == userId) ?? throw new InvalidOperationException("Pass not found");
            pass.RemainingVisits = checked(pass.RemainingVisits - delta);
        }
        else passes = [];
        enrollment.Seats = seats;
        await db.SaveChangesAsync(ct);
        // решение: уменьшение брони тоже передаёт освободившиеся места очереди в той же транзакции.
        if (delta < 0 && !scheduledClass.IsCancelled) await PromoteWaitlistAsync(scheduledClass, passes, ct);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return await GetCardAsync(userId, enrollmentId, ct);
    }

    public async Task<CancelEnrollmentResponse> CancelAsync(long userId, long enrollmentId, CancellationToken ct)
    {
        var preliminary = await db.Enrollments.AsNoTracking().Where(x => x.Id == enrollmentId && x.UserId == userId).Select(x => new { x.ClassId, x.UserId }).SingleOrDefaultAsync(ct)
            ?? throw new ApiException(404, "Enrollment not found");
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var scheduledClass = await LockClassAsync(preliminary.ClassId, ct) ?? throw new ApiException(404, "Enrollment not found");
        var queueUsers = await db.WaitlistEntries.AsNoTracking().Where(x => x.ClassId == scheduledClass.Id && x.Status == "waiting").Select(x => x.UserId).Distinct().ToListAsync(ct);
        var passes = await LockPassesAsync(queueUsers.Append(userId).Distinct().ToArray(), ct);
        var enrollment = await db.Enrollments.SingleOrDefaultAsync(x => x.Id == enrollmentId && x.UserId == userId, ct) ?? throw new ApiException(404, "Enrollment not found");
        if (enrollment.Status == "cancelled")
        {
            var response = new CancelEnrollmentResponse(enrollment.Id, "cancelled", enrollment.RefundedVisits);
            await tx.CommitAsync(ct);
            return response;
        }
        var now = UtcNow();
        if (!scheduledClass.IsCancelled && now >= scheduledClass.StartsAt) throw new ApiException(409, "Class has started", "class-started");
        var refund = scheduledClass.IsCancelled || scheduledClass.StartsAt - now >= TimeSpan.FromHours(2) ? enrollment.Seats : 0;
        var pass = passes.Single(x => x.UserId == userId);
        pass.RemainingVisits = checked(pass.RemainingVisits + refund);
        enrollment.Status = "cancelled";
        enrollment.CancelledAt = now;
        enrollment.RefundedVisits = refund;
        if (scheduledClass.IsCancelled)
        {
            await db.WaitlistEntries.Where(x => x.ClassId == scheduledClass.Id && x.Status == "waiting")
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.Status, "cancelled").SetProperty(x => x.CancelledAt, now), ct);
        }
        else
        {
            await db.SaveChangesAsync(ct);
            await PromoteWaitlistAsync(scheduledClass, passes, ct);
        }
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return new CancelEnrollmentResponse(enrollment.Id, "cancelled", refund);
    }

    public async Task<EnrollmentCardResponse> GetCardAsync(long userId, long enrollmentId, CancellationToken ct)
    {
        // решение: карточку читаем из БД, поскольку кэш требует инвалидации всех броней пользователя при каждом изменении абонемента.
        var row = await (from e in db.Enrollments.AsNoTracking()
                         join c in db.Classes.IgnoreQueryFilters().AsNoTracking() on e.ClassId equals c.Id
                         join r in db.Rooms.AsNoTracking() on c.RoomId equals r.Id
                         join p in db.Passes.AsNoTracking() on e.UserId equals p.UserId
                         where e.Id == enrollmentId && e.UserId == userId
                         select new { E = e, C = c, R = r, P = p }).SingleOrDefaultAsync(ct)
            ?? throw new ApiException(404, "Enrollment not found");
        return new EnrollmentCardResponse(row.E.Id, row.E.Status, row.E.Seats, row.E.CreatedAt,
            new ClassCardResponse(row.C.Id, row.C.Title, row.C.StartsAt, row.C.DurationMinutes, row.C.IsCancelled, new RoomResponse(row.R.Id, row.R.Name)),
            new PassCardResponse(row.P.RemainingVisits, row.P.ValidUntil));
    }

    public async Task<(int Status, WaitlistResponse? Body)> JoinWaitlistAsync(long userId, long classId, int seats, string key, CancellationToken ct)
    {
        var now = UtcNow();
        var (transaction, replay) = await BeginIdempotentAsync(userId, "waitlist-create", key, $"{classId}:{seats}", now, ct);
        await using (transaction)
        {
            if (replay is not null) return (replay.Value.Status, JsonSerializer.Deserialize<WaitlistResponse>(replay.Value.Body, JsonOptions));
            var scheduledClass = await LockClassAsync(classId, ct) ?? throw new ApiException(404, "Class not found");
            EnsureClassActive(scheduledClass, now);
            // решение: запрос, невозможный даже при полной свободе зала, отклоняется вместо создания вечной записи.
            if (seats > scheduledClass.Capacity) throw new ApiException(409, "Capacity exceeded", "capacity-exceeded");
            var occupied = await db.Enrollments.Where(x => x.ClassId == classId && x.Status == "active").SumAsync(x => (int?)x.Seats, ct) ?? 0;
            if (scheduledClass.Capacity - occupied >= seats) throw new ApiException(409, "Seats are available", "seats-available");
            if (await db.WaitlistEntries.AnyAsync(x => x.ClassId == classId && x.UserId == userId && x.Status == "waiting", ct))
                throw new ApiException(409, "Already waiting", "already-waiting");
            var position = await db.WaitlistEntries.CountAsync(x => x.ClassId == classId && x.Status == "waiting", ct) + 1;
            var entry = new WaitlistEntry { UserId = userId, ClassId = classId, Seats = seats, Status = "waiting", CreatedAt = now };
            db.WaitlistEntries.Add(entry);
            await db.SaveChangesAsync(ct);
            var response = new WaitlistResponse(entry.Id, classId, seats, position, now);
            await CompleteIdempotencyAsync(userId, "waitlist-create", key, $"{classId}:{seats}", 201, response, ct);
            await transaction.CommitAsync(ct);
            return (201, response);
        }
    }

    public async Task<CancelWaitlistResponse> CancelWaitlistAsync(long userId, long entryId, CancellationToken ct)
    {
        var preliminary = await db.WaitlistEntries.AsNoTracking().Where(x => x.Id == entryId && x.UserId == userId)
            .Select(x => new { x.ClassId, x.Status }).SingleOrDefaultAsync(ct) ?? throw new ApiException(404, "Waitlist entry not found");
        // решение: продвинутая запись уже стала обычной бронью; отменять её нужно через endpoint брони.
        if (preliminary.Status == "promoted") throw new ApiException(409, "Waitlist entry was promoted", "already-promoted");
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var scheduledClass = await LockClassAsync(preliminary.ClassId, ct) ?? throw new ApiException(404, "Waitlist entry not found");
        var candidateUsers = await db.WaitlistEntries.AsNoTracking().Where(x => x.ClassId == scheduledClass.Id && x.Status == "waiting")
            .Select(x => x.UserId).Distinct().ToListAsync(ct);
        var passes = await LockPassesAsync(candidateUsers.ToArray(), ct);
        var entry = await db.WaitlistEntries.SingleOrDefaultAsync(x => x.Id == entryId && x.UserId == userId, ct) ?? throw new ApiException(404, "Waitlist entry not found");
        if (entry.Status == "promoted") throw new ApiException(409, "Waitlist entry was promoted", "already-promoted");
        if (entry.Status == "waiting")
        {
            entry.Status = "cancelled";
            entry.CancelledAt = UtcNow();
            await db.SaveChangesAsync(ct);
            if (scheduledClass.IsCancelled || UtcNow() >= scheduledClass.StartsAt)
            {
                // решение: после начала или клубной отмены занятия оставшиеся ожидания закрываются при первом обращении к очереди.
                await db.WaitlistEntries.Where(x => x.ClassId == scheduledClass.Id && x.Status == "waiting")
                    .ExecuteUpdateAsync(s => s.SetProperty(x => x.Status, "cancelled").SetProperty(x => x.CancelledAt, UtcNow()), ct);
            }
            else await PromoteWaitlistAsync(scheduledClass, passes, ct);
        }
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return new CancelWaitlistResponse(entry.Id, "cancelled");
    }

    internal async Task<Class?> LockClassAsync(long id, CancellationToken ct)
    {
        return await db.Classes.FromSqlInterpolated($"SELECT * FROM classes WHERE id = {id} FOR UPDATE").IgnoreQueryFilters()
            .SingleOrDefaultAsync(ct);
    }

    internal async Task<List<Pass>> LockPassesAsync(long[] userIds, CancellationToken ct)
    {
        if (userIds.Length == 0) return [];
        // решение: сортировка глобальна по владельцу/ID, а блокировки ограничены пользователями одной обрабатываемой очереди.
        return await db.Passes.FromSqlRaw("SELECT * FROM passes WHERE user_id = ANY ({0}) ORDER BY user_id, id FOR UPDATE", userIds).ToListAsync(ct);
    }

    internal async Task PromoteWaitlistAsync(Class scheduledClass, List<Pass> passes, CancellationToken ct)
    {
        var now = UtcNow();
        if (now >= scheduledClass.StartsAt) return;
        var occupied = await db.Enrollments.Where(x => x.ClassId == scheduledClass.Id && x.Status == "active").SumAsync(x => (int?)x.Seats, ct) ?? 0;
        var free = scheduledClass.Capacity - occupied;
        if (free <= 0) return;
        var entries = await db.WaitlistEntries.Where(x => x.ClassId == scheduledClass.Id && x.Status == "waiting").OrderBy(x => x.CreatedAt).ThenBy(x => x.Id).ToListAsync(ct);
        foreach (var entry in entries)
        {
            // решение: сохраняем строгий FIFO; первый не помещающийся запрос блокирует продвижение последующих.
            if (entry.Seats > free) break;
            var pass = passes.Single(x => x.UserId == entry.UserId);
            if (pass.ValidUntil < DateOnly.FromDateTime(now) || pass.RemainingVisits < entry.Seats)
            {
                // решение: невалидный абонемент завершает эту запись очереди, чтобы она не блокировала следующих клиентов.
                entry.Status = "skipped";
                entry.ResolutionReason = pass.ValidUntil < DateOnly.FromDateTime(now) ? "pass-expired" : "pass-exhausted";
                continue;
            }
            pass.RemainingVisits = checked(pass.RemainingVisits - entry.Seats);
            var enrollment = new Enrollment { UserId = entry.UserId, ClassId = entry.ClassId, Seats = entry.Seats, Status = "active", CreatedAt = now };
            db.Enrollments.Add(enrollment);
            await db.SaveChangesAsync(ct);
            entry.Status = "promoted";
            entry.PromotedEnrollmentId = enrollment.Id;
            free -= entry.Seats;
            if (free == 0) break;
        }
    }

    internal static void EnsureClassActive(Class c, DateTime now)
    {
        if (c.IsCancelled) throw new ApiException(409, "Class cancelled", "class-cancelled");
        if (now >= c.StartsAt) throw new ApiException(409, "Class has started", "class-started");
    }

    internal static void EnsureBookable(Class c, Pass? pass, int seats, int occupied, DateTime now)
    {
        // решение: при нескольких отказах сначала возвращаем состояние занятия, затем вместимость, срок абонемента и остаток посещений.
        EnsureClassActive(c, now);
        if (c.Capacity - occupied < seats) throw new ApiException(409, "Capacity exceeded", "capacity-exceeded");
        if (pass is null) throw new InvalidOperationException("Pass not found");
        if (pass.ValidUntil < DateOnly.FromDateTime(now)) throw new ApiException(409, "Pass expired", "pass-expired");
        if (pass.RemainingVisits < seats) throw new ApiException(409, "Pass exhausted", "pass-exhausted");
    }

    // решение: усечение до точности PostgreSQL сохраняет исходный timestamp в идемпотентном ответе.
    internal DateTime UtcNow() => timeProvider.GetUtcNow().UtcDateTime.TruncateMicroseconds();

    private async Task<(IDbContextTransaction Transaction, (int Status, string Body)? Replay)> BeginIdempotentAsync(long userId, string operation, string key, string request, DateTime now, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(key)) throw new ApiException(400, "Idempotency-Key is required");
        var tx = await db.Database.BeginTransactionAsync(ct);
        var keyHash = SHA256.HashData(Encoding.UTF8.GetBytes(key));
        var reqHash = SHA256.HashData(Encoding.UTF8.GetBytes(request));
        var conn = (NpgsqlConnection)db.Database.GetDbConnection();
        await using var command = new NpgsqlCommand("INSERT INTO idempotency_records(user_id, operation, key_hash, key_value, request_hash, response_status, response_body, created_at) VALUES (@u,@o,@kh,@kv,@rh,NULL,NULL,@at) ON CONFLICT (user_id, operation, key_hash) DO NOTHING RETURNING id", conn, (NpgsqlTransaction)tx.GetDbTransaction());
        command.Parameters.AddWithValue("u", userId); command.Parameters.AddWithValue("o", operation); command.Parameters.AddWithValue("kh", keyHash); command.Parameters.AddWithValue("kv", key); command.Parameters.AddWithValue("rh", reqHash); command.Parameters.AddWithValue("at", now);
        // решение: незавершённая запись создаётся внутри той же транзакции и не видна другим запросам до заполнения ответа и commit.
        var inserted = await command.ExecuteScalarAsync(ct);
        if (inserted is not null)
        {
            _pendingId = (long)inserted;
            return (tx, null);
        }
        var existing = await db.IdempotencyRecords.AsNoTracking().SingleAsync(x => x.UserId == userId && x.Operation == operation && x.KeyHash == keyHash, ct);
        // решение: при совпадении хеша исходный ключ сравнивается до выдачи тела, чтобы коллизия не раскрыла чужой результат.
        if (!string.Equals(existing.KeyValue, key, StringComparison.Ordinal)) { await tx.RollbackAsync(ct); await tx.DisposeAsync(); throw new ApiException(409, "Idempotency key conflict", "idempotency-key-reused"); }
        if (!CryptographicOperations.FixedTimeEquals(existing.RequestHash, reqHash)) { await tx.RollbackAsync(ct); await tx.DisposeAsync(); throw new ApiException(409, "Idempotency key reused with a different request", "idempotency-key-reused"); }
        await tx.CommitAsync(ct);
        return (tx, (existing.ResponseStatus ?? 500, existing.ResponseBody ?? "{}"));
    }

    private long? _pendingId;
    private async Task CompleteIdempotencyAsync(long userId, string operation, string key, string request, int status, object response, CancellationToken ct)
    {
        var body = JsonSerializer.Serialize(response, JsonOptions);
        var requestHash = SHA256.HashData(Encoding.UTF8.GetBytes(request));
        var rows = await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE idempotency_records SET response_status = {status}, response_body = CAST({body} AS jsonb) WHERE id = {_pendingId} AND user_id = {userId} AND operation = {operation} AND key_value = {key} AND request_hash = {requestHash}", ct);
        if (rows != 1) throw new InvalidOperationException("Idempotency record could not be completed");
        _pendingId = null;
    }
}

internal static class DateTimeExtensions
{
    public static DateTime TruncateMicroseconds(this DateTime value) => new(value.Ticks - value.Ticks % 10, DateTimeKind.Utc);
}
