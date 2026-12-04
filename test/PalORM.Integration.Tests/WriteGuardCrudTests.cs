using PalORM.Testing;

namespace PalORM.Integration.Tests;

// CrestCreates#197 P3：write-guard seam（UpdateAsync/DeleteAsync 条件写守卫）。
// 守卫以 AND (<guard>) 追加到生成 SQL 的 WHERE 尾部；0 行不抛异常（由调用方解释 fail-closed）。
public sealed class WriteGuardCrudTests
{
    [Test]
    public async Task UpdateAsync_GuardHit_UpdatesRow()
    {
        await using var db = await TestDb.SqliteAsync();
        await db.MigrateAsync();
        var e = await db.InsertAsync(new SoftDeletableEntity { Name = "before" });

        e.Name = "after";
        int rows = await db.UpdateAsync(e, $"name = {"before"}");

        await Assert.That(rows).IsEqualTo(1);
        var reloaded = await db.GetAsync<SoftDeletableEntity>(e.Id);
        await Assert.That(reloaded!.Name).IsEqualTo("after");
    }

    [Test]
    public async Task UpdateAsync_GuardValuesAreParameterized_NotConcatenated()
    {
        await using var db = await TestDb.SqliteAsync();
        await db.MigrateAsync();
        var e = await db.InsertAsync(new SoftDeletableEntity { Name = "before'quoted" });

        e.Name = "after";
        int rows = await db.UpdateAsync(e, $"name = {"before'quoted"}");

        await Assert.That(rows).IsEqualTo(1);
        var reloaded = await db.GetAsync<SoftDeletableEntity>(e.Id);
        await Assert.That(reloaded!.Name).IsEqualTo("after");
    }

    [Test]
    public async Task UpdateAsync_GuardMiss_ReturnsZero_AndKeepsRow()
    {
        await using var db = await TestDb.SqliteAsync();
        await db.MigrateAsync();
        var e = await db.InsertAsync(new SoftDeletableEntity { Name = "before" });

        e.Name = "after";
        int rows = await db.UpdateAsync(e, $"name = {"other"}");

        await Assert.That(rows).IsEqualTo(0);
        var reloaded = await db.GetAsync<SoftDeletableEntity>(e.Id);
        await Assert.That(reloaded!.Name).IsEqualTo("before");
    }

    [Test]
    public async Task UpdateAsync_GuardWithOrShape_IsParenthesizedAgainstPrimaryKey()
    {
        await using var db = await TestDb.SqliteAsync();
        await db.MigrateAsync();
        var first = await db.InsertAsync(new SoftDeletableEntity { Name = "first" });
        var second = await db.InsertAsync(new SoftDeletableEntity { Name = "second" });

        first.Name = "first-updated";
        // guard 内的 OR 不能绕过主键匹配：第二行不得被更新。
        int rows = await db.UpdateAsync(first, $"name = {"first"} OR name = {"second"}");

        await Assert.That(rows).IsEqualTo(1);
        var secondReloaded = await db.GetAsync<SoftDeletableEntity>(second.Id);
        await Assert.That(secondReloaded!.Name).IsEqualTo("second");
    }

    [Test]
    public async Task UpdateAsync_GuardWithTenantSession_CombinesSessionTenantSuffix()
    {
        await using var db = await TestDb.SqliteAsync();
        await db.MigrateAsync();
        db.WithTenant(1L);
        var e = await db.InsertAsync(new TenantEntity { TenantId = 1L, Value = "v1" });

        e.Value = "v2";
        db.WithTenant(2L);
        int crossTenantRows = await db.UpdateAsync(e, $"value = {"v1"}");

        await Assert.That(crossTenantRows).IsEqualTo(0);

        db.WithTenant(1L);
        int sameTenantRows = await db.UpdateAsync(e, $"value = {"v1"}");
        await Assert.That(sameTenantRows).IsEqualTo(1);
        var reloaded = await db.GetAsync<TenantEntity>(e.Id);
        await Assert.That(reloaded!.Value).IsEqualTo("v2");
    }

    [Test]
    public async Task UpdateAsync_EmptyGuard_IsRejectedBeforeDatabase()
    {
        await using var db = await TestDb.SqliteAsync();
        await db.MigrateAsync();
        var e = await db.InsertAsync(new SoftDeletableEntity { Name = "before" });

        await Assert.That(async () => await db.UpdateAsync(e, $""))
            .Throws<ArgumentException>();
    }

    [Test]
    public async Task DeleteAsync_SoftDeleteGuardMiss_ReturnsZero_AndKeepsRowAlive()
    {
        await using var db = await TestDb.SqliteAsync();
        await db.MigrateAsync();
        var e = await db.InsertAsync(new SoftDeletableEntity { Name = "victim" });

        int missed = await db.DeleteAsync<SoftDeletableEntity>(e.Id, $"name = {"other"}");
        await Assert.That(missed).IsEqualTo(0);

        var alive = await db.GetAsync<SoftDeletableEntity>(e.Id);
        await Assert.That(alive).IsNotNull();

        int hit = await db.DeleteAsync<SoftDeletableEntity>(e.Id, $"name = {"victim"}");
        await Assert.That(hit).IsEqualTo(1);

        db.IgnoreFilters();
        var deleted = await db.GetAsync<SoftDeletableEntity>(e.Id);
        await Assert.That(deleted!.DeletedAt).IsNotNull();
    }

    [Test]
    public async Task DeleteAsync_PhysicalGuardMiss_ReturnsZero_AndKeepsRow()
    {
        await using var db = await TestDb.SqliteAsync();
        await db.MigrateAsync();
        var e = await db.InsertAsync(new VersionedEntity { Name = "victim", Version = 0 });

        int missed = await db.DeleteAsync<VersionedEntity>(e.Id, $"name = {"other"}");
        await Assert.That(missed).IsEqualTo(0);
        await Assert.That(await db.GetAsync<VersionedEntity>(e.Id)).IsNotNull();

        int hit = await db.DeleteAsync<VersionedEntity>(e.Id, $"name = {"victim"}");
        await Assert.That(hit).IsEqualTo(1);
        await Assert.That(await db.GetAsync<VersionedEntity>(e.Id)).IsNull();
    }

    [Test]
    public async Task DeleteAsync_PhysicalEmptyGuard_IsRejectedBeforeDatabase()
    {
        await using var db = await TestDb.SqliteAsync();
        await db.MigrateAsync();
        var e = await db.InsertAsync(new VersionedEntity { Name = "victim", Version = 0 });

        await Assert.That(async () => await db.DeleteAsync<VersionedEntity>(e.Id, $""))
            .Throws<ArgumentException>();
    }

    [Test]
    public async Task PostgreSql_GuardedUpdateAndDelete_FailClosedOnMismatch()
    {
        await using var db = await TestDb.PostgreSqlAsync();
        await db.MigrateAsync();
        var e = await db.InsertAsync(new SoftDeletableEntity { Name = "pg-before" });

        e.Name = "pg-after";
        int updateMiss = await db.UpdateAsync(e, $"name = {"pg-other"}");
        await Assert.That(updateMiss).IsEqualTo(0);

        int updateHit = await db.UpdateAsync(e, $"name = {"pg-before"}");
        await Assert.That(updateHit).IsEqualTo(1);

        int deleteMiss = await db.DeleteAsync<SoftDeletableEntity>(e.Id, $"name = {"pg-other"}");
        await Assert.That(deleteMiss).IsEqualTo(0);

        int deleteHit = await db.DeleteAsync<SoftDeletableEntity>(e.Id, $"name = {"pg-after"}");
        await Assert.That(deleteHit).IsEqualTo(1);
    }
}
