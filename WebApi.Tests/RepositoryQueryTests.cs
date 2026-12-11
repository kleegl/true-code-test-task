using DataAccessLayer;
using DataAccessLayer.Repositories;
using Microsoft.EntityFrameworkCore;

namespace WebApi.Tests;

[TestClass]
public sealed class RepositoryQueryTests
{
    [TestMethod]
    public async Task EnrollmentIndexes_KeepFullForeignKeyIndexesAndActivePartialIndexes()
    {
        await using var db = TestRecords.OpenDb();
        var indexDefinitions = await db.Database.SqlQueryRaw<string>(
            "SELECT indexdef AS \"Value\" FROM pg_indexes WHERE schemaname = current_schema() AND tablename = 'enrollments'").ToListAsync();

        var byClass = indexDefinitions.Single(x => x.Contains("IX_enrollments_class_id", StringComparison.OrdinalIgnoreCase));
        var byUser = indexDefinitions.Single(x => x.Contains("IX_enrollments_user_id", StringComparison.OrdinalIgnoreCase));
        Assert.IsFalse(byClass.Contains("WHERE", StringComparison.OrdinalIgnoreCase));
        Assert.IsFalse(byUser.Contains("WHERE", StringComparison.OrdinalIgnoreCase));
        Assert.IsTrue(indexDefinitions.Any(x => x.Contains("ix_enrollments_active_class", StringComparison.OrdinalIgnoreCase) && x.Contains("WHERE", StringComparison.OrdinalIgnoreCase)));
        Assert.IsTrue(indexDefinitions.Any(x => x.Contains("ix_enrollments_active_user_class", StringComparison.OrdinalIgnoreCase) && x.Contains("WHERE", StringComparison.OrdinalIgnoreCase)));
    }

    [TestMethod]
    public async Task EnrollmentAndPassRepositories_FilterByOwnerAndClassRepositoryLoadsVisibleClassEnrollments()
    {
        long userId, classId, otherClass;
        await using (var db = TestRecords.OpenDb())
        {
            userId = await TestRecords.CreateUserAsync(db, 6, DateOnly.FromDateTime(DateTime.UtcNow).AddDays(30));
            var otherUser = await TestRecords.CreateUserAsync(db, 4, DateOnly.FromDateTime(DateTime.UtcNow).AddDays(30));
            var starts = DateTime.UtcNow.AddDays(2);
            classId = await TestRecords.CreateClassAsync(db, starts, capacity: 8);
            otherClass = await TestRecords.CreateClassAsync(db, starts.AddHours(1), capacity: 8);
            await TestRecords.CreateEnrollmentAsync(db, userId, classId, 2, DateTime.UtcNow);
            var cancelled = await TestRecords.CreateEnrollmentAsync(db, userId, classId, 1, DateTime.UtcNow);
            (await db.Enrollments.SingleAsync(x => x.Id == cancelled)).Status = "cancelled";
            await TestRecords.CreateEnrollmentAsync(db, otherUser, classId, 1, DateTime.UtcNow);
            await TestRecords.CreateEnrollmentAsync(db, userId, otherClass, 1, DateTime.UtcNow);
            await TestRecords.CreateClassAsync(db, starts.AddHours(2), capacity: 8, cancelled: true);
            await db.SaveChangesAsync();
        }

        await using var queryDb = TestRecords.OpenDb();
        var enrollmentRepository = new EnrollmentRepository(queryDb.Enrollments);
        var passRepository = new PassRepository(queryDb.Passes);
        var classRepository = new ClassRepository(queryDb.Classes);

        var owned = await enrollmentRepository.GetByUserAsync(userId);
        Assert.AreEqual(3, owned.Count);
        Assert.AreEqual(2, owned.Count(x => x.ClassId == classId));
        Assert.AreEqual(6, (await passRepository.GetByUserAsync(userId))!.RemainingVisits);
        var withEnrollments = await classRepository.GetWithEnrollmentsAsync(classId);
        Assert.IsNotNull(withEnrollments);
        Assert.AreEqual(3, withEnrollments.Enrollments.Count);
        Assert.IsNull(await classRepository.GetWithEnrollmentsAsync(long.MaxValue));
        Assert.AreEqual(0, await classRepository.Query().CountAsync(x => x.IsCancelled));
    }
}
