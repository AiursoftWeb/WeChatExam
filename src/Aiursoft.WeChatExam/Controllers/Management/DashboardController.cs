using Aiursoft.UiStack.Navigation;
using Aiursoft.WebTools.Attributes;
using Aiursoft.WeChatExam.Authorization;
using Aiursoft.WeChatExam.Entities;
using Aiursoft.WeChatExam.Models.DashboardViewModels;
using Aiursoft.WeChatExam.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Aiursoft.WeChatExam.Controllers.Management;

[Authorize]
[LimitPerMin]
public class DashboardController(
    WeChatExamDbContext context,
    IAuthorizationService authorizationService) : Controller
{
    [RenderInNavBar(
        NavGroupName = "Features",
        NavGroupOrder = 1,
        CascadedLinksGroupName = "Home",
        CascadedLinksIcon = "home",
        CascadedLinksOrder = 1,
        LinkText = "Index",
        LinkOrder = 1)]
    public async Task<IActionResult> Index()
    {
        var now = DateTime.UtcNow;

        // === Summary counts ===
        var totalQuestions = await context.Questions.CountAsync();
        var totalMockPapers = await context.MockPapers.CountAsync();
        var totalRealPapers = await context.RealPapers.CountAsync();
        var totalExams = await context.Exams.CountAsync();
        var totalUsers = await context.Users.CountAsync();
        var totalKnowledgeCategories = await context.KnowledgeCategories.CountAsync();
        var totalKnowledgePoints = await context.KnowledgePoints.CountAsync();
        var totalTags = await context.Tags.CountAsync();
        var totalArticles = await context.Articles.CountAsync();

        // Count each new paper once, even when it has several versions. Match student
        // availability: a published/frozen template must also have a retained snapshot.
        var publishedMockPapers = await context.MockPapers.CountAsync(p =>
            (p.Status == PaperStatus.Publishable || p.Status == PaperStatus.Frozen) &&
            context.PaperSnapshots.Any(s => s.MockPaperId == p.Id));
        var publishedRealPapers = await context.RealPapers.CountAsync(p =>
            (p.Status == PaperStatus.Publishable || p.Status == PaperStatus.Frozen) &&
            context.PaperSnapshots.Any(s => s.RealPaperId == p.Id));

        // === Question type distribution ===
        var questionsChoice = await context.Questions.CountAsync(q => q.QuestionType == QuestionType.Choice);
        var questionsBlank = await context.Questions.CountAsync(q => q.QuestionType == QuestionType.Blank);
        var questionsBool = await context.Questions.CountAsync(q => q.QuestionType == QuestionType.Bool);
        var questionsShortAnswer = await context.Questions.CountAsync(q => q.QuestionType == QuestionType.ShortAnswer);
        var questionsEssay = await context.Questions.CountAsync(q => q.QuestionType == QuestionType.Essay);
        var questionsNounExplanation = await context.Questions.CountAsync(q => q.QuestionType == QuestionType.NounExplanation);

        // === Exam statistics ===
        var examsActive = await context.Exams.CountAsync(e => e.StartTime <= now && e.EndTime > now);
        var examsUpcoming = await context.Exams.CountAsync(e => e.StartTime > now);
        var examsEnded = await context.Exams.CountAsync(e => e.EndTime <= now);

        var totalExamRecords = await context.ExamRecords.CountAsync();
        var examRecordsSubmitted = await context.ExamRecords.CountAsync(r => r.Status == ExamRecordStatus.Submitted);
        var examRecordsInProgress = await context.ExamRecords.CountAsync(r => r.Status == ExamRecordStatus.InProgress);
        var examRecordsTimedOut = await context.ExamRecords.CountAsync(r => r.Status == ExamRecordStatus.TimeOut);

        var averageExamScore = totalExamRecords > 0
            ? await context.ExamRecords
                .Where(r => r.Status == ExamRecordStatus.Submitted || r.Status == ExamRecordStatus.TimeOut)
                .AverageAsync(r => (double)r.TotalScore)
            : 0;

        // === Practice statistics ===
        var totalPracticeAttempts = await context.UserPracticeHistories.CountAsync();
        var practiceCorrect = await context.UserPracticeHistories.CountAsync(p => p.IsCorrect);
        var practiceAccuracy = totalPracticeAttempts > 0
            ? Math.Round((double)practiceCorrect / totalPracticeAttempts * 100, 1)
            : 0;

        // === Distribution channels ===
        var totalDistributionChannels = await context.DistributionChannels.CountAsync();
        var activeDistributionChannels = await context.DistributionChannels.CountAsync(d => d.IsEnabled);

        // === Top Tags (most used) ===
        // Note: QuestionTags links Questions and Tags. Group by TagId and count.
        // We need to join with Tags to get the name.
        var topTags = await context.Set<QuestionTag>()
            .GroupBy(qt => qt.TagId)
            .Select(g => new { TagId = g.Key, Count = g.Count() })
            .OrderByDescending(x => x.Count)
            .Take(5)
            .Join(context.Tags,
                  t => t.TagId,
                  tag => tag.Id,
                  (t, tag) => new TopTagItem { Name = tag.DisplayName, UsageCount = t.Count })
            .ToListAsync();

        // === Taxonomy Stats ===
        // Group tags by TaxonomyId (where TaxonomyId is not null)
        var taxonomyStats = await context.Tags
            .Where(t => t.TaxonomyId != null)
            .GroupBy(t => t.TaxonomyId)
            .Select(g => new { TaxonomyId = g.Key, Count = g.Count() })
            .Join(context.Set<Taxonomy>(),
                  g => g.TaxonomyId,
                  tax => tax.Id,
                  (g, tax) => new TaxonomyStatItem { Name = tax.Name, TagCount = g.Count })
            .OrderByDescending(x => x.TagCount)
            .ToListAsync();

        // === Recent exams (last 5) ===
        var recentExams = await context.Exams
            .OrderByDescending(e => e.CreationTime)
            .Take(5)
            .Select(e => new RecentExamItem
            {
                Id = e.Id,
                Title = e.Title,
                StartTime = e.StartTime,
                EndTime = e.EndTime,
                RecordCount = context.ExamRecords.Count(r => r.ExamId == e.Id),
                Status = e.EndTime <= now ? "Ended" :
                         e.StartTime <= now ? "Active" : "Upcoming",
                StatusBadgeClass = e.EndTime <= now ? "bg-secondary" :
                                   e.StartTime <= now ? "bg-success" : "bg-info"
            })
            .ToListAsync();

        // === Recent users (last 5) ===
        var recentUsers = await context.Users
            .OrderByDescending(u => u.CreationTime)
            .Take(5)
            .Select(u => new RecentUserItem
            {
                DisplayName = u.DisplayName,
                Email = u.Email,
                CreationTime = u.CreationTime
            })
            .ToListAsync();

        // === Business & conversion overview (only when user can read payment orders) ===
        var canReadBusinessMetrics = (await authorizationService.AuthorizeAsync(User, AppPermissionNames.CanReadPaymentOrders)).Succeeded;
        long revenueTodayInFen = 0;
        long revenueLast30DaysInFen = 0;
        var paidOrdersToday = 0;
        var paidOrdersLast30Days = 0;
        var unpaidOrdersLast30Days = 0;
        var activeVipUsers = 0;
        var newUsersLast7Days = 0;
        var activePracticeUsersLast7Days = 0;
        List<RecentPaidOrderItem> recentPaidOrders = [];

        if (canReadBusinessMetrics)
        {
            var shanghaiTodayStartUtc = GetShanghaiTodayStartUtc(now);
            var since30DaysUtc = now.AddDays(-30);
            var since7DaysUtc = now.AddDays(-7);

            revenueTodayInFen = await context.PaymentOrders.AsNoTracking()
                .Where(o => o.Status == PaymentOrderStatus.Paid && o.PaidAt >= shanghaiTodayStartUtc)
                .SumAsync(o => (long?)o.AmountInFen) ?? 0L;
            paidOrdersToday = await context.PaymentOrders.AsNoTracking()
                .CountAsync(o => o.Status == PaymentOrderStatus.Paid && o.PaidAt >= shanghaiTodayStartUtc);

            revenueLast30DaysInFen = await context.PaymentOrders.AsNoTracking()
                .Where(o => o.Status == PaymentOrderStatus.Paid && o.PaidAt >= since30DaysUtc)
                .SumAsync(o => (long?)o.AmountInFen) ?? 0L;
            paidOrdersLast30Days = await context.PaymentOrders.AsNoTracking()
                .CountAsync(o => o.Status == PaymentOrderStatus.Paid && o.PaidAt >= since30DaysUtc);
            unpaidOrdersLast30Days = await context.PaymentOrders.AsNoTracking()
                .CountAsync(o => o.CreatedAt >= since30DaysUtc &&
                                 (o.Status == PaymentOrderStatus.Pending ||
                                  o.Status == PaymentOrderStatus.Closed ||
                                  o.Status == PaymentOrderStatus.Failed));

            activeVipUsers = await context.VipMemberships.AsNoTracking()
                .Where(v => v.StartTime <= now && v.EndTime > now)
                .Select(v => v.UserId)
                .Distinct()
                .CountAsync();
            newUsersLast7Days = await context.Users.AsNoTracking()
                .CountAsync(u => u.CreationTime >= since7DaysUtc);
            activePracticeUsersLast7Days = await context.UserPracticeHistories.AsNoTracking()
                .Where(h => h.CreationTime >= since7DaysUtc)
                .Select(h => h.UserId)
                .Distinct()
                .CountAsync();

            recentPaidOrders = await context.PaymentOrders.AsNoTracking()
                .Where(o => o.Status == PaymentOrderStatus.Paid)
                .OrderByDescending(o => o.PaidAt).ThenByDescending(o => o.CreatedAt)
                .Take(5)
                .Select(o => new RecentPaidOrderItem
                {
                    Id = o.Id,
                    OutTradeNo = o.OutTradeNo,
                    StudentName = o.User != null && !string.IsNullOrWhiteSpace(o.User.DisplayName) ? o.User.DisplayName : "微信学员",
                    Description = o.Description,
                    CouponCode = o.Coupon != null ? o.Coupon.Code : null,
                    ChannelName = o.Coupon != null && o.Coupon.DistributionChannel != null
                        ? o.Coupon.DistributionChannel.AgencyName
                        : null,
                    AmountInFen = o.AmountInFen,
                    PaidAt = o.PaidAt
                })
                .ToListAsync();
        }

        var model = new IndexViewModel
        {
            TotalQuestions = totalQuestions,
            TotalMockPapers = totalMockPapers,
            TotalRealPapers = totalRealPapers,
            TotalExams = totalExams,
            TotalUsers = totalUsers,
            TotalKnowledgeCategories = totalKnowledgeCategories,
            TotalKnowledgePoints = totalKnowledgePoints,
            TotalTags = totalTags,
            TotalArticles = totalArticles,

            PublishedMockPapers = publishedMockPapers,
            PublishedRealPapers = publishedRealPapers,

            QuestionsChoice = questionsChoice,
            QuestionsBlank = questionsBlank,
            QuestionsBool = questionsBool,
            QuestionsShortAnswer = questionsShortAnswer,
            QuestionsEssay = questionsEssay,
            QuestionsNounExplanation = questionsNounExplanation,

            ExamsActive = examsActive,
            ExamsUpcoming = examsUpcoming,
            ExamsEnded = examsEnded,
            TotalExamRecords = totalExamRecords,
            ExamRecordsSubmitted = examRecordsSubmitted,
            ExamRecordsInProgress = examRecordsInProgress,
            ExamRecordsTimedOut = examRecordsTimedOut,
            AverageExamScore = averageExamScore,

            TotalPracticeAttempts = totalPracticeAttempts,
            PracticeCorrect = practiceCorrect,
            PracticeAccuracyPercent = practiceAccuracy,

            TotalDistributionChannels = totalDistributionChannels,
            ActiveDistributionChannels = activeDistributionChannels,

            TopTags = topTags,
            TaxonomyStats = taxonomyStats,

            RecentExams = recentExams,
            RecentUsers = recentUsers,

            CanReadBusinessMetrics = canReadBusinessMetrics,
            RevenueTodayInFen = revenueTodayInFen,
            RevenueLast30DaysInFen = revenueLast30DaysInFen,
            PaidOrdersToday = paidOrdersToday,
            PaidOrdersLast30Days = paidOrdersLast30Days,
            UnpaidOrdersLast30Days = unpaidOrdersLast30Days,
            ActiveVipUsers = activeVipUsers,
            NewUsersLast7Days = newUsersLast7Days,
            ActivePracticeUsersLast7Days = activePracticeUsersLast7Days,
            RecentPaidOrders = recentPaidOrders
        };

        return this.StackView(model);
    }

    private static DateTime GetShanghaiTodayStartUtc(DateTime utcNow)
    {
        try
        {
            var zone = TimeZoneInfo.FindSystemTimeZoneById("Asia/Shanghai");
            var localToday = TimeZoneInfo.ConvertTimeFromUtc(utcNow, zone).Date;
            return TimeZoneInfo.ConvertTimeToUtc(localToday, zone);
        }
        catch (TimeZoneNotFoundException)
        {
            return utcNow.AddHours(8).Date.AddHours(-8);
        }
    }
}
