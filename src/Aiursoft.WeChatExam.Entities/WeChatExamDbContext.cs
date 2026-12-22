using Aiursoft.DbTools;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;

namespace Aiursoft.WeChatExam.Entities;

public abstract class WeChatExamDbContext(DbContextOptions options) : IdentityDbContext<User>(options), ICanMigrate
{
    public virtual  Task MigrateAsync(CancellationToken cancellationToken) =>
        Database.MigrateAsync(cancellationToken);

    public virtual  Task<bool> CanConnectAsync() =>
        Database.CanConnectAsync();

    public override int SaveChanges(bool acceptAllChangesOnSuccess)
    {
        InvalidateChangedEmbeddings();
        return base.SaveChanges(acceptAllChangesOnSuccess);
    }

    public override Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess,
        CancellationToken cancellationToken = default)
    {
        InvalidateChangedEmbeddings();
        return base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
    }

    private void InvalidateChangedEmbeddings()
    {
        foreach (var entry in ChangeTracker.Entries<VipProduct>().Where(e =>
                     e.State == EntityState.Added || e.State == EntityState.Modified &&
                     (e.Property(p => p.Name).IsModified || e.Property(p => p.PriceInFen).IsModified ||
                      e.Property(p => p.DurationDays).IsModified || e.Property(p => p.Type).IsModified ||
                      e.Property(p => p.TotalCategoryId).IsModified || e.Property(p => p.InstitutionId).IsModified)))
            entry.Entity.VirtualGoodsRevision = Guid.NewGuid();

        var changedBundleProductIds = ChangeTracker.Entries<VipProductCategory>()
            .Where(e => e.State is EntityState.Added or EntityState.Deleted)
            .Select(e => e.Entity.VipProductId)
            .Concat(ChangeTracker.Entries<VipProductInstitution>()
                .Where(e => e.State is EntityState.Added or EntityState.Deleted)
                .Select(e => e.Entity.VipProductId))
            .ToHashSet();
        if (changedBundleProductIds.Count > 0)
        {
            foreach (var entry in ChangeTracker.Entries<VipProduct>()
                         .Where(e => e.State != EntityState.Deleted && changedBundleProductIds.Contains(e.Entity.Id)))
                entry.Entity.VirtualGoodsRevision = Guid.NewGuid();
        }

        // Keep imports, manual edits and AI edits on the same content-update path.
        foreach (var entry in ChangeTracker.Entries<Question>().Where(e =>
                     e.State == EntityState.Added || e.State == EntityState.Modified &&
                     (e.Property(q => q.Content).IsModified ||
                      e.Property(q => q.QuestionType).IsModified ||
                      e.Property(q => q.Metadata).IsModified ||
                      e.Property(q => q.StandardAnswer).IsModified ||
                      e.Property(q => q.Explanation).IsModified)))
        {
            entry.Entity.LastUpdatedAt = DateTime.UtcNow;
            entry.Entity.Embedding = null;
        }

        foreach (var entry in ChangeTracker.Entries<KnowledgePoint>().Where(e =>
                     e.State == EntityState.Added || e.State == EntityState.Modified &&
                     (e.Property(k => k.Title).IsModified || e.Property(k => k.Content).IsModified)))
        {
            entry.Entity.LastUpdatedAt = DateTime.UtcNow;
            entry.Entity.Embedding = null;
        }
    }

    protected override void OnModelCreating(ModelBuilder builder)
    {
        base.OnModelCreating(builder);

        // The database default also protects inserts made by the previous app version.
        builder.Entity<PaymentOrder>().Property(o => o.Channel)
            .HasDefaultValue(PaymentChannel.WeChatJsApi);
        builder.Entity<PaymentOrder>().Property(o => o.ReferralRewardInFen)
            .HasDefaultValue(0);
        builder.Entity<PaymentOrder>().ToTable(t =>
            t.HasCheckConstraint(
                "CK_PaymentOrders_ReferralRewardInFen",
                "`ReferralRewardInFen` >= 0"));

        builder.Entity<DistributionChannel>().Property(c => c.IsSelfService)
            .HasDefaultValue(false);
        builder.Entity<DistributionChannel>().HasIndex(c => c.OwnerUserId).IsUnique();
        builder.Entity<DistributionChannel>()
            .HasOne(c => c.OwnerUser)
            .WithMany()
            .HasForeignKey(c => c.OwnerUserId)
            .OnDelete(DeleteBehavior.Restrict);

        builder.Entity<Coupon>().Property(c => c.UseProductReferralRules)
            .HasDefaultValue(false);
        builder.Entity<VirtualPaymentSnapshot>().HasIndex(s => new { s.AppId, s.PlatformOrderId });
        builder.Entity<VirtualPaymentSnapshot>().HasOne(s => s.PaymentOrder).WithOne(o => o.VirtualPaymentSnapshot)
            .HasForeignKey<VirtualPaymentSnapshot>(s => s.PaymentOrderId).OnDelete(DeleteBehavior.Restrict);
        builder.Entity<VirtualPaymentRefundRequest>().HasOne(r => r.PaymentOrder).WithOne(o => o.RefundRequest)
            .HasForeignKey<VirtualPaymentRefundRequest>(r => r.PaymentOrderId).OnDelete(DeleteBehavior.Restrict);
        builder.Entity<VirtualPaymentRefundRequest>().HasIndex(r => r.RefundOrderId).IsUnique();

        builder.Entity<VirtualPaymentSnapshot>().HasOne(s => s.VirtualPaymentGoods).WithMany()
            .HasForeignKey(s => s.VirtualPaymentGoodsId).OnDelete(DeleteBehavior.Restrict);
        builder.Entity<VirtualPaymentGoods>().HasOne(g => g.VipProduct).WithMany()
            .HasForeignKey(g => g.VipProductId).OnDelete(DeleteBehavior.SetNull);
        builder.Entity<VirtualPaymentGoods>().HasIndex(g => new { g.AppId, g.Environment, g.GoodsId }).IsUnique();

        builder.Entity<PracticeSession>().HasIndex(s => new { s.UserId, s.CreationTime, s.Id });
        builder.Entity<PracticeSessionItem>().HasIndex(i => new { i.SessionId, i.Position });
        builder.Entity<PracticeSessionItem>().HasOne(i => i.Session).WithMany(s => s.Items)
            .HasForeignKey(i => i.SessionId).OnDelete(DeleteBehavior.Cascade);
        builder.Entity<MistakeRecord>().HasIndex(m => new { m.UserId, m.CreationTime, m.Id });

        builder.Entity<PaperSnapshot>().HasOne(s => s.RealPaper).WithMany()
            .HasForeignKey(s => s.RealPaperId).OnDelete(DeleteBehavior.Restrict);
        builder.Entity<PaperSnapshot>().HasIndex(s => new { s.RealPaperId, s.Version }).IsUnique();
        builder.Entity<PaperSnapshot>().HasOne(s => s.MockPaper).WithMany()
            .HasForeignKey(s => s.MockPaperId).OnDelete(DeleteBehavior.Restrict);
        builder.Entity<PaperSnapshot>().HasIndex(s => new { s.MockPaperId, s.Version }).IsUnique();
        builder.Entity<PaperSnapshot>().ToTable(t => t.HasCheckConstraint(
            "CK_PaperSnapshot_SingleSource", "(MockPaperId IS NULL OR PaperId IS NULL) AND (RealPaperId IS NULL OR (PaperId IS NULL AND MockPaperId IS NULL))"));

        builder.Entity<MockPaperQuestion>().HasKey(q => new { q.MockPaperId, q.QuestionId });
        builder.Entity<MockPaperQuestion>()
            .HasOne(q => q.MockPaper).WithMany().HasForeignKey(q => q.MockPaperId)
            .OnDelete(DeleteBehavior.Restrict);
        builder.Entity<MockPaperQuestion>()
            .HasOne(q => q.Question).WithMany().HasForeignKey(q => q.QuestionId)
            .OnDelete(DeleteBehavior.Restrict);

        builder.Entity<RealPaperQuestion>().HasKey(q => new { q.RealPaperId, q.QuestionId });
        builder.Entity<RealPaperQuestion>()
            .HasOne(q => q.RealPaper).WithMany().HasForeignKey(q => q.RealPaperId)
            .OnDelete(DeleteBehavior.Restrict);
        builder.Entity<RealPaperQuestion>()
            .HasOne(q => q.Question).WithMany().HasForeignKey(q => q.QuestionId)
            .OnDelete(DeleteBehavior.Restrict);

        builder.Entity<RealPaper>().HasOne(p => p.Institution).WithMany()
            .HasForeignKey(p => p.InstitutionId).OnDelete(DeleteBehavior.Restrict);

        builder.Entity<MockPaper>()
            .HasOne(p => p.TotalCategory).WithMany().HasForeignKey(p => p.TotalCategoryId)
            .OnDelete(DeleteBehavior.Restrict);

        builder.Entity<VipProduct>()
            .HasOne(p => p.TotalCategory)
            .WithMany()
            .HasForeignKey(p => p.TotalCategoryId)
            .OnDelete(DeleteBehavior.Restrict);

        builder.Entity<VipProduct>()
            .HasOne(p => p.Institution).WithMany().HasForeignKey(p => p.InstitutionId)
            .OnDelete(DeleteBehavior.Restrict);
        // The database defaults also protect inserts made by the previous app version during rolling deploys.
        builder.Entity<VipProduct>().Property(p => p.ReferralDiscountInFen).HasDefaultValue(0);
        builder.Entity<VipProduct>().Property(p => p.ReferralRewardInFen).HasDefaultValue(0);
        builder.Entity<VipProduct>().ToTable(t =>
        {
            t.HasCheckConstraint(
                "CK_VipProducts_InstitutionTarget",
                "(`Type` = 2 AND `InstitutionId` IS NOT NULL AND `TotalCategoryId` IS NULL) OR " +
                "(`Type` <> 2 AND `InstitutionId` IS NULL)");
            t.HasCheckConstraint(
                "CK_VipProducts_BundleTarget",
                "`Type` <> 3 OR (`TotalCategoryId` IS NULL AND `InstitutionId` IS NULL)");
            t.HasCheckConstraint(
                "CK_VipProducts_MaxPurchasesPerUser",
                "`MaxPurchasesPerUser` IS NULL OR `MaxPurchasesPerUser` >= 1");
            t.HasCheckConstraint(
                "CK_VipProducts_ReferralAmounts",
                "`ReferralDiscountInFen` >= 0 AND `ReferralRewardInFen` >= 0");
        });

        builder.Entity<VipProductCategory>().HasKey(x => new { x.VipProductId, x.TotalCategoryId });
        builder.Entity<VipProductCategory>().HasIndex(x => x.TotalCategoryId);
        builder.Entity<VipProductCategory>()
            .HasOne(x => x.VipProduct).WithMany(p => p.BundleCategories)
            .HasForeignKey(x => x.VipProductId).OnDelete(DeleteBehavior.Cascade);
        builder.Entity<VipProductCategory>()
            .HasOne(x => x.TotalCategory).WithMany()
            .HasForeignKey(x => x.TotalCategoryId).OnDelete(DeleteBehavior.Restrict);

        builder.Entity<VipProductInstitution>().HasKey(x => new { x.VipProductId, x.InstitutionId });
        builder.Entity<VipProductInstitution>().HasIndex(x => x.InstitutionId);
        builder.Entity<VipProductInstitution>()
            .HasOne(x => x.VipProduct).WithMany(p => p.BundleInstitutions)
            .HasForeignKey(x => x.VipProductId).OnDelete(DeleteBehavior.Cascade);
        builder.Entity<VipProductInstitution>()
            .HasOne(x => x.Institution).WithMany()
            .HasForeignKey(x => x.InstitutionId).OnDelete(DeleteBehavior.Restrict);

        builder.Entity<CouponVipProduct>().ToTable(t =>
            t.HasCheckConstraint(
                "CK_CouponVipProducts_DiscountInFen",
                "`DiscountInFen` IS NULL OR `DiscountInFen` >= 0"));

        builder.Entity<QuestionCategory>().Property(c => c.IsVisible).HasDefaultValue(true);

        builder.Entity<QuestionCategory>()
            .HasOne(c => c.TotalCategory)
            .WithMany()
            .HasForeignKey(c => c.TotalCategoryId)
            .OnDelete(DeleteBehavior.Restrict);

        builder.Entity<Question>()
            .HasOne(q => q.QuestionCategory)
            .WithMany()
            .HasForeignKey(q => q.QuestionCategoryId)
            .OnDelete(DeleteBehavior.Restrict);

        builder.Entity<KnowledgeCategory>()
            .HasOne(c => c.TotalCategory).WithMany().HasForeignKey(c => c.TotalCategoryId)
            .OnDelete(DeleteBehavior.Restrict);
        builder.Entity<KnowledgeCategory>()
            .HasOne(c => c.ParentKnowledgeCategory).WithMany(c => c.Children)
            .HasPrincipalKey(c => new { c.Id, c.TotalCategoryId })
            .HasForeignKey(c => new { c.ParentKnowledgeCategoryId, c.TotalCategoryId }).OnDelete(DeleteBehavior.Restrict);
        builder.Entity<KnowledgeCategoryKnowledgePoint>()
            .HasOne(c => c.KnowledgeCategory).WithMany(c => c.KnowledgeCategoryKnowledgePoints)
            .HasForeignKey(c => c.KnowledgeCategoryId).OnDelete(DeleteBehavior.Restrict);

        // Protect financial records from being cascade-deleted when a user deletes their account.
        builder.Entity<PaymentOrder>()
            .HasOne(p => p.User)
            .WithMany()
            .HasForeignKey(p => p.UserId)
            .OnDelete(DeleteBehavior.Restrict);

        builder.Entity<VipMembership>()
            .HasOne(v => v.User)
            .WithMany()
            .HasForeignKey(v => v.UserId)
            .OnDelete(DeleteBehavior.Restrict);

    }

    public DbSet<MockPaperQuestion> MockPaperQuestions => Set<MockPaperQuestion>();
    public DbSet<MockPaper> MockPapers => Set<MockPaper>();
    public DbSet<RealPaperQuestion> RealPaperQuestions => Set<RealPaperQuestion>();
    public DbSet<RealPaper> RealPapers => Set<RealPaper>();
    public DbSet<Institution> Institutions => Set<Institution>();
    public DbSet<TotalCategory> TotalCategories => Set<TotalCategory>();
    public DbSet<QuestionCategory> QuestionCategories => Set<QuestionCategory>();
    public DbSet<KnowledgeCategory> KnowledgeCategories => Set<KnowledgeCategory>();
    public DbSet<Category> Categories => Set<Category>();
    public DbSet<Question> Questions => Set<Question>();
    public DbSet<KnowledgePoint> KnowledgePoints => Set<KnowledgePoint>();
    public DbSet<UserPracticeHistory> UserPracticeHistories => Set<UserPracticeHistory>();
    public DbSet<PracticeSession> PracticeSessions => Set<PracticeSession>();
    public DbSet<PracticeSessionItem> PracticeSessionItems => Set<PracticeSessionItem>();
    public DbSet<MistakeRecord> MistakeRecords => Set<MistakeRecord>();
    public DbSet<KnowledgeCategoryKnowledgePoint> KnowledgeCategoryKnowledgePoints => Set<KnowledgeCategoryKnowledgePoint>();
    public DbSet<KnowledgePointQuestion> KnowledgePointQuestions => Set<KnowledgePointQuestion>();
    public DbSet<Article> Articles => Set<Article>();
    public DbSet<Taxonomy> Taxonomies => Set<Taxonomy>();
    public DbSet<Tag> Tags => Set<Tag>();
    public DbSet<QuestionTag> QuestionTags => Set<QuestionTag>();
    public DbSet<PaperTag> PaperTags => Set<PaperTag>();
    public DbSet<Paper> Papers => Set<Paper>();
    public DbSet<PaperQuestion> PaperQuestions => Set<PaperQuestion>();
    public DbSet<PaperCategory> PaperCategories => Set<PaperCategory>();
    public DbSet<PaperSnapshot> PaperSnapshots => Set<PaperSnapshot>();
    public DbSet<QuestionSnapshot> QuestionSnapshots => Set<QuestionSnapshot>();
    public DbSet<Exam> Exams => Set<Exam>();
    public DbSet<ExamRecord> ExamRecords => Set<ExamRecord>();
    public DbSet<AnswerRecord> AnswerRecords => Set<AnswerRecord>();
    public DbSet<DistributionChannel> DistributionChannels => Set<DistributionChannel>();
    public DbSet<UserDistributionChannel> UserDistributionChannels => Set<UserDistributionChannel>();
    public DbSet<Coupon> Coupons => Set<Coupon>();
    public DbSet<CouponUsage> CouponUsages => Set<CouponUsage>();
    public DbSet<CouponVipProduct> CouponVipProducts => Set<CouponVipProduct>();
    public DbSet<UserClaimedCoupon> UserClaimedCoupons => Set<UserClaimedCoupon>();
    public DbSet<GlobalSetting> GlobalSettings => Set<GlobalSetting>();
    public DbSet<Feedback> Feedbacks => Set<Feedback>();
    public DbSet<PaymentOrder> PaymentOrders => Set<PaymentOrder>();
    public DbSet<VirtualPaymentSnapshot> VirtualPaymentSnapshots => Set<VirtualPaymentSnapshot>();
    public DbSet<VirtualPaymentRefundRequest> VirtualPaymentRefundRequests => Set<VirtualPaymentRefundRequest>();
    public DbSet<PaymentLog> PaymentLogs => Set<PaymentLog>();
    public DbSet<VipMembership> VipMemberships => Set<VipMembership>();
    public DbSet<Change> Changes => Set<Change>();
    public DbSet<VirtualPaymentGoods> VirtualPaymentGoods => Set<VirtualPaymentGoods>();
    public DbSet<VirtualPaymentGoodsLease> VirtualPaymentGoodsLeases => Set<VirtualPaymentGoodsLease>();
    public DbSet<VipProduct> VipProducts => Set<VipProduct>();
    public DbSet<VipProductCategory> VipProductCategories => Set<VipProductCategory>();
    public DbSet<VipProductInstitution> VipProductInstitutions => Set<VipProductInstitution>();
}
