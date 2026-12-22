using System.Text.Json;
using Aiursoft.WeChatExam.Entities;
using Aiursoft.WeChatExam.Sqlite;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Aiursoft.WeChatExam.Tests.IntegrationTests;

[TestClass]
public class VirtualPaymentSnapshotMigrationTests
{
    [TestMethod]
    public async Task AdditiveSnapshotTablePreservesFinancialHistoryAndConstrainsNewRows()
    {
        await using var db = new SqliteContext(new DbContextOptionsBuilder<SqliteContext>()
            .UseSqlite("DataSource=:memory:").Options);
        await db.Database.OpenConnectionAsync();
        var migrations = db.Database.GetMigrations().ToArray();
        var index = Array.FindIndex(migrations, m => m.EndsWith("_AddVirtualPaymentSnapshots", StringComparison.Ordinal));
        Assert.IsTrue(index > 0);
        var previous = migrations[index - 1];
        var migrator = db.GetService<IMigrator>();
        await migrator.MigrateAsync(previous);

        var user = new User { Id = "snapshot-buyer", UserName = "snapshot-buyer", DisplayName = "Historical buyer" };
        var product = new VipProduct { Name = "Course", TotalCategory = new TotalCategory { Title = "History" }, PriceInFen = 19800, DurationDays = 30 };
        var channel = new DistributionChannel { AgencyName = "Agency" };
        var coupon = new Coupon { Code = "HISTORY130", AmountInFen = 13000, DistributionChannelId = channel.Id };
        db.AddRange(user, product.TotalCategory!);
        await db.SaveChangesAsync();
        // Seed with the historical writer's columns; newer additive columns did not exist yet.
        await db.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO VipProducts (Id,Name,Type,TotalCategoryId,InstitutionId,PriceInFen,DurationDays,IsEnabled,CreationTime) VALUES ({product.Id},{product.Name},{(int)product.Type},{product.TotalCategory?.Id},{product.InstitutionId},{product.PriceInFen},{product.DurationDays},{product.IsEnabled},{product.CreationTime})");
        await db.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO DistributionChannels (Id,AgencyName,IsEnabled,CreatedAt) VALUES ({channel.Id},{channel.AgencyName},{channel.IsEnabled},{channel.CreatedAt})");
        await db.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO Coupons (Id,DistributionChannelId,Code,AmountInFen,IsSingleUse,IsEnabled,CreatedAt) VALUES ({coupon.Id},{channel.Id},{coupon.Code},{coupon.AmountInFen},{coupon.IsSingleUse},{coupon.IsEnabled},{coupon.CreatedAt})");

        var paidId = Guid.NewGuid();
        var now = DateTime.UtcNow;
        foreach (var status in new[] { PaymentOrderStatus.Paid, PaymentOrderStatus.Pending, PaymentOrderStatus.Closed })
        {
            var id = status == PaymentOrderStatus.Paid ? paidId : Guid.NewGuid();
            var outTradeNo = "HISTORICAL-" + status;
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO PaymentOrders
                    (Id, OutTradeNo, UserId, VipProductId, CouponId, DiscountInFen, Description,
                     AmountInFen, Status, Channel, CreatedAt, ExpiredAt)
                VALUES ({id}, {outTradeNo}, {user.Id}, {product.Id}, {coupon.Id}, 13000, {"Original order"},
                        6800, {(int)status}, {(int)PaymentChannel.WeChatJsApi}, {now}, {now.AddMinutes(30)})
                """);
        }
        db.AddRange(new PaymentLog { PaymentOrderId = paidId, EventType = "Notified", RawData = "Original notification" },
            new VipMembership { UserId = user.Id, VipProductId = product.Id, LastPaymentOrderId = paidId,
                StartTime = DateTime.UtcNow, EndTime = DateTime.UtcNow.AddDays(30) },
            new UserClaimedCoupon { UserId = user.Id, CouponId = coupon.Id, IsUsed = true },
            new CouponUsage { UserId = user.Id, CouponId = coupon.Id, PaymentOrderId = paidId, DiscountInFen = 13000 },
            new Change { TargetUserId = user.Id, TriggerUserId = user.Id, VipProductId = product.Id, CouponId = coupon.Id,
                Type = ChangeType.VipActivatedViaPayment, Details = "Original accounting" });
        await db.SaveChangesAsync();
        var before = await FinancialHistoryAsync(db);
        db.ChangeTracker.Clear();

        await migrator.MigrateAsync();
        Assert.AreEqual(before, await FinancialHistoryAsync(db));
        Assert.AreEqual(0, await db.VirtualPaymentSnapshots.CountAsync());
        // Roll back only the empty new table, before virtual purchases are enabled.
        // Rolling back an app binary does not require dropping populated snapshots.
        await migrator.MigrateAsync(previous);
        Assert.AreEqual(before, await FinancialHistoryAsync(db));
        await migrator.MigrateAsync();
        Assert.AreEqual(before, await FinancialHistoryAsync(db));

        // Previous binaries can keep creating ordinary orders without a snapshot.
        var oldWriterId = Guid.NewGuid();
        await db.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO PaymentOrders (Id,OutTradeNo,UserId,Description,AmountInFen,DiscountInFen,Status,CreatedAt,ExpiredAt) VALUES ({oldWriterId},{"OLD-WRITER"},{user.Id},{"Original client"},19800,0,0,{DateTime.UtcNow},{DateTime.UtcNow.AddMinutes(30)})");
        Assert.AreEqual(PaymentChannel.WeChatJsApi, (await db.PaymentOrders.SingleAsync(o => o.Id == oldWriterId)).Channel);
        Assert.AreEqual(0, await db.VirtualPaymentSnapshots.CountAsync());

        // Persistence constraints are independent of the later signing API.
        // These synthetic rows are never offered to a client or payment gateway.
        var virtualOrder = new PaymentOrder { OutTradeNo = "VIRTUAL-ORDER", UserId = user.Id, Description = "New virtual purchase",
            Channel = PaymentChannel.WeChatVirtual, AmountInFen = 19800 };
        db.PaymentOrders.Add(virtualOrder);
        await db.SaveChangesAsync();
        await Assert.ThrowsExactlyAsync<SqliteException>(() => db.Database.ExecuteSqlInterpolatedAsync(
            $"INSERT INTO VirtualPaymentSnapshots (PaymentOrderId,AppId,OpenId,SignData) VALUES ({Guid.NewGuid()},{"app"},{"openid"},{"{}"})"));
        db.VirtualPaymentSnapshots.Add(new VirtualPaymentSnapshot { PaymentOrderId = virtualOrder.Id,
            AppId = "app", OpenId = "openid", SignData = "{\"env\":1}" });
        await db.SaveChangesAsync();
        await Assert.ThrowsExactlyAsync<SqliteException>(() => db.Database.ExecuteSqlInterpolatedAsync(
            $"INSERT INTO VirtualPaymentSnapshots (PaymentOrderId,AppId,OpenId,SignData) VALUES ({virtualOrder.Id},{"app"},{"openid"},{"{}"})"));
        await Assert.ThrowsExactlyAsync<SqliteException>(() => db.Database.ExecuteSqlInterpolatedAsync(
            $"DELETE FROM PaymentOrders WHERE Id={virtualOrder.Id}"));
        Assert.AreEqual(1, await db.VirtualPaymentSnapshots.CountAsync());
        Assert.IsTrue(await db.PaymentOrders.AnyAsync(o => o.Id == virtualOrder.Id));
        Assert.AreEqual(1, await db.VipMemberships.CountAsync());
        Assert.AreEqual(1, await db.CouponUsages.CountAsync());
        Assert.AreEqual(1, await db.Changes.CountAsync());
    }

    [TestMethod]
    public async Task PlatformReferenceMigrationPreservesOldSnapshotsFinancialHistoryAndOldWriters()
    {
        await using var db = new SqliteContext(new DbContextOptionsBuilder<SqliteContext>()
            .UseSqlite("DataSource=:memory:").Options);
        await db.Database.OpenConnectionAsync();
        var migrations = db.Database.GetMigrations().ToArray();
        var index = Array.FindIndex(migrations, m => m.EndsWith("_AddVirtualPaymentPlatformReference", StringComparison.Ordinal));
        Assert.IsTrue(index > 0);
        var previous = migrations[index - 1];
        var migrator = db.GetService<IMigrator>();
        await migrator.MigrateAsync(previous);
        var user = new User { Id = "reference-buyer", UserName = "reference-buyer", DisplayName = "Historical buyer" };
        var product = new VipProduct { Name = "Course", TotalCategory = new TotalCategory { Title = "History" }, PriceInFen = 19800, DurationDays = 30 };
        db.AddRange(user, product.TotalCategory!); await db.SaveChangesAsync();
        // Seed with the historical writer's columns; newer additive columns did not exist yet.
        await db.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO VipProducts (Id,Name,Type,TotalCategoryId,InstitutionId,PriceInFen,DurationDays,IsEnabled,CreationTime) VALUES ({product.Id},{product.Name},{(int)product.Type},{product.TotalCategory?.Id},{product.InstitutionId},{product.PriceInFen},{product.DurationDays},{product.IsEnabled},{product.CreationTime})");
        var now = DateTime.UtcNow;
        var paidId = Guid.NewGuid();
        var pendingId = Guid.NewGuid();
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO PaymentOrders
                (Id, OutTradeNo, UserId, VipProductId, DiscountInFen, Description,
                 AmountInFen, Status, Channel, CreatedAt, PaidAt, ExpiredAt)
            VALUES ({paidId}, {"OLD-VIRTUAL-PAID"}, {user.Id}, {product.Id}, 0, {"Old paid order"},
                    19800, {(int)PaymentOrderStatus.Paid}, {(int)PaymentChannel.WeChatVirtual}, {now}, {now}, {now.AddMinutes(30)})
            """);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO PaymentOrders
                (Id, OutTradeNo, UserId, DiscountInFen, Description,
                 AmountInFen, Status, Channel, CreatedAt, ExpiredAt)
            VALUES ({pendingId}, {"OLD-VIRTUAL-PENDING"}, {user.Id}, 0, {"Old pending order"},
                    0, {(int)PaymentOrderStatus.Pending}, {(int)PaymentChannel.WeChatVirtual}, {now}, {now.AddMinutes(30)})
            """);
        db.AddRange(
            new PaymentLog { PaymentOrderId = paidId, EventType = "VirtualPaymentConfirmed", RawData = "Old proof retained exactly" },
            new VipMembership { UserId = user.Id, VipProductId = product.Id, LastPaymentOrderId = paidId,
                StartTime = DateTime.UtcNow, EndTime = DateTime.UtcNow.AddDays(30) });
        await db.SaveChangesAsync();
        const string signData = "{ \"productId\": \"课程\", \"env\": 1 }";
        foreach (var id in new[] { paidId, pendingId })
            await db.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO VirtualPaymentSnapshots (PaymentOrderId,AppId,OpenId,SignData) VALUES ({id},{"app"},{"buyer"},{signData})");
        var before = await FinancialHistoryAsync(db);
        db.ChangeTracker.Clear();
        await migrator.MigrateAsync();
        Assert.AreEqual(before, await FinancialHistoryAsync(db));
        Assert.AreEqual(2, await db.VirtualPaymentSnapshots.CountAsync(s => s.PlatformOrderId == null && s.SignData == signData));
        // A binary rollback keeps the column. Schema downgrade is tested only
        // while every new reference is null, so it discards no payment evidence.
        await migrator.MigrateAsync(previous);
        Assert.AreEqual(before, await FinancialHistoryAsync(db));
        await migrator.MigrateAsync();
        Assert.AreEqual(before, await FinancialHistoryAsync(db));
        Assert.AreEqual(2, await db.VirtualPaymentSnapshots.CountAsync(s => s.PlatformOrderId == null));
        var oldWriter = new PaymentOrder { OutTradeNo = "OLD-WRITER-REFERENCE", UserId = user.Id,
            Description = "Old writer", Channel = PaymentChannel.WeChatVirtual };
        db.PaymentOrders.Add(oldWriter); await db.SaveChangesAsync();
        await db.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO VirtualPaymentSnapshots (PaymentOrderId,AppId,OpenId,SignData) VALUES ({oldWriter.Id},{"app"},{"buyer"},{signData})");
        Assert.IsNull((await db.VirtualPaymentSnapshots.AsNoTracking().SingleAsync(s => s.PaymentOrderId == oldWriter.Id)).PlatformOrderId);
        await db.VirtualPaymentSnapshots.Where(s => s.PaymentOrderId == paidId)
            .ExecuteUpdateAsync(s => s.SetProperty(p => p.PlatformOrderId, "platform-paid"));
        Assert.AreEqual(paidId, await db.VirtualPaymentSnapshots.Where(s => s.AppId == "app" && s.PlatformOrderId == "platform-paid")
            .Select(s => s.PaymentOrderId).SingleAsync());
        await using var command = db.Database.GetDbConnection().CreateCommand();
        command.CommandText = "EXPLAIN QUERY PLAN SELECT PaymentOrderId FROM VirtualPaymentSnapshots WHERE AppId='app' AND PlatformOrderId='platform-paid'";
        await using var reader = await command.ExecuteReaderAsync();
        Assert.IsTrue(await reader.ReadAsync());
        Assert.Contains("IX_VirtualPaymentSnapshots_AppId_PlatformOrderId", reader.GetString(3));
    }

    [TestMethod]
    public async Task MaxPurchasesPerUserMigrationPreservesExistingProductsAndConstrainsInvalidLimits()
    {
        await using var db = new SqliteContext(new DbContextOptionsBuilder<SqliteContext>()
            .UseSqlite("DataSource=:memory:").Options);
        await db.Database.OpenConnectionAsync();
        var migrations = db.Database.GetMigrations().ToArray();
        var index = Array.FindIndex(migrations, m => m.EndsWith("_AddVipProductMaxPurchasesPerUser", StringComparison.Ordinal));
        Assert.IsTrue(index > 0);
        var previous = migrations[index - 1];
        var migrator = db.GetService<IMigrator>();
        await migrator.MigrateAsync(previous);

        var course = new TotalCategory { Title = "History" };
        db.TotalCategories.Add(course);
        await db.SaveChangesAsync();
        var existingId = Guid.NewGuid();
        var revision = Guid.NewGuid();
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"INSERT INTO VipProducts (Id,Name,Type,TotalCategoryId,InstitutionId,PriceInFen,DurationDays,IsEnabled,CreationTime,VirtualGoodsRevision) VALUES ({existingId},{"Existing VIP"},0,{course.Id},NULL,19800,365,1,{DateTime.UtcNow},{revision})");

        await migrator.MigrateAsync();
        db.ChangeTracker.Clear();
        var migrated = await db.VipProducts.SingleAsync(p => p.Id == existingId);
        Assert.IsNull(migrated.MaxPurchasesPerUser);
        Assert.AreEqual(19800, migrated.PriceInFen);

        // Old writers inserting without MaxPurchasesPerUser keep working
        var oldWriterProductId = Guid.NewGuid();
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"INSERT INTO VipProducts (Id,Name,Type,TotalCategoryId,InstitutionId,PriceInFen,DurationDays,IsEnabled,CreationTime,VirtualGoodsRevision) VALUES ({oldWriterProductId},{"Old Writer VIP"},0,{course.Id},NULL,990,7,1,{DateTime.UtcNow},{Guid.NewGuid()})");
        Assert.IsNull((await db.VipProducts.AsNoTracking().SingleAsync(p => p.Id == oldWriterProductId)).MaxPurchasesPerUser);

        // Check constraint rejects 0 and negative values, allows >= 1 and NULL
        await Assert.ThrowsExactlyAsync<SqliteException>(() =>
            db.Database.ExecuteSqlInterpolatedAsync($"UPDATE VipProducts SET MaxPurchasesPerUser = 0 WHERE Id = {existingId}"));
        await Assert.ThrowsExactlyAsync<SqliteException>(() =>
            db.Database.ExecuteSqlInterpolatedAsync($"UPDATE VipProducts SET MaxPurchasesPerUser = -1 WHERE Id = {existingId}"));
        await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE VipProducts SET MaxPurchasesPerUser = 1 WHERE Id = {existingId}");
        Assert.AreEqual(1, (await db.VipProducts.AsNoTracking().SingleAsync(p => p.Id == existingId)).MaxPurchasesPerUser);

        // Clean downgrade and re-upgrade
        await migrator.MigrateAsync(previous);
        await migrator.MigrateAsync();
        db.ChangeTracker.Clear();
        Assert.AreEqual(2, await db.VipProducts.CountAsync());
        Assert.IsNull((await db.VipProducts.SingleAsync(p => p.Id == existingId)).MaxPurchasesPerUser);
    }

    private static async Task<string> FinancialHistoryAsync(SqliteContext db)
    {
        var history = new List<string>();
        foreach (var table in new[] { "PaymentOrders", "PaymentLogs", "VipMemberships", "Coupons", "UserClaimedCoupons", "CouponUsages", "Changes" })
        {
            await using var command = db.Database.GetDbConnection().CreateCommand();
            command.CommandText = $"SELECT * FROM {table} ORDER BY Id";
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                var fields = new SortedDictionary<string, string?>(StringComparer.Ordinal);
                for (var i = 0; i < reader.FieldCount; i++)
                {
                    var name = reader.GetName(i);
                    if (table == "PaymentOrders" && name == "ReferralRewardInFen") continue;
                    if (table == "Coupons" && name == "UseProductReferralRules") continue;
                    fields.Add(name, reader.GetValue(i).ToString());
                }
                history.Add(table + JsonSerializer.Serialize(fields));
            }
        }
        return string.Join('\n', history);
    }
}
