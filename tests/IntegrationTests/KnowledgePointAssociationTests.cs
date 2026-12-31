using System.Net;
using System.Text.RegularExpressions;
using Aiursoft.DbTools;
using Aiursoft.WeChatExam.Services;
using Aiursoft.WeChatExam.Models;
using Aiursoft.WeChatExam.Entities;
using Aiursoft.WeChatExam.Tests.TestServices;
using Microsoft.EntityFrameworkCore;
using static Aiursoft.WebTools.Extends;

namespace Aiursoft.WeChatExam.Tests.IntegrationTests;

[TestClass]
public class KnowledgePointAssociationTests
{
    private readonly HttpClient _http;
    private IHost? _server;
    private readonly Guid _courseId = Guid.NewGuid();

    public KnowledgePointAssociationTests()
    {
        var cookieContainer = new CookieContainer();
        var handler = new HttpClientHandler
        {
            CookieContainer = cookieContainer,
            AllowAutoRedirect = false
        };
        _http = new HttpClient(handler);
    }

    [TestInitialize]
    public async Task CreateServer()
    {
        TestStartupWithMockWeChat.MockVipProductService = null;
        TestStartupWithMockWeChat.MockWeChatService = new StubWeChatService();
        TestStartupWithMockWeChat.MockWeChatPayService = new StubWeChatPayService();
        TestStartupWithMockWeChat.MockDistributionChannelService = new StubDistributionChannelService();
        using var reservation = new TestPortReservation();
        _http.BaseAddress = new Uri($"http://localhost:{reservation.Port}");
        _server = await AppAsync<TestStartupWithMockWeChat>(["--applicationName", "Aiursoft.WeChatExam"], port: reservation.Port);
        try
        {
            reservation.ConfigureServer(_server);
            await _server.UpdateDbAsync<WeChatExamDbContext>();
            await _server.SeedAsync();
            using (var scope = _server.Services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<WeChatExamDbContext>();
                db.TotalCategories.Add(new TotalCategory { Id = _courseId, Title = "Test course" });
                await db.SaveChangesAsync();
            }
            await _server.StartAsync();
        }
        catch
        {
            _server.Dispose();
            throw;
        }
    }

    [TestCleanup]
    public async Task CleanServer()
    {
        if (_server == null) return;
        await _server.StopAsync();
        _server.Dispose();
    }

    private async Task<string> GetAntiCsrfToken(string url)
    {
        var response = await _http.GetAsync(url);
        response.EnsureSuccessStatusCode();
        var html = await response.Content.ReadAsStringAsync();
        var match = Regex.Match(html,
            @"<input name=""__RequestVerificationToken"" type=""hidden"" value=""([^""]+)"" />");
        if (!match.Success)
        {
            throw new InvalidOperationException($"Could not find anti-CSRF token on page: {url}");
        }

        return match.Groups[1].Value;
    }

    private async Task LoginAsAdminAsync()
    {
        var email = "admin@default.com"; 
        var password = "Admin@123456!";

        var loginToken = await GetAntiCsrfToken("/Account/Login");
        var loginContent = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            { "EmailOrUserName", email },
            { "Password", password },
            { "__RequestVerificationToken", loginToken }
        });
        var loginResponse = await _http.PostAsync("/Account/Login", loginContent);
        Assert.AreEqual(HttpStatusCode.Found, loginResponse.StatusCode);
    }

    [TestMethod]
    public async Task KnowledgeEditorRejectsNewTextExercisesButPreservesLegacyLinks()
    {
        await LoginAsAdminAsync();
        using var scope = _server!.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<WeChatExamDbContext>();
        var period = QuestionPeriodAssignmentTests.TestPeriod(isFree: true);
        var directory = new KnowledgeCategory { Id = Guid.NewGuid(), Title = "Free directory", TotalCategoryId = _courseId, IsFree = true };
        var choice = new Question { Id = Guid.NewGuid(), Content = "Choice exercise", QuestionCategory = period, QuestionType = QuestionType.Choice };
        var blank = new Question { Id = Guid.NewGuid(), Content = "Blank exercise", QuestionCategory = period, QuestionType = QuestionType.Blank };
        var legacy = new KnowledgePoint { Id = Guid.NewGuid(), Title = "Legacy lesson", Content = "Original body" };
        db.AddRange(directory, choice, blank, legacy,
            new KnowledgeCategoryKnowledgePoint { KnowledgePointId = legacy.Id, KnowledgeCategoryId = directory.Id },
            new KnowledgePointQuestion { KnowledgePointId = legacy.Id, QuestionId = blank.Id });
        await db.SaveChangesAsync();

        var create = new Dictionary<string, string> { ["Title"] = "New lesson", ["Content"] = "New body",
            ["SelectedKnowledgeCategoryIds[0]"] = directory.Id.ToString(),
            ["SelectedQuestionIds[0]"] = blank.Id.ToString(),
            ["__RequestVerificationToken"] = await GetAntiCsrfToken("/KnowledgePoints/Create") };
        var rejected = await _http.PostAsync("/KnowledgePoints/Create", new FormUrlEncodedContent(create));
        Assert.AreEqual(HttpStatusCode.OK, rejected.StatusCode);
        Assert.Contains("support choice questions only", await rejected.Content.ReadAsStringAsync());
        Assert.IsFalse(await db.KnowledgePoints.AnyAsync(k => k.Title == "New lesson"));

        // A legacy text link is visible and removable, but must not lock unrelated lesson edits.
        var legacyUrl = $"/KnowledgePoints/Edit/{legacy.Id}";
        var legacyHtml = await _http.GetStringAsync(legacyUrl);
        Assert.Contains("not supported here", legacyHtml);
        var edit = new Dictionary<string, string> { ["Id"] = legacy.Id.ToString(), ["Title"] = "Updated legacy lesson",
            ["Content"] = "Updated body", ["SelectedKnowledgeCategoryIds[0]"] = directory.Id.ToString(),
            ["SelectedQuestionIds[0]"] = blank.Id.ToString(),
            ["__RequestVerificationToken"] = await GetAntiCsrfToken(legacyUrl) };
        Assert.AreEqual(HttpStatusCode.Found, (await _http.PostAsync(legacyUrl, new FormUrlEncodedContent(edit))).StatusCode);
        db.ChangeTracker.Clear();
        Assert.IsTrue(await db.KnowledgePointQuestions.AnyAsync(k => k.KnowledgePointId == legacy.Id && k.QuestionId == blank.Id));

        edit["SelectedQuestionIds[1]"] = choice.Id.ToString();
        edit["__RequestVerificationToken"] = await GetAntiCsrfToken(legacyUrl);
        Assert.AreEqual(HttpStatusCode.Found, (await _http.PostAsync(legacyUrl, new FormUrlEncodedContent(edit))).StatusCode);
        db.ChangeTracker.Clear();
        Assert.AreEqual(2, await db.KnowledgePointQuestions.CountAsync(k => k.KnowledgePointId == legacy.Id));

        // A newly introduced text link is rejected even if the editor is posted directly.
        edit["SelectedQuestionIds[0]"] = choice.Id.ToString();
        edit["SelectedQuestionIds[1]"] = blank.Id.ToString();
        var clean = new KnowledgePoint { Id = Guid.NewGuid(), Title = "Clean lesson", Content = "Body" };
        db.AddRange(clean, new KnowledgeCategoryKnowledgePoint { KnowledgePointId = clean.Id, KnowledgeCategoryId = directory.Id },
            new KnowledgePointQuestion { KnowledgePointId = clean.Id, QuestionId = choice.Id });
        await db.SaveChangesAsync();
        edit["Id"] = clean.Id.ToString();
        var cleanUrl = $"/KnowledgePoints/Edit/{clean.Id}";
        edit["__RequestVerificationToken"] = await GetAntiCsrfToken(cleanUrl);
        rejected = await _http.PostAsync(cleanUrl, new FormUrlEncodedContent(edit));
        Assert.AreEqual(HttpStatusCode.OK, rejected.StatusCode);
        Assert.Contains("support choice questions only", await rejected.Content.ReadAsStringAsync());
        db.ChangeTracker.Clear();
        Assert.AreEqual(choice.Id, (await db.KnowledgePointQuestions.SingleAsync(k => k.KnowledgePointId == clean.Id)).QuestionId);

        var questionUrl = $"/Questions/Edit/{choice.Id}";
        var changeType = new Dictionary<string, string> { ["Id"] = choice.Id.ToString(), ["Content"] = choice.Content,
            ["QuestionType"] = QuestionType.Blank.ToString(), ["GradingStrategy"] = GradingStrategy.ExactMatch.ToString(),
            ["QuestionCategoryId"] = period.Id.ToString(), ["StandardAnswer"] = "answer",
            ["__RequestVerificationToken"] = await GetAntiCsrfToken(questionUrl) };
        rejected = await _http.PostAsync(questionUrl, new FormUrlEncodedContent(changeType));
        Assert.AreEqual(HttpStatusCode.OK, rejected.StatusCode);
        Assert.Contains("support choice questions only", await rejected.Content.ReadAsStringAsync());
        db.ChangeTracker.Clear();
        Assert.AreEqual(QuestionType.Choice, (await db.Questions.FindAsync(choice.Id))!.QuestionType);
    }

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(false, true)]
    [DataRow(true, false)]
    [DataRow(true, true)]
    public async Task InvalidExerciseSelectionPreservesLessonUntilCorrected(bool editing, bool duplicate)
    {
        await LoginAsAdminAsync();
        using var scope = _server!.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<WeChatExamDbContext>();
        var directory = new KnowledgeCategory { Title = "Lesson directory", TotalCategoryId = _courseId, IsFree = true };
        var original = new Question { Id = Guid.NewGuid(), Content = "Original exercise", QuestionCategory = QuestionPeriodAssignmentTests.TestPeriod(isFree: true) };
        var selected = new Question { Id = Guid.NewGuid(), Content = "Selected exercise", QuestionCategoryId = original.QuestionCategory.Id };
        var deleted = new Question { Id = Guid.NewGuid(), Content = "Deleted after opening editor", QuestionCategoryId = original.QuestionCategory.Id };
        var lesson = new KnowledgePoint { Id = Guid.NewGuid(), Title = "Saved lesson", Content = "Saved body" };
        db.AddRange(directory, original, selected, deleted);
        if (editing)
        {
            db.AddRange(lesson,
                new KnowledgeCategoryKnowledgePoint { KnowledgePointId = lesson.Id, KnowledgeCategoryId = directory.Id, OrderIndex = 7 },
                new KnowledgePointQuestion { KnowledgePointId = lesson.Id, QuestionId = original.Id });
        }
        await db.SaveChangesAsync();
        var lessonCount = await db.KnowledgePoints.CountAsync();
        var placementCount = await db.KnowledgeCategoryKnowledgePoints.CountAsync();
        var exerciseCount = await db.KnowledgePointQuestions.CountAsync();
        var url = editing ? $"/KnowledgePoints/Edit/{lesson.Id}" : "/KnowledgePoints/Create";
        var token = await GetAntiCsrfToken(url);
        db.Questions.Remove(deleted);
        await db.SaveChangesAsync();

        var fields = new Dictionary<string, string>
        {
            ["Id"] = lesson.Id.ToString(), ["Title"] = "Unsaved lesson", ["Content"] = "Unsaved body",
            ["SelectedKnowledgeCategoryIds[0]"] = directory.Id.ToString(),
            ["SelectedQuestionIds[0]"] = selected.Id.ToString(),
            ["SelectedQuestionIds[1]"] = (duplicate ? selected.Id : deleted.Id).ToString(),
            ["__RequestVerificationToken"] = token
        };
        var invalid = await _http.PostAsync(url, new FormUrlEncodedContent(fields));
        Assert.AreEqual(HttpStatusCode.OK, invalid.StatusCode);
        var html = await invalid.Content.ReadAsStringAsync();
        Assert.Contains("Select existing questions without duplicates.", html);
        Assert.Contains("Unsaved lesson", html);
        Assert.Contains("Unsaved body", html);
        Assert.Contains(directory.Title, html);
        Assert.Contains(selected.Content, html);
        Assert.DoesNotContain(deleted.Content, html);
        db.ChangeTracker.Clear();
        Assert.AreEqual(lessonCount, await db.KnowledgePoints.CountAsync());
        Assert.AreEqual(placementCount, await db.KnowledgeCategoryKnowledgePoints.CountAsync());
        Assert.AreEqual(exerciseCount, await db.KnowledgePointQuestions.CountAsync());
        if (editing)
        {
            Assert.AreEqual("Saved body", (await db.KnowledgePoints.SingleAsync(k => k.Id == lesson.Id)).Content);
            Assert.AreEqual("Saved lesson", (await db.KnowledgePoints.SingleAsync(k => k.Id == lesson.Id)).Title);
            Assert.AreEqual(original.Id, (await db.KnowledgePointQuestions.SingleAsync(k => k.KnowledgePointId == lesson.Id)).QuestionId);
        }

        // Correct the selection on the returned form, without reopening and losing the draft.
        fields.Remove("SelectedQuestionIds[1]");
        fields["__RequestVerificationToken"] = Regex.Match(html,
            @"<input name=""__RequestVerificationToken"" type=""hidden"" value=""([^""]+)"" />").Groups[1].Value;
        var saved = await _http.PostAsync(url, new FormUrlEncodedContent(fields));
        Assert.AreEqual(HttpStatusCode.Found, saved.StatusCode);
        db.ChangeTracker.Clear();
        var savedId = Guid.Parse(saved.Headers.Location!.OriginalString.Split('/').Last());
        var result = await db.KnowledgePoints.SingleAsync(k => k.Id == savedId);
        Assert.AreEqual("Unsaved lesson", result.Title);
        Assert.AreEqual("Unsaved body", result.Content);
        Assert.AreEqual(lessonCount + (editing ? 0 : 1), await db.KnowledgePoints.CountAsync());
        Assert.AreEqual(selected.Id, (await db.KnowledgePointQuestions.SingleAsync(k => k.KnowledgePointId == result.Id)).QuestionId);
        var placement = await db.KnowledgeCategoryKnowledgePoints.SingleAsync(k => k.KnowledgePointId == result.Id);
        Assert.AreEqual(directory.Id, placement.KnowledgeCategoryId);
        Assert.AreEqual(editing ? 7 : 0, placement.OrderIndex);
    }

    [TestMethod]
    public async Task KnowledgeContentRemainsInItsCategoryWithoutASecondHierarchy()
    {
        await LoginAsAdminAsync();
        using var scope = _server!.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<WeChatExamDbContext>();
        var course = new TotalCategory { Title = "Music history" };
        var chapter = new KnowledgeCategory { Title = "Early music", TotalCategoryId = course.Id, IsFree = true };
        var question = new Question { QuestionCategory = QuestionPeriodAssignmentTests.TestPeriod(isFree: true), Id = Guid.NewGuid(), Content = "Related exercise" };
        db.AddRange(course, chapter, question);
        await db.SaveChangesAsync();

        var createHtml = await _http.GetStringAsync("/KnowledgePoints/Create");
        Assert.DoesNotContain("name=\"ParentId\"", createHtml);
        var response = await _http.PostAsync("/KnowledgePoints/Create", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["Title"] = "Overview",
            ["Content"] = "Original lesson content",
            ["SelectedKnowledgeCategoryIds[0]"] = chapter.Id.ToString(),
            ["SelectedQuestionIds[0]"] = question.Id.ToString(),
            ["__RequestVerificationToken"] = await GetAntiCsrfToken("/KnowledgePoints/Create")
        }));
        Assert.AreEqual(HttpStatusCode.Found, response.StatusCode);
        var id = Guid.Parse(response.Headers.Location!.OriginalString.Split('/').Last());
        var editUrl = $"/KnowledgePoints/Edit/{id}";
        var editHtml = await _http.GetStringAsync(editUrl);
        Assert.DoesNotContain("name=\"ParentId\"", editHtml);

        // Validation errors must still show the editor and its category/exercise choices.
        var fields = new Dictionary<string, string>
        {
            ["Id"] = id.ToString(), ["Title"] = "", ["Content"] = "Updated lesson content",
            ["SelectedKnowledgeCategoryIds[0]"] = chapter.Id.ToString(),
            ["SelectedQuestionIds[0]"] = question.Id.ToString(),
            ["__RequestVerificationToken"] = await GetAntiCsrfToken(editUrl)
        };
        var invalid = await _http.PostAsync(editUrl, new FormUrlEncodedContent(fields));
        Assert.AreEqual(HttpStatusCode.OK, invalid.StatusCode);
        var invalidHtml = await invalid.Content.ReadAsStringAsync();
        Assert.Contains(chapter.Title, invalidHtml);
        Assert.DoesNotContain("name=\"ParentId\"", invalidHtml);
        fields["Title"] = "Updated overview";
        fields["__RequestVerificationToken"] = await GetAntiCsrfToken(editUrl);
        var edited = await _http.PostAsync(editUrl, new FormUrlEncodedContent(fields));
        Assert.AreEqual(HttpStatusCode.Found, edited.StatusCode);

        var content = await _http.GetStringAsync($"/api/KnowledgePoints?knowledgeCategoryId={chapter.Id}");
        Assert.Contains("Updated lesson content", content);
        Assert.Contains(question.Content, content);
        var list = await _http.GetStringAsync("/KnowledgePoints");
        Assert.Contains("Updated overview", list);
        Assert.Contains($"/KnowledgeCategories/Details/{chapter.Id}", list);
        Assert.DoesNotContain("tree-tab", list);
        Assert.AreEqual(HttpStatusCode.NotFound, (await _http.GetAsync("/api/KnowledgePoints/all")).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await _http.GetAsync($"/api/KnowledgePoints/all/{id}")).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await _http.GetAsync($"/api/KnowledgePoints/{id}")).StatusCode);

        var deletion = await _http.PostAsync($"/KnowledgePoints/Delete/{id}", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = await GetAntiCsrfToken($"/KnowledgePoints/Delete/{id}")
        }));
        Assert.AreEqual(HttpStatusCode.Found, deletion.StatusCode);
        db.ChangeTracker.Clear();
        Assert.IsFalse(await db.KnowledgePoints.AnyAsync(p => p.Id == id));
        Assert.AreEqual(course.Id, (await db.KnowledgeCategories.FindAsync(chapter.Id))!.TotalCategoryId);
        Assert.IsNotNull(await db.Questions.FindAsync(question.Id));
    }

    [TestMethod]
    public async Task TestKnowledgePointCategoryAssociation()
    {
        await LoginAsAdminAsync();

        // 1. Create a Category
        var categoryTitle = "Test Association Category";
        var createCatToken = await GetAntiCsrfToken("/KnowledgeCategories/Create");
        var createCatContent = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            { "Title", categoryTitle },
            { "TotalCategoryId", _courseId.ToString() },
            { "__RequestVerificationToken", createCatToken }
        });
        var createCatResponse = await _http.PostAsync("/KnowledgeCategories/Create", createCatContent);
        Assert.AreEqual(HttpStatusCode.Found, createCatResponse.StatusCode);
        var categoryId = createCatResponse.Headers.Location!.OriginalString.Split('/').Last().Split('?')[0];

        // 2. Create a Knowledge Point
        var kpTitle = "Test Association KP";
        var kpContent = "Test KP Content";
        var createKpToken = await GetAntiCsrfToken("/KnowledgePoints/Create");
        var createKpContent = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            { "Title", kpTitle },
            { "Content", kpContent },
            { "__RequestVerificationToken", createKpToken }
        });
        var createKpResponse = await _http.PostAsync("/KnowledgePoints/Create", createKpContent);
        Assert.AreEqual(HttpStatusCode.Found, createKpResponse.StatusCode);
        var kpId = createKpResponse.Headers.Location!.OriginalString.Split('/').Last().Split('?')[0];

        // 3. Associate them via Knowledge Point Edit
        var editKpToken = await GetAntiCsrfToken($"/KnowledgePoints/Edit/{kpId}");
        var editKpContent = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            { "Id", kpId },
            { "Title", kpTitle },
            { "Content", kpContent },
            { "SelectedKnowledgeCategoryIds[0]", categoryId },
            { "__RequestVerificationToken", editKpToken }
        });
        var editKpResponse = await _http.PostAsync($"/KnowledgePoints/Edit/{kpId}", editKpContent);
        Assert.AreEqual(HttpStatusCode.Found, editKpResponse.StatusCode);

        // 4. Verify Association in Knowledge Point Details
        var kpDetailsResponse = await _http.GetAsync($"/KnowledgePoints/Details/{kpId}");
        kpDetailsResponse.EnsureSuccessStatusCode();
        var kpDetailsHtml = await kpDetailsResponse.Content.ReadAsStringAsync();
        Assert.Contains(categoryTitle, kpDetailsHtml, "Knowledge Point details should show associated category");

        // 5. Verify Association in Category Details
        var catDetailsResponse = await _http.GetAsync($"/KnowledgeCategories/Details/{categoryId}");
        catDetailsResponse.EnsureSuccessStatusCode();
        var catDetailsHtml = await catDetailsResponse.Content.ReadAsStringAsync();
        Assert.Contains(kpTitle, catDetailsHtml, "Category details should show associated knowledge point");
    }

    [TestMethod]
    public async Task TestKnowledgePointCategoryAssociationAtCreation()
    {
        await LoginAsAdminAsync();

        // 1. Create a Category
        var categoryTitle = "Created Category";
        var createCatToken = await GetAntiCsrfToken("/KnowledgeCategories/Create");
        var createCatContent = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            { "Title", categoryTitle },
            { "TotalCategoryId", _courseId.ToString() },
            { "__RequestVerificationToken", createCatToken }
        });
        var createCatResponse = await _http.PostAsync("/KnowledgeCategories/Create", createCatContent);
        Assert.AreEqual(HttpStatusCode.Found, createCatResponse.StatusCode);
        var categoryId = createCatResponse.Headers.Location!.OriginalString.Split('/').Last().Split('?')[0];

        // 2. Create a Knowledge Point with the category
        var kpTitle = "KP with Category";
        var kpContent = "KP Content";
        var createKpToken = await GetAntiCsrfToken("/KnowledgePoints/Create");
        var createKpContent = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            { "Title", kpTitle },
            { "Content", kpContent },
            { "SelectedKnowledgeCategoryIds[0]", categoryId },
            { "__RequestVerificationToken", createKpToken }
        });
        var createKpResponse = await _http.PostAsync("/KnowledgePoints/Create", createKpContent);
        Assert.AreEqual(HttpStatusCode.Found, createKpResponse.StatusCode);
        var kpId = createKpResponse.Headers.Location!.OriginalString.Split('/').Last().Split('?')[0];

        // 3. Verify Association in Knowledge Point Details
        var kpDetailsResponse = await _http.GetAsync($"/KnowledgePoints/Details/{kpId}");
        kpDetailsResponse.EnsureSuccessStatusCode();
        var kpDetailsHtml = await kpDetailsResponse.Content.ReadAsStringAsync();
        Assert.Contains(categoryTitle, kpDetailsHtml, "Knowledge Point details should show associated category after creation");

        // 4. Verify Association in Category Details
        var catDetailsResponse = await _http.GetAsync($"/KnowledgeCategories/Details/{categoryId}");
        catDetailsResponse.EnsureSuccessStatusCode();
        var catDetailsHtml = await catDetailsResponse.Content.ReadAsStringAsync();
        Assert.Contains(kpTitle, catDetailsHtml, "Category details should show associated knowledge point after creation");
    }

    [TestMethod]
    public async Task KnowledgeCategoryKnowledgePointOrderAffectsMiniProgramApi()
    {
        await LoginAsAdminAsync();

        var categoryToken = await GetAntiCsrfToken("/KnowledgeCategories/Create");
        var categoryResponse = await _http.PostAsync("/KnowledgeCategories/Create", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            { "Title", $"Ordered category {Guid.NewGuid()}" },
            { "IsFree", "true" },
            { "TotalCategoryId", _courseId.ToString() },
            { "__RequestVerificationToken", categoryToken }
        }));
        Assert.AreEqual(HttpStatusCode.Found, categoryResponse.StatusCode);
        var categoryId = categoryResponse.Headers.Location!.OriginalString.Split('/').Last().Split('?')[0];

        async Task<(string Id, string Title)> CreateKnowledgePointAsync(string title)
        {
            var token = await GetAntiCsrfToken("/KnowledgePoints/Create");
            var response = await _http.PostAsync("/KnowledgePoints/Create", new FormUrlEncodedContent(new Dictionary<string, string>
            {
                { "Title", title },
                { "Content", $"Content for {title}" },
                { "SelectedKnowledgeCategoryIds[0]", categoryId },
                { "__RequestVerificationToken", token }
            }));
            Assert.AreEqual(HttpStatusCode.Found, response.StatusCode);
            return (response.Headers.Location!.OriginalString.Split('/').Last().Split('?')[0], title);
        }

        var first = await CreateKnowledgePointAsync($"First knowledge point {Guid.NewGuid()}");
        var second = await CreateKnowledgePointAsync($"Second knowledge point {Guid.NewGuid()}");

        var detailsUrl = $"/KnowledgeCategories/Details/{categoryId}";
        var orderToken = await GetAntiCsrfToken(detailsUrl);
        var detailsHtml = await (await _http.GetAsync(detailsUrl)).Content.ReadAsStringAsync();
        Assert.Contains("knowledge-points-sortable", detailsHtml);

        var orderRequest = new HttpRequestMessage(
            HttpMethod.Post,
            $"/KnowledgeCategories/UpdateKnowledgePointOrder/{categoryId}")
        {
            Content = new StringContent(
                Newtonsoft.Json.JsonConvert.SerializeObject(new[] { second.Id, first.Id }),
                System.Text.Encoding.UTF8,
                "application/json")
        };
        orderRequest.Headers.Add("RequestVerificationToken", orderToken);
        var orderResponse = await _http.SendAsync(orderRequest);
        Assert.AreEqual(HttpStatusCode.OK, orderResponse.StatusCode);

        var apiResponse = await _http.GetAsync($"/api/KnowledgePoints?knowledgeCategoryId={categoryId}");
        apiResponse.EnsureSuccessStatusCode();
        var apiJson = await apiResponse.Content.ReadAsStringAsync();
        Assert.IsTrue(
            apiJson.IndexOf(second.Title, StringComparison.Ordinal) < apiJson.IndexOf(first.Title, StringComparison.Ordinal),
            "The mini-program API should return knowledge points in the saved category order.");

        var invalidRequest = new HttpRequestMessage(
            HttpMethod.Post,
            $"/KnowledgeCategories/UpdateKnowledgePointOrder/{categoryId}")
        {
            Content = new StringContent(
                Newtonsoft.Json.JsonConvert.SerializeObject(new[] { first.Id }),
                System.Text.Encoding.UTF8,
                "application/json")
        };
        invalidRequest.Headers.Add("RequestVerificationToken", orderToken);
        var invalidResponse = await _http.SendAsync(invalidRequest);
        Assert.AreEqual(HttpStatusCode.BadRequest, invalidResponse.StatusCode);
    }
    [TestMethod]
    [DataRow(" 伯牙", " 伯牙", "伯牙")]
    [DataRow("\t伯牙 \r\n", "\t伯牙 \r\n", "伯牙")]
    [DataRow("\u3000伯牙\u00a0", "\u3000伯牙\u00a0", "伯牙")]
    [DataRow("Ludwig van Beethoven", "Ludwig van Beethoven", "Ludwig van Beethoven")]
    public async Task KnowledgePointAnswersSupportClientsThatTrimSelectedOptions(
        string storedAnswer, string selectedOption, string expectedAnswer)
    {
        using var scope = _server!.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<WeChatExamDbContext>();
        var category = new KnowledgeCategory { Title = "Answer comparison course", TotalCategoryId = _courseId, IsFree = true };
        var point = new KnowledgePoint { Id = Guid.NewGuid(), Title = "Related lesson", Content = "Lesson content" };
        var metadata = Newtonsoft.Json.JsonConvert.SerializeObject(new { options = new[] { selectedOption, "Another musician" } });
        var question = new Question
        {
            QuestionCategory = QuestionPeriodAssignmentTests.TestPeriod(isFree: true),
            Id = Guid.NewGuid(), Content = "Who played the instrument?", QuestionType = QuestionType.Choice,
            StandardAnswer = storedAnswer, Metadata = metadata
        };
        db.AddRange(category, point, question,
            new KnowledgeCategoryKnowledgePoint { KnowledgeCategoryId = category.Id, KnowledgePointId = point.Id },
            new KnowledgePointQuestion { KnowledgePointId = point.Id, QuestionId = question.Id });
        await db.SaveChangesAsync();

        var response = await _http.GetAsync($"/api/KnowledgePoints?knowledgeCategoryId={category.Id}");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        using var json = System.Text.Json.JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var linkedQuestion = json.RootElement.EnumerateArray().Single()
            .GetProperty("questions").EnumerateArray().Single();
        Assert.AreEqual(question.Id, linkedQuestion.GetProperty("id").GetGuid());
        var answer = linkedQuestion.GetProperty("answer").GetString();
        Assert.AreEqual(expectedAnswer, answer);
        // Deployed clients trim the selected option before checking the API answer.
        Assert.AreEqual(selectedOption.Trim(), answer);

        using var verificationScope = _server.Services.CreateScope();
        var verificationDb = verificationScope.ServiceProvider.GetRequiredService<WeChatExamDbContext>();
        var stored = await verificationDb.Questions.FindAsync(question.Id);
        Assert.IsNotNull(stored);
        Assert.AreEqual(storedAnswer, stored.StandardAnswer);
        Assert.AreEqual(metadata, stored.Metadata);
    }

    [TestMethod]
    public async Task ContentChecksRequirePermissionAndRenderReadOnlyResults()
    {
        var anonymous = await _http.GetAsync("/ContentChecks/Results");
        Assert.AreEqual(HttpStatusCode.Found, anonymous.StatusCode);
        await LoginAsAdminAsync();
        var initial = await _http.GetStringAsync("/ContentChecks");
        StringAssert.Contains(initial, "Start check");
        Assert.IsFalse(initial.Contains("name=\"search\""));
        using (var scope = _server!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<WeChatExamDbContext>();
            for (var i = 0; i < 55; i++)
                db.Questions.Add(new Question
                {
                    Content = $"Diagnostic question {i}",
                    QuestionCategory = QuestionPeriodAssignmentTests.TestPeriod()
                });
            await db.SaveChangesAsync();
        }
        var first = await _http.GetStringAsync("/ContentChecks/Results?rule=VIP002&search=Diagnostic");
        Assert.AreEqual(12, Regex.Matches(first, "<article ").Count);
        StringAssert.Contains(first, "Page 1 of 5");
        var second = await _http.GetStringAsync("/ContentChecks/Results?rule=VIP002&search=Diagnostic&page=2");
        Assert.AreEqual(12, Regex.Matches(second, "<article ").Count);
        var last = await _http.GetStringAsync("/ContentChecks/Results?rule=VIP002&search=Diagnostic&page=5");
        Assert.AreEqual(7, Regex.Matches(last, "<article ").Count);
        var filter = await _http.GetStringAsync("/ContentChecks/Results?rule=VIP002&search=Diagnostic%20question%2054");
        Assert.AreEqual(1, Regex.Matches(filter, "<article ").Count);
        Assert.IsFalse(filter.Contains("<table"));
        var detailsUrl = WebUtility.HtmlDecode(Regex.Match(filter, "href=\"([^\"]*/ContentChecks/Details[^\"]*)\"").Groups[1].Value);
        Assert.IsFalse(string.IsNullOrEmpty(detailsUrl));
        var detail = await _http.GetStringAsync(detailsUrl);
        StringAssert.Contains(detail, "/Questions/Edit/");
        StringAssert.Contains(detail, "Who can open this content?");
        using var checkScope = _server!.Services.CreateScope();
        var checkDb = checkScope.ServiceProvider.GetRequiredService<WeChatExamDbContext>();
        Assert.AreEqual(55, checkDb.Questions.Count(q => q.Content.StartsWith("Diagnostic") && !q.QuestionCategory!.IsFree));
        var cultureResponse = await _http.PostAsync("/Culture/Set", new FormUrlEncodedContent(new Dictionary<string, string> { ["culture"] = "zh-CN", ["returnUrl"] = "/ContentChecks" }));
        Assert.AreEqual(HttpStatusCode.Found, cultureResponse.StatusCode);
        var chinese = WebUtility.HtmlDecode(await _http.GetStringAsync(detailsUrl));
        var culture = System.Globalization.CultureInfo.GetCultureInfo("zh-CN");
        var viewResources = new System.Resources.ResourceManager("Aiursoft.WeChatExam.Resources.Views.ContentChecks.Details", typeof(Startup).Assembly);
        var controllerResources = new System.Resources.ResourceManager("Aiursoft.WeChatExam.Resources.Controllers.Management.ContentChecksController", typeof(Startup).Assembly);
        StringAssert.Contains(chinese, viewResources.GetResourceSet(culture, true, false)!.GetString("Who can open this content?")!);
        StringAssert.Contains(chinese, controllerResources.GetResourceSet(culture, true, false)!.GetString("No suitable VIP is currently available to buy")!);
        // Correcting period pricing between listing and opening it returns a fresh list.
        var question = checkDb.Questions.Include(q => q.QuestionCategory)
            .Single(q => q.Content == "Diagnostic question 54");
        question.QuestionCategory!.IsFree = true;
        await checkDb.SaveChangesAsync();
        var stale = await _http.GetAsync(detailsUrl);
        Assert.AreEqual(HttpStatusCode.Found, stale.StatusCode);
        StringAssert.Contains(stale.Headers.Location!.OriginalString, "changed=true");
        var stalePage = await _http.GetAsync(stale.Headers.Location);
        Assert.AreEqual(HttpStatusCode.OK, stalePage.StatusCode);
    }

    [TestMethod]
    public async Task LegacyPaperCheckExplainsMigrationAndLinksItsEditor()
    {
        var paper = new Paper { Title = "Archive awaiting migration", Status = PaperStatus.Draft };
        using (var scope = _server!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<WeChatExamDbContext>();
            db.Papers.Add(paper);
            await db.SaveChangesAsync();
        }
        await LoginAsAdminAsync();
        var html = await _http.GetStringAsync($"/ContentChecks/Results?rule=PAPER005&search={paper.Id}");
        StringAssert.Contains(html, "This legacy paper needs migration");
        var url = WebUtility.HtmlDecode(Regex.Match(html, "href=\"([^\"]*/ContentChecks/Details[^\"]*)\"").Groups[1].Value);
        var details = WebUtility.HtmlDecode(await _http.GetStringAsync(url));
        StringAssert.Contains(details, "Confirm its course or institution with the development team");
        StringAssert.Contains(details, $"/Papers/Edit/{paper.Id}");
        Assert.DoesNotContain("/api/Papers", details);
        using var editor = await _http.GetAsync($"/Papers/Edit/{paper.Id}");
        Assert.AreEqual(HttpStatusCode.OK, editor.StatusCode);
        using var cultureResponse = await _http.PostAsync("/Culture/Set", new FormUrlEncodedContent(new Dictionary<string, string> { ["culture"] = "zh-CN", ["returnUrl"] = "/ContentChecks" }));
        Assert.AreEqual(HttpStatusCode.Found, cultureResponse.StatusCode);
        var chinese = WebUtility.HtmlDecode(await _http.GetStringAsync(url));
        var culture = System.Globalization.CultureInfo.GetCultureInfo("zh-CN");
        var resources = new System.Resources.ResourceManager("Aiursoft.WeChatExam.Resources.Controllers.Management.ContentChecksController", typeof(Startup).Assembly);
        var title = resources.GetResourceSet(culture, true, false)!.GetString("This legacy paper needs migration");
        Assert.IsNotNull(title);
        StringAssert.Contains(chinese, title);
    }

    [TestMethod]
    public async Task ContentChecksLinkIndependentPaperOwnersAndPreserveInstitutionSelection()
    {
        var school = new Institution { Title = "Diagnostic school" };
        var real = new RealPaper { Title = "Diagnostic real paper", InstitutionId = school.Id, Status = PaperStatus.Frozen };
        var mock = new MockPaper { Title = "Diagnostic mock paper", TotalCategoryId = _courseId, Status = PaperStatus.Publishable };
        using (var scope = _server!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<WeChatExamDbContext>();
            db.AddRange(school, real, mock);
            await db.SaveChangesAsync();
        }
        await LoginAsAdminAsync();
        foreach (var (id, controller, action) in new[] { (real.Id, "RealPapers", "Versions"), (mock.Id, "MockPapers", "Edit") })
        {
            var html = await _http.GetStringAsync($"/ContentChecks/Results?rule=PAPER001&search={id}&institutions={school.Id}");
            var url = WebUtility.HtmlDecode(Regex.Match(html, "href=\"([^\"]*/ContentChecks/Details[^\"]*)\"").Groups[1].Value);
            StringAssert.Contains(url, $"institutions={school.Id}");
            var details = WebUtility.HtmlDecode(await _http.GetStringAsync(url));
            StringAssert.Contains(details, $"/{controller}/{action}/{id}");
            StringAssert.Contains(details, "Active institution VIPs");
            Assert.DoesNotContain("Legacy real-exam VIP (all institutions)", details);
            using var editor = await _http.GetAsync($"/{controller}/{action}/{id}");
            Assert.AreEqual(HttpStatusCode.OK, editor.StatusCode);
            if (controller == "RealPapers")
            {
                StringAssert.Contains(details, $"/Institutions/Edit/{school.Id}");
                using var institutionEditor = await _http.GetAsync($"/Institutions/Edit/{school.Id}");
                Assert.AreEqual(HttpStatusCode.OK, institutionEditor.StatusCode);
            }
        }
    }

    [TestMethod]
    public async Task ContentCheckPermissionDoesNotExposeUnauthorizedEditLinks()
    {
        using var scope = _server!.Services.CreateScope();
        var manager = scope.ServiceProvider.GetRequiredService<Microsoft.AspNetCore.Identity.UserManager<User>>();
        var db = scope.ServiceProvider.GetRequiredService<WeChatExamDbContext>();
        var question = new Question { QuestionCategory = QuestionPeriodAssignmentTests.TestPeriod(), Id = Guid.NewGuid(), Content = "Restricted editor" };
        var tag = new Tag { DisplayName = "Diagnostic shared tag", NormalizedName = "DIAGNOSTIC SHARED TAG",  Taxonomy = new Taxonomy { Name = "Diagnostic taxonomy" } };
        db.AddRange(question, tag);
        await db.SaveChangesAsync();
        db.QuestionTags.Add(new QuestionTag { QuestionId = question.Id, TagId = tag.Id });
        await db.SaveChangesAsync();
        foreach (var permitted in new[] { false, true })
        {
            var email = $"content-check-{permitted}@example.com";
            var user = new User { UserName = email, Email = email, DisplayName = "Reviewer", EmailConfirmed = true };
            Assert.IsTrue((await manager.CreateAsync(user, "Admin@123456!")).Succeeded);
            if (permitted)
                Assert.IsTrue((await manager.AddClaimAsync(user, new System.Security.Claims.Claim(
                    Authorization.AppPermissions.Type, Authorization.AppPermissionNames.CanManageTags))).Succeeded);
            var client = _http;
            var login = await client.GetStringAsync("/Account/Login");
            var token = Regex.Match(login, @"name=""__RequestVerificationToken"" type=""hidden"" value=""([^""]+)""").Groups[1].Value;
            var signedIn = await client.PostAsync("/Account/Login", new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["EmailOrUserName"] = email, ["Password"] = "Admin@123456!", ["__RequestVerificationToken"] = token
            }));
            Assert.AreEqual(HttpStatusCode.Found, signedIn.StatusCode);
            var response = await client.GetAsync("/ContentChecks/Results?rule=VIP002&search=Restricted%20editor");
            if (permitted)
            {
                Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
                var cards = await response.Content.ReadAsStringAsync();
                var detailUrl = WebUtility.HtmlDecode(Regex.Match(cards, "href=\"([^\"]*/ContentChecks/Details[^\"]*)\"").Groups[1].Value);
                Assert.IsFalse(string.IsNullOrEmpty(detailUrl));
                var html = await client.GetStringAsync(detailUrl);
                Assert.IsTrue(html.Contains($"/Tags/Edit/{tag.Id}"));
                StringAssert.Contains(html, "Restricted editor");
                Assert.Contains("No knowledge point is linked to this exercise.", html);
                Assert.DoesNotContain("Linked exercise", html);
                Assert.IsFalse(html.Contains($"/Questions/Edit/{question.Id}"));
            }
            else
            {
                Assert.IsTrue(response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Found);
                Assert.IsFalse((await response.Content.ReadAsStringAsync()).Contains("Diagnostic shared tag"));
            }
        }
    }

    [TestMethod]
    public async Task GuidedCardsGroupSharedExercisesAndKeepProgramReviewSeparate()
    {
        await LoginAsAdminAsync();
        using var scope = _server!.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<WeChatExamDbContext>();
        var course = new TotalCategory { Title = "Grouped course" };
        var period = new QuestionCategory { Title = "Grouped period", TotalCategoryId = course.Id, TotalCategory = course };
        var directory = new KnowledgeCategory { Title = "Grouped directory", TotalCategoryId = course.Id, TotalCategory = course, IsFree = true };
        var tag = new Tag { DisplayName = "Grouped shared tag", NormalizedName = "GROUPED SHARED TAG"};
        var lesson = new KnowledgePoint { Id = Guid.NewGuid(), Title = "Grouped lesson", Content = "Public lesson" };
        db.AddRange(course, period, directory, tag, lesson, new VipProduct { Name = "Course VIP", TotalCategory = course, DurationDays = 365 },
            new KnowledgeCategoryKnowledgePoint { KnowledgePointId = lesson.Id, KnowledgeCategoryId = directory.Id });
        await db.SaveChangesAsync();
        for (var i = 0; i < 50; i++)
        {
            var question = new Question { QuestionCategory = period, Id = Guid.NewGuid(), Content = $"Grouped exercise {i}" };
            db.AddRange(question, new QuestionTag { QuestionId = question.Id, TagId = tag.Id },
                new KnowledgePointQuestion { KnowledgePointId = lesson.Id, QuestionId = question.Id });
        }
        await db.SaveChangesAsync();
        var results = await _http.GetStringAsync("/ContentChecks/Results?rule=KP001&search=Grouped%20lesson");
        Assert.AreEqual(1, Regex.Matches(results, "<article ").Count);
        var card = Regex.Match(results, "<article[\\s\\S]*?</article>").Value;
        StringAssert.Contains(card, "Needs attention");
        Assert.IsTrue(card.Contains("text-danger"));
        Assert.IsFalse(card.Contains("<table"));
        var link = WebUtility.HtmlDecode(Regex.Match(card, "href=\"([^\"]*/ContentChecks/Details[^\"]*)\"").Groups[1].Value);
        var detail = await _http.GetStringAsync(link);
        for (var i = 0; i < 50; i++) Assert.IsTrue(detail.Contains($"Grouped exercise {i}"));
        StringAssert.Contains(detail, "Period pricing affects 50 exercises linked to 1 knowledge points.");
        StringAssert.Contains(detail, "rule=KP001");
        var seen = new HashSet<string>();
        var current = detail;
        while (true)
        {
            Assert.IsTrue(seen.Add(Regex.Match(current, "data-exercise-id=\"([^\"]+)\"").Groups[1].Value));
            var next = Regex.Match(current, "href=\"([^\"]+)\" class=\"btn btn-outline-primary\">Next exercise</a>");
            if (!next.Success) break;
            current = await _http.GetStringAsync(WebUtility.HtmlDecode(next.Groups[1].Value));
        }
        Assert.AreEqual(50, seen.Count, "Every exercise must be reachable without duplicate or invented relationships.");

        var team = await _http.GetStringAsync("/ContentChecks/Results?view=engineering&search=Grouped%20lesson");
        StringAssert.Contains(team, "These items need developer review");
        Assert.AreEqual(0, Regex.Matches(team, "<article ").Count);
    }

    [TestMethod]
    public async Task RelationshipCardsKeepExactEdgesAndShowCourseSpecificAccess()
    {
        await LoginAsAdminAsync();
        using var scope = _server!.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<WeChatExamDbContext>();
        var course = new TotalCategory { Title = "Relation course" };
        var other = new TotalCategory { Title = "Other relation course" };
        var period = new QuestionCategory { Title = "Relation period", TotalCategoryId = course.Id, TotalCategory = course };
        var freePeriod = new QuestionCategory { Title = "Free relation period", TotalCategoryId = course.Id, TotalCategory = course, IsFree = true };
        var directory = new KnowledgeCategory { Title = "Relation directory", TotalCategoryId = other.Id, TotalCategory = other, IsFree = true };
        var taxonomy = new Taxonomy { Name = "Relation taxonomy" };
        var tag = new Tag { DisplayName = "Relation paid tag", NormalizedName = "RELATION PAID TAG",  Taxonomy = taxonomy };
        var first = new KnowledgePoint { Id = Guid.NewGuid(), Title = "Relation first lesson", Content = "Public" };
        var second = new KnowledgePoint { Id = Guid.NewGuid(), Title = "Relation second lesson", Content = "Public" };
        var a = new Question { QuestionCategory = period, Id = Guid.NewGuid(), Content = "Relation first exercise " + new string('x', 220) };
        var b = new Question { QuestionCategory = period, Id = Guid.NewGuid(), Content = "Relation second exercise" };
        var free = new Question { QuestionCategory = freePeriod, Id = Guid.NewGuid(), Content = "Relation free exercise" };
        var product = new VipProduct { Name = "Relation VIP", TotalCategory = course, DurationDays = 365, IsEnabled = false };
        db.AddRange(course, other, period, freePeriod, directory, tag, first, second, a, b, free, product,
            new QuestionTag { QuestionId = a.Id, TagId = tag.Id, Tag = tag }, new QuestionTag { QuestionId = b.Id, TagId = tag.Id, Tag = tag },
            new KnowledgePointQuestion { KnowledgePointId = first.Id, QuestionId = a.Id },
            new KnowledgePointQuestion { KnowledgePointId = second.Id, QuestionId = b.Id },
            new KnowledgeCategoryKnowledgePoint { KnowledgePointId = first.Id, KnowledgeCategoryId = directory.Id },
            new KnowledgeCategoryKnowledgePoint { KnowledgePointId = second.Id, KnowledgeCategoryId = directory.Id });
        await db.SaveChangesAsync();
        var results = await _http.GetStringAsync("/ContentChecks/Results?rule=KP001&search=Relation");
        Assert.AreEqual(1, Regex.Matches(results, "<article ").Count);
        Assert.Contains("Free lesson has a paid exercise", results);
        var detailUrl = WebUtility.HtmlDecode(Regex.Match(results, "href=\"([^\"]*/ContentChecks/Details[^\"]*)\"").Groups[1].Value);
        foreach (var (question, linked, unrelated) in new[] { (a, first, second), (b, second, first) })
        {
            var detail = await _http.GetStringAsync(detailUrl + "&exerciseId=" + question.Id);
            var relation = Regex.Match(detail, "class=\"check-relationship\"[\\s\\S]*?</section>").Value;
            Assert.Contains($"data-exercise-id=\"{question.Id}\"", relation);
            Assert.Contains($"/KnowledgePoints/Edit/{linked.Id}", relation);
            Assert.DoesNotContain($"/KnowledgePoints/Edit/{unrelated.Id}", relation);
            Assert.Contains($"/Questions/Edit/{question.Id}", relation);
            Assert.Contains($"/TotalCategories/Edit/{course.Id}", relation);
            Assert.Contains($"/Tags/Edit/{tag.Id}", detail);
            Assert.Contains($"/Taxonomies/Edit/{taxonomy.Id}", detail);
            Assert.Contains($"/VipProducts/Edit/{product.Id}", detail);
            Assert.Contains($"/QuestionCategories/Edit/{period.Id}", detail);
            Assert.Contains($"/KnowledgeCategories/Edit/{directory.Id}", detail);
            Assert.Contains("Sales disabled", detail);
            Assert.DoesNotContain("Knowledge text: public", detail);
            Assert.Contains("data-allowed=\"false\"", detail);
            Assert.Contains("data-allowed=\"true\"", detail);
            if (question == a) Assert.Contains("This account needs the exercise's own course VIP.", WebUtility.HtmlDecode(detail));
            Assert.Contains("checkReturnUrl=", relation);
            if (question == a) Assert.Contains("Read full exercise", relation);
        }
        // Sale availability is separate from an already purchased, active membership.
        var report = await scope.ServiceProvider.GetRequiredService<ContentCheckService>().ScanAsync([]);
        Assert.IsTrue(report.Exercises[a.Id].Access.Single(x => x.Scenario == "Subject VIP: Relation course").Allowed);
        Assert.IsFalse(report.Exercises[a.Id].Access.Single(x => x.Scenario == "Subject VIP: Other relation course").Allowed);
        Assert.AreEqual(Models.ContentChecksViewModels.ContentPricing.Public, report.Exercises[free.Id].Question.Pricing);
        Assert.IsTrue(report.Exercises[free.Id].Access.First().Allowed);
    }

    [TestMethod]
    [DataRow("KnowledgePoints")]
    [DataRow("Questions")]
    [DataRow("Tags")]
    [DataRow("Taxonomies")]
    [DataRow("KnowledgeCategories")]
    [DataRow("QuestionCategories")]
    [DataRow("TotalCategories")]
    [DataRow("VipProducts")]
    [DataRow("Papers")]
    public async Task EditorsReturnToCheckupAfterValidationAndSaveWithoutExternalRedirects(string controller)
    {
        await LoginAsAdminAsync();
        var periodId = await QuestionPeriodAssignmentTests.AddPeriod(_server!.Services);
        using var scope = _server!.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<WeChatExamDbContext>();
        var category = new Category { Id = Guid.NewGuid(), Title = "Origin course", ParentId = null };
        var point = new KnowledgePoint { Id = Guid.NewGuid(), Title = "Origin lesson", Content = "Public" };
        var question = new Question { QuestionCategory = QuestionPeriodAssignmentTests.TestPeriod(), Id = Guid.NewGuid(), Content = "Origin exercise" };
        var tag = new Tag { DisplayName = "Origin tag", NormalizedName = "ORIGIN TAG"};
        var taxonomy = new Taxonomy { Name = "Origin taxonomy" };
        var product = new VipProduct { Name = "Origin VIP", TotalCategory = new TotalCategory { Id = category.Id, Title = category.Title }, DurationDays = 365 };
        var paper = new Paper { Id = Guid.NewGuid(), Title = "Origin paper", TimeLimit = 180 };
        var directory = new KnowledgeCategory { Title = "Origin directory", TotalCategoryId = category.Id };
        db.AddRange(category, directory, point, question, tag, taxonomy, product, paper);
        await db.SaveChangesAsync();
        var id = controller switch
        {
            "KnowledgePoints" => point.Id.ToString(), "Questions" => question.Id.ToString(), "Tags" => tag.Id.ToString(),
            "Taxonomies" => taxonomy.Id.ToString(), "KnowledgeCategories" => directory.Id.ToString(), "QuestionCategories" => question.QuestionCategoryId.ToString(), "TotalCategories" => category.Id.ToString(),
            "VipProducts" => product.Id.ToString(), _ => paper.Id.ToString()
        };
        const string origin = "/ContentChecks/Results?view=information&search=Origin&page=2";
        var path = $"/{controller}/Edit/{id}";
        var edit = await _http.GetStringAsync(path + "?checkReturnUrl=" + Uri.EscapeDataString(origin));
        Assert.Contains("Save and return to content checks", edit);
        Assert.Contains(WebUtility.HtmlEncode(origin), edit);
        var token = Regex.Match(edit, @"name=""__RequestVerificationToken"" type=""hidden"" value=""([^""]+)""").Groups[1].Value;
        var values = new Dictionary<string, string>
        {
            ["Id"] = id, ["checkReturnUrl"] = origin, ["__RequestVerificationToken"] = token,
            ["Title"] = "", ["Content"] = "", ["DisplayName"] = "", ["Name"] = ""
        };
        var invalid = await _http.PostAsync(path, new FormUrlEncodedContent(values));
        Assert.AreEqual(HttpStatusCode.OK, invalid.StatusCode);
        var invalidHtml = await invalid.Content.ReadAsStringAsync();
        Assert.Contains("Save and return to content checks", invalidHtml);
        Assert.Contains(WebUtility.HtmlEncode(origin), invalidHtml);
        values["Title"] = "Origin updated";
        values["Content"] = "Origin updated";
        values["DisplayName"] = "Origin updated";
        values["Name"] = "Origin updated";
        values["CategoryId"] = category.Id.ToString();
        values["TotalCategoryId"] = category.Id.ToString();
        values["QuestionCategoryId"] = periodId.ToString();
        values["QuestionType"] = "0";
        values["GradingStrategy"] = "0";
        values["Options[0]"] = "Correct";
        values["Options[1]"] = "Wrong";
        values["StandardAnswer"] = "Correct";
        values["PriceInFen"] = "100";
        values["DurationDays"] = "365";
        values["TimeLimit"] = "180";
        var saved = await _http.PostAsync(path, new FormUrlEncodedContent(values));
        Assert.AreEqual(HttpStatusCode.Found, saved.StatusCode);
        Assert.AreEqual(origin, saved.Headers.Location!.OriginalString);
        Assert.AreEqual(HttpStatusCode.OK, (await _http.GetAsync(saved.Headers.Location)).StatusCode);
        // Neither a GET nor a forged successful POST can turn the origin into an open redirect.
        foreach (var external in new[] { "https://example.com/", "//example.com/", "/\\example.com/" })
        {
            var unsafeEdit = await _http.GetStringAsync(path + "?checkReturnUrl=" + Uri.EscapeDataString(external));
            Assert.DoesNotContain("name=\"checkReturnUrl\"", unsafeEdit);
            values["checkReturnUrl"] = external;
            var response = await _http.PostAsync(path, new FormUrlEncodedContent(values));
            Assert.AreEqual(HttpStatusCode.Found, response.StatusCode);
            Assert.IsTrue(response.Headers.Location!.OriginalString.StartsWith('/') && !response.Headers.Location.OriginalString.StartsWith("//"));
        }
    }


    private async Task<(KnowledgeCategory Directory, QuestionCategory Free, QuestionCategory Paid, KnowledgePoint Lesson, Question Exercise)> ExercisePlacement(bool freeDirectory = true, bool freeExercise = true)
    {
        using var scope = _server!.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<WeChatExamDbContext>();
        var directory = new KnowledgeCategory { Id = Guid.NewGuid(), Title = "Public overview", TotalCategoryId = _courseId, IsFree = freeDirectory };
        var free = new QuestionCategory { Id = Guid.NewGuid(), Title = "Free period", TotalCategoryId = _courseId, IsFree = true };
        var paid = new QuestionCategory { Id = Guid.NewGuid(), Title = "Paid period", TotalCategoryId = _courseId, IsFree = false };
        var lesson = new KnowledgePoint { Id = Guid.NewGuid(), Title = "Exercise lesson", Content = "Keep lesson content" };
        var question = new Question { Id = Guid.NewGuid(), Content = "Keep exercise content", QuestionCategory = freeExercise ? free : paid,
            QuestionType = QuestionType.ShortAnswer, StandardAnswer = "Original answer" };
        db.AddRange(directory, free, paid, lesson, question);
        db.KnowledgeCategoryKnowledgePoints.Add(new KnowledgeCategoryKnowledgePoint { KnowledgeCategoryId = directory.Id, KnowledgePointId = lesson.Id });
        db.KnowledgePointQuestions.Add(new KnowledgePointQuestion { KnowledgePointId = lesson.Id, QuestionId = question.Id });
        await db.SaveChangesAsync();
        return (directory, free, paid, lesson, question);
    }

    private async Task<HttpResponseMessage> SubmitEdit(string path, Dictionary<string, string> values, string? tokenPath = null)
    {
        values["__RequestVerificationToken"] = await GetAntiCsrfToken(tokenPath ?? path);
        return await _http.PostAsync(path, new FormUrlEncodedContent(values));
    }

    [TestMethod]
    public async Task FreeKnowledgeRejectsPaidAssociationsAndCanBeCorrectedWithoutLosingInput()
    {
        await LoginAsAdminAsync();
        var data = await ExercisePlacement(false, false);
        using var scope = _server!.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<WeChatExamDbContext>();
        // This test covers pricing, with a supported exercise type.
        (await db.Questions.FindAsync(data.Exercise.Id))!.QuestionType = QuestionType.Choice;
        await db.SaveChangesAsync();
        var freeDirectory = new KnowledgeCategory { Id = Guid.NewGuid(), Title = "Free destination", TotalCategoryId = _courseId, IsFree = true };
        db.Add(freeDirectory);
        await db.SaveChangesAsync();
        var form = new Dictionary<string, string> { ["Title"] = "Keep my draft", ["Content"] = "Keep my text",
            ["SelectedKnowledgeCategoryIds[0]"] = freeDirectory.Id.ToString(), ["SelectedQuestionIds[0]"] = data.Exercise.Id.ToString() };
        var response = await SubmitEdit("/KnowledgePoints/Create", form);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var html = WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync());
        Assert.Contains("Free destination", html);
        Assert.Contains("from paid question category", html);
        Assert.Contains("Keep my draft", html);
        Assert.IsFalse(await db.KnowledgePoints.AnyAsync(k => k.Title == "Keep my draft"));
        form["Id"] = data.Lesson.Id.ToString();
        form["checkReturnUrl"] = "/ContentChecks?view=information";
        response = await SubmitEdit($"/KnowledgePoints/Edit/{data.Lesson.Id}", form);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("Save and return to content checks", await response.Content.ReadAsStringAsync());
        db.ChangeTracker.Clear();
        Assert.AreEqual("Exercise lesson", (await db.KnowledgePoints.FindAsync(data.Lesson.Id))!.Title);
        Assert.AreEqual(data.Directory.Id, (await db.KnowledgeCategoryKnowledgePoints.SingleAsync(k => k.KnowledgePointId == data.Lesson.Id)).KnowledgeCategoryId);
        // Removing the conflicting exercise explicitly is allowed; pricing is never changed for the teacher.
        form.Remove("SelectedQuestionIds[0]");
        response = await SubmitEdit($"/KnowledgePoints/Edit/{data.Lesson.Id}", form);
        Assert.AreEqual(HttpStatusCode.Found, response.StatusCode);
        Assert.AreEqual(form["checkReturnUrl"], response.Headers.Location!.OriginalString);
        db.ChangeTracker.Clear();
        Assert.IsFalse(await db.KnowledgePointQuestions.AnyAsync(k => k.KnowledgePointId == data.Lesson.Id));
        Assert.IsFalse((await db.QuestionCategories.FindAsync(data.Paid.Id))!.IsFree);
        // A free exercise in a free placement still saves normally.
        var question = await db.Questions.FindAsync(data.Exercise.Id);
        question!.QuestionCategoryId = data.Free.Id;
        await db.SaveChangesAsync();
        form.Remove("Id");
        form["SelectedQuestionIds[0]"] = question.Id.ToString();
        Assert.AreEqual(HttpStatusCode.Found, (await SubmitEdit("/KnowledgePoints/Create", form)).StatusCode);
    }

    [TestMethod]
    public async Task MakingKnowledgeFreeChecksDirectExercisesWithoutInheritingParentPrices()
    {
        await LoginAsAdminAsync();
        var data = await ExercisePlacement(false, false);
        using var scope = _server!.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<WeChatExamDbContext>();
        var parent = new KnowledgeCategory { Id = Guid.NewGuid(), Title = "Navigation only", TotalCategoryId = _courseId, IsFree = false };
        db.Add(parent);
        (await db.KnowledgeCategories.FindAsync(data.Directory.Id))!.ParentKnowledgeCategoryId = parent.Id;
        await db.SaveChangesAsync();
        foreach (var (id, expected) in new[] { (parent.Id, HttpStatusCode.Found), (data.Directory.Id, HttpStatusCode.OK) })
        {
            var response = await SubmitEdit($"/KnowledgeCategories/Edit/{id}", new Dictionary<string, string>
            { ["Id"] = id.ToString(), ["Title"] = "Reviewed title", ["IsFree"] = "true" });
            Assert.AreEqual(expected, response.StatusCode);
            if (expected == HttpStatusCode.OK) Assert.Contains("from paid question category", await response.Content.ReadAsStringAsync());
        }
        db.ChangeTracker.Clear();
        Assert.IsTrue((await db.KnowledgeCategories.FindAsync(parent.Id))!.IsFree);
        Assert.IsFalse((await db.KnowledgeCategories.FindAsync(data.Directory.Id))!.IsFree);
        Assert.AreEqual(parent.Id, (await db.KnowledgeCategories.FindAsync(data.Directory.Id))!.ParentKnowledgeCategoryId);
    }

    [TestMethod]
    public async Task MakingAPeriodPaidCannotBreakAFreeKnowledgeExercise()
    {
        await LoginAsAdminAsync();
        var data = await ExercisePlacement();
        var form = new Dictionary<string, string> { ["Id"] = data.Free.Id.ToString(), ["Title"] = "Do not partially save",
            ["TotalCategoryId"] = _courseId.ToString(), ["IsFree"] = "false" };
        var response = await SubmitEdit($"/QuestionCategories/Edit/{data.Free.Id}", form);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("from paid question category", await response.Content.ReadAsStringAsync());
        using var scope = _server!.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<WeChatExamDbContext>();
        Assert.IsTrue((await db.QuestionCategories.FindAsync(data.Free.Id))!.IsFree);
        Assert.AreEqual("Free period", (await db.QuestionCategories.FindAsync(data.Free.Id))!.Title);
        (await db.KnowledgeCategories.FindAsync(data.Directory.Id))!.IsFree = false;
        await db.SaveChangesAsync();
        Assert.AreEqual(HttpStatusCode.Found, (await SubmitEdit($"/QuestionCategories/Edit/{data.Free.Id}", form)).StatusCode);
    }

    [TestMethod]
    [DataRow("Period")]
    [DataRow("Edit")]
    public async Task QuestionEditorsRejectPaidMovesButAllowFreeMoves(string action)
    {
        await LoginAsAdminAsync();
        var data = await ExercisePlacement();
        var form = new Dictionary<string, string> { ["Id"] = data.Exercise.Id.ToString(), ["Content"] = "Do not partially update",
            ["QuestionCategoryId"] = data.Paid.Id.ToString(), ["QuestionType"] = "ShortAnswer", ["GradingStrategy"] = "ExactMatch",
            ["StandardAnswer"] = "Original answer" };
        var path = $"/Questions/{action}/{data.Exercise.Id}";
        var response = await SubmitEdit(path, form);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("from paid question category", await response.Content.ReadAsStringAsync());
        using var scope = _server!.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<WeChatExamDbContext>();
        Assert.AreEqual(data.Free.Id, (await db.Questions.FindAsync(data.Exercise.Id))!.QuestionCategoryId);
        Assert.AreEqual(data.Exercise.Content, (await db.Questions.FindAsync(data.Exercise.Id))!.Content);
        form["QuestionCategoryId"] = data.Free.Id.ToString();
        Assert.AreEqual(HttpStatusCode.Found, (await SubmitEdit(path, form)).StatusCode);
    }

    [TestMethod]
    public async Task AiAdoptionRejectsTheWholeConflictingBatchAndPreservesItsPreview()
    {
        await LoginAsAdminAsync();
        var data = await ExercisePlacement();
        using var scope = _server!.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<WeChatExamDbContext>();
        var unlinked = new Question { Id = Guid.NewGuid(), Content = "Unlinked", QuestionCategoryId = data.Free.Id };
        db.Add(unlinked);
        await db.SaveChangesAsync();
        var tasks = scope.ServiceProvider.GetRequiredService<AiTaskService>();
        var task = tasks.CreateTask(new[] { data.Exercise.Id, unlinked.Id }.Select(id => new AiTaskItem
        { QuestionId = id, Status = AiTaskStatus.Completed, NewEntityId = data.Paid.Id }), AiTaskType.AutoCategorize);
        _http.DefaultRequestHeaders.Add("RequestVerificationToken", await GetAntiCsrfToken($"/AiTasks/Preview?taskId={task.Id}"));
        foreach (var action in new[] { "Adopt", "AdoptAll", "Edit" })
        {
            using var content = action == "Edit" ? new StringContent(System.Text.Json.JsonSerializer.Serialize(data.Paid.Id),
                System.Text.Encoding.UTF8, "application/json") : null;
            var response = await _http.PostAsync($"/AiTasks/{action}?taskId={task.Id}&questionId={data.Exercise.Id}", content);
            Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.Contains("from paid question category", await response.Content.ReadAsStringAsync());
            db.ChangeTracker.Clear();
            Assert.AreEqual(data.Free.Id, (await db.Questions.FindAsync(data.Exercise.Id))!.QuestionCategoryId);
            Assert.AreEqual(data.Free.Id, (await db.Questions.FindAsync(unlinked.Id))!.QuestionCategoryId);
            Assert.AreEqual(2, task.Items.Count);
            Assert.IsFalse(task.IsCanceled);
        }
        task.Items[data.Exercise.Id].NewEntityId = data.Free.Id;
        Assert.AreEqual(HttpStatusCode.OK, (await _http.PostAsync($"/AiTasks/AdoptAll?taskId={task.Id}", null)).StatusCode);
        db.ChangeTracker.Clear();
        Assert.AreEqual(data.Paid.Id, (await db.Questions.FindAsync(unlinked.Id))!.QuestionCategoryId);
        Assert.IsEmpty(task.Items);
    }


    [TestMethod]
    public async Task ExistingConflictRequiresExplicitKnowledgeRepairAndDisplaysLocalizedReason()
    {
        await LoginAsAdminAsync();
        var data = await ExercisePlacement(true, false);
        Assert.AreEqual(HttpStatusCode.Found, (await _http.PostAsync("/Culture/Set", new FormUrlEncodedContent(new Dictionary<string, string> { ["culture"] = "zh-CN", ["returnUrl"] = "/KnowledgePoints" }))).StatusCode);
        var form = new Dictionary<string, string> { ["Id"] = data.Lesson.Id.ToString(), ["Title"] = "Keep this draft",
            ["Content"] = "Preserve text", ["SelectedKnowledgeCategoryIds[0]"] = data.Directory.Id.ToString(),
            ["SelectedQuestionIds[0]"] = data.Exercise.Id.ToString() };
        var response = await SubmitEdit($"/KnowledgePoints/Edit/{data.Lesson.Id}", form);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var html = WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync());
        var key = "Free knowledge category {0} cannot use exercise {1} from paid question category {2}. Choose a free exercise or review the knowledge access settings.";
        var resources = new System.Resources.ResourceManager("Aiursoft.WeChatExam.Resources.Services.KnowledgeExerciseValidation", typeof(Startup).Assembly);
        var translated = resources.GetResourceSet(System.Globalization.CultureInfo.GetCultureInfo("zh-CN"), true, false)!.GetString(key)!;
        Assert.AreNotEqual(key, translated);
        Assert.Contains(string.Format(translated, data.Directory.Title, data.Exercise.Content, data.Paid.Title), html);
        Assert.Contains("Keep this draft", html);
        using var scope = _server!.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<WeChatExamDbContext>();
        Assert.AreEqual(data.Lesson.Title, (await db.KnowledgePoints.FindAsync(data.Lesson.Id))!.Title);
        Assert.IsTrue(await db.KnowledgePointQuestions.AnyAsync(k => k.KnowledgePointId == data.Lesson.Id));
        // Repairing the period to free keeps the exercise and permits the original knowledge save.
        var moved = await SubmitEdit($"/Questions/Period/{data.Exercise.Id}", new Dictionary<string, string>
        { ["Id"] = data.Exercise.Id.ToString(), ["QuestionCategoryId"] = data.Free.Id.ToString() });
        Assert.AreEqual(HttpStatusCode.Found, moved.StatusCode);
        Assert.AreEqual(HttpStatusCode.Found, (await SubmitEdit($"/KnowledgePoints/Edit/{data.Lesson.Id}", form)).StatusCode);
    }

    [TestMethod]
    public async Task RelationalKnowledgeValidationProtectsPricingAndCategoryMoves()
    {
        await using var db = new Sqlite.SqliteContext(new DbContextOptionsBuilder<Sqlite.SqliteContext>()
            .UseSqlite("Data Source=:memory:").Options);
        await db.Database.OpenConnectionAsync();
        await db.Database.EnsureCreatedAsync();
        var course = new TotalCategory { Title = "Course" };
        var directory = new KnowledgeCategory { Title = "Free directory", TotalCategoryId = course.Id, IsFree = true };
        var free = new QuestionCategory { Title = "Free", TotalCategoryId = course.Id, IsFree = true };
        var paid = new QuestionCategory { Title = "Paid", TotalCategoryId = course.Id };
        var lesson = new KnowledgePoint { Id = Guid.NewGuid(), Title = "Lesson", Content = "Body" };
        var question = new Question { Id = Guid.NewGuid(), Content = "Exercise", QuestionCategoryId = free.Id };
        db.AddRange(course, directory, free, paid, lesson, question,
            new KnowledgeCategoryKnowledgePoint { KnowledgeCategoryId = directory.Id, KnowledgePointId = lesson.Id },
            new KnowledgePointQuestion { QuestionId = question.Id, KnowledgePointId = lesson.Id });
        await db.SaveChangesAsync();
        using var scope = _server!.Services.CreateScope();
        var validator = new KnowledgeExerciseValidation(db,
            scope.ServiceProvider.GetRequiredService<Microsoft.Extensions.Localization.IStringLocalizer<KnowledgeExerciseValidation>>());
        Assert.IsNull(await validator.ValidateAssociationsAsync([directory.Id], [question.Id]));
        Assert.IsNull(await validator.ValidateFreeKnowledgeCategoryAsync(directory.Id));
        Assert.IsNotNull(await validator.ValidatePaidQuestionCategoryAsync(free.Id));
        Assert.IsNotNull(await validator.ValidateQuestionPeriodsAsync(new Dictionary<Guid, Guid> { [question.Id] = paid.Id }));
        Assert.IsNull(await validator.ValidateQuestionPeriodsAsync(new Dictionary<Guid, Guid> { [question.Id] = free.Id }));
        Assert.IsNotNull(await validator.ValidateExtractionAsync(directory.Id, paid.Id));
        question.QuestionCategoryId = paid.Id;
        await db.SaveChangesAsync();
        Assert.IsNotNull(await validator.ValidateAssociationsAsync([directory.Id], [question.Id]));
        Assert.IsNotNull(await validator.ValidateFreeKnowledgeCategoryAsync(directory.Id));
        directory.IsFree = false;
        await db.SaveChangesAsync();
        Assert.IsNull(await validator.ValidateAssociationsAsync([directory.Id], [question.Id]));
        Assert.IsNull(await validator.ValidatePaidQuestionCategoryAsync(paid.Id));
        Assert.IsNull(await validator.ValidateExtractionAsync(directory.Id, paid.Id));
    }
}
