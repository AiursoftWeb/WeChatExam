using System.Net;
using Aiursoft.WeChatExam.Entities;
using Aiursoft.WeChatExam.Models.MiniProgramApi;
using Aiursoft.WeChatExam.Models.RealPapersViewModels;
using Aiursoft.WeChatExam.Services;
using Microsoft.EntityFrameworkCore;

namespace Aiursoft.WeChatExam.Tests.IntegrationTests;

[TestClass]
public class RealPaperEditorApiTests : TestBase
{
    private async Task<Guid> SeedInstitutionAndCategoryAsync()
    {
        using var scope = Server!.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<WeChatExamDbContext>();
        var period = QuestionPeriodAssignmentTests.TestPeriod();
        var institution = new Institution { Title = "Editor Test University" };
        db.AddRange(period, institution);
        await db.SaveChangesAsync();
        return institution.Id;
    }

    [TestMethod]
    public async Task WorkbenchPageRendersForAdmin()
    {
        await LoginAsAdmin();
        var response = await Http.GetAsync("/RealPapers/Workbench");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var html = await response.Content.ReadAsStringAsync();
        Assert.Contains("workbenchRoot", html);
        Assert.Contains("/api/admin/real-paper-editor/workbench", html);
    }

    [TestMethod]
    public async Task EditorPageRendersForAdmin()
    {
        await LoginAsAdmin();
        var institutionId = await SeedInstitutionAndCategoryAsync();
        var createResp = await Http.PostAsJsonAsync("/api/admin/real-paper-editor", new CreateRealPaperDraftRequest
        {
            InstitutionId = institutionId,
            Title = "Editor Page Test Paper",
            TimeLimit = 180
        });
        var created = await createResp.Content.ReadFromJsonAsync<RealPaperEditorDto>();
        Assert.IsNotNull(created);

        var response = await Http.GetAsync($"/RealPapers/Editor/{created.Id}");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var html = await response.Content.ReadAsStringAsync();
        Assert.Contains("paperEditorRoot", html);
        Assert.Contains("publishPreviewModal", html);
    }

    [TestMethod]
    public async Task ImportDraft_ParsesChineseExamSectionsAndOptions()
    {
        await LoginAsAdmin();
        var institutionId = await SeedInstitutionAndCategoryAsync();

        var samplePaper = """
            2027年苏州大学音乐学专业考研真题
            一、填空题（每题3分，共6分）
            1. （ ）是周朝职官的名称，即大乐正。
            2. 我国第一个发现“仲吕不能还生黄钟”的律学家是（ ）。
            二、选择题（每题3分，共3分）
            3. 《弥赛亚》的作曲家是（ ）
            A. 巴赫 B. 亨德尔 C. 斯拉索夫 D. 海顿
            三、名词解释（每题10分，共10分）
            4. 《酒狂》
            四、论述题（每题20分，共20分）
            5. 简述贝多芬交响曲的艺术成就。
            """;

        using var form = new MultipartFormDataContent();
        form.Add(new StringContent(institutionId.ToString()), "institutionId");
        form.Add(new StringContent("180"), "timeLimit");
        form.Add(new StringContent(samplePaper), "rawText");

        var resp = await Http.PostAsync("/api/admin/real-paper-editor/import-draft", form);
        Assert.AreEqual(HttpStatusCode.Created, resp.StatusCode);
        var imported = await resp.Content.ReadFromJsonAsync<RealPaperEditorDto>();
        Assert.IsNotNull(imported);
        Assert.AreEqual("2027年苏州大学音乐学专业考研真题", imported.Title);
        Assert.AreEqual(5, imported.Questions.Count);
        Assert.AreEqual(39, imported.TotalScore);
        Assert.AreEqual(QuestionType.Blank, imported.Questions[0].QuestionType);
        Assert.AreEqual(QuestionType.Choice, imported.Questions[2].QuestionType);
        CollectionAssert.AreEqual(new[] { "巴赫", "亨德尔", "斯拉索夫", "海顿" }, imported.Questions[2].Options);
        Assert.AreEqual(QuestionType.NounExplanation, imported.Questions[3].QuestionType);
        Assert.AreEqual(QuestionType.Essay, imported.Questions[4].QuestionType);
    }

    [TestMethod]
    public async Task ImportDraft_ParsesWordAutoNumberedSectionsAndNoDotOptions()
    {
        await LoginAsAdmin();
        var institutionId = await SeedInstitutionAndCategoryAsync();

        var wordLikePaper = """
            2027年苏州大学音乐学专业考研真题
            填空题（共2小题，每小题3分，共6分）
            是周朝职官的名称，即大乐正，为乐官之长。
            我国第一个发现“仲吕不能还生黄钟”的律学家是 。
            选择题（共2小题，每小题3分，共6分）
            宋代说唱音乐当中采用一个曲调反复演唱的是（ ）
            A诸宫调     B鼓子词     C陶真     D唱赚
            我国现存最古老的手弹琵琶套曲是（ ）
            A《海清拿天鹅》  B《十面埋伏》  C《春江花月夜》  D《夕阳箫鼓》
            名词解释(共1小题，每小题10分，共计10分)
            1.《酒狂》
            """;

        using var form = new MultipartFormDataContent();
        form.Add(new StringContent(institutionId.ToString()), "institutionId");
        form.Add(new StringContent("180"), "timeLimit");
        form.Add(new StringContent(wordLikePaper), "rawText");

        var resp = await Http.PostAsync("/api/admin/real-paper-editor/import-draft", form);
        Assert.AreEqual(HttpStatusCode.Created, resp.StatusCode);
        var imported = await resp.Content.ReadFromJsonAsync<RealPaperEditorDto>();
        Assert.IsNotNull(imported);
        Assert.AreEqual(5, imported.Questions.Count);
        Assert.AreEqual(22, imported.TotalScore);
        Assert.AreEqual(QuestionType.Blank, imported.Questions[0].QuestionType);
        Assert.AreEqual(QuestionType.Blank, imported.Questions[1].QuestionType);
        Assert.AreEqual(QuestionType.Choice, imported.Questions[2].QuestionType);
        CollectionAssert.AreEqual(new[] { "诸宫调", "鼓子词", "陶真", "唱赚" }, imported.Questions[2].Options);
        CollectionAssert.AreEqual(new[] { "《海清拿天鹅》", "《十面埋伏》", "《春江花月夜》", "《夕阳箫鼓》" }, imported.Questions[3].Options);
        Assert.AreEqual(QuestionType.NounExplanation, imported.Questions[4].QuestionType);
    }

    [TestMethod]
    public void AiCopilotParser_HandlesFencedJsonAndChoiceNormalization()
    {
        var fenced = """
            ```json
            {"standardAnswer": "B. 亨德尔", "explanation": "亨德尔1741年作品。"}
            ```
            """;
        var parsed = RealPaperAiCopilotService.ParseAiResponse(
            fenced,
            QuestionType.Choice,
            ["巴赫", "亨德尔", "海顿", "莫扎特"]);
        Assert.AreEqual("亨德尔", parsed.StandardAnswer);
        Assert.AreEqual("亨德尔1741年作品。", parsed.Explanation);
    }

    [TestMethod]
    public async Task AnonymousRequestsAreRejected()
    {
        var response = await Http.GetAsync("/api/admin/real-paper-editor/workbench");
        Assert.IsTrue(
            response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Redirect or HttpStatusCode.Forbidden,
            $"Expected auth rejection, got {response.StatusCode}");
    }

    [TestMethod]
    public async Task FullAuthoringLifecycle_CreateSavePublishHotEditCloneUnpublish()
    {
        await LoginAsAdmin();
        var institutionId = await SeedInstitutionAndCategoryAsync();

        // 1. Create draft
        var createResp = await Http.PostAsJsonAsync("/api/admin/real-paper-editor", new CreateRealPaperDraftRequest
        {
            InstitutionId = institutionId,
            Title = "2027 Test Real Paper",
            TimeLimit = 180
        });
        Assert.AreEqual(HttpStatusCode.Created, createResp.StatusCode);
        var created = await createResp.Content.ReadFromJsonAsync<RealPaperEditorDto>();
        Assert.IsNotNull(created);
        Assert.AreEqual(PaperStatus.Draft, created.Status);
        Assert.IsFalse(created.HasPublishedVersion);
        Assert.AreEqual(0, created.Questions.Count);

        // 2. Save draft with Choice + Essay questions (no technical fields required)
        var saveResp = await Http.PutAsJsonAsync($"/api/admin/real-paper-editor/{created.Id}/draft", new SaveRealPaperDraftRequest
        {
            Title = "2027 Test Real Paper",
            TimeLimit = 180,
            Questions =
            [
                new SaveEditorQuestionItem
                {
                    QuestionType = QuestionType.Choice,
                    Score = 3,
                    Content = "Who composed Messiah?",
                    Options = ["Bach", "Handel", "Haydn", "Mozart"],
                    StandardAnswer = "Handel",
                    Explanation = "Handel composed Messiah in 1741."
                },
                new SaveEditorQuestionItem
                {
                    QuestionType = QuestionType.Essay,
                    Score = 20,
                    Content = "Discuss Western Baroque music.",
                    StandardAnswer = "Key points: 1. Basso continuo; 2. Opera & Oratorio.",
                    Explanation = "Key points: 1. Basso continuo; 2. Opera & Oratorio."
                }
            ]
        });
        Assert.AreEqual(HttpStatusCode.OK, saveResp.StatusCode);
        var saved = await saveResp.Content.ReadFromJsonAsync<RealPaperEditorDto>();
        Assert.IsNotNull(saved);
        Assert.AreEqual(23, saved.TotalScore);
        Assert.AreEqual(2, saved.Questions.Count);
        Assert.AreEqual(0, saved.Issues.Count);
        CollectionAssert.AreEqual(new[] { "Bach", "Handel", "Haydn", "Mozart" }, saved.Questions[0].Options);

        // Verify GradingStrategy auto-mapping in DB
        using (var scope = Server!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<WeChatExamDbContext>();
            var q0 = await db.Questions.SingleAsync(q => q.Id == saved.Questions[0].Id);
            var q1 = await db.Questions.SingleAsync(q => q.Id == saved.Questions[1].Id);
            Assert.AreEqual(GradingStrategy.ExactMatch, q0.GradingStrategy);
            Assert.AreEqual(GradingStrategy.AiEval, q1.GradingStrategy);
        }

        // 3. Publish -> immediately visible on public MiniProgram API
        var pubResp = await Http.PostAsync($"/api/admin/real-paper-editor/{created.Id}/publish", null);
        Assert.AreEqual(HttpStatusCode.OK, pubResp.StatusCode);
        var published = await pubResp.Content.ReadFromJsonAsync<PublishRealPaperResultDto>();
        Assert.IsNotNull(published);
        Assert.AreEqual(1, published.Version);
        Assert.AreEqual(2, published.QuestionCount);
        Assert.AreEqual(23, published.TotalScore);

        var publicList = await Http.GetFromJsonAsync<List<RealPaperSummaryDto>>($"/api/RealPapers?institutionId={institutionId}");
        Assert.IsNotNull(publicList);
        Assert.AreEqual(1, publicList.Count);
        Assert.AreEqual(created.Id, publicList[0].Id);
        Assert.AreEqual(1, publicList[0].LatestVersion);

        // 4. Hot-edit typo on published paper & re-publish -> bumps to v2, v1 stays intact
        var hotEditResp = await Http.PutAsJsonAsync($"/api/admin/real-paper-editor/{created.Id}/draft", new SaveRealPaperDraftRequest
        {
            Title = "2027 Test Real Paper (Fixed)",
            TimeLimit = 180,
            Questions =
            [
                new SaveEditorQuestionItem
                {
                    Id = saved.Questions[0].Id,
                    QuestionType = QuestionType.Choice,
                    Score = 3,
                    Content = "Who composed Messiah (1741)?",
                    Options = ["Bach", "Handel", "Haydn", "Mozart"],
                    StandardAnswer = "Handel",
                    Explanation = "Handel composed Messiah in 1741."
                },
                new SaveEditorQuestionItem
                {
                    Id = saved.Questions[1].Id,
                    QuestionType = QuestionType.Essay,
                    Score = 20,
                    Content = "Discuss Western Baroque music.",
                    StandardAnswer = "Key points: 1. Basso continuo; 2. Opera & Oratorio.",
                    Explanation = "Key points: 1. Basso continuo; 2. Opera & Oratorio."
                }
            ]
        });
        Assert.AreEqual(HttpStatusCode.OK, hotEditResp.StatusCode);
        var pub2Resp = await Http.PostAsync($"/api/admin/real-paper-editor/{created.Id}/publish", null);
        Assert.AreEqual(HttpStatusCode.OK, pub2Resp.StatusCode);
        var published2 = await pub2Resp.Content.ReadFromJsonAsync<PublishRealPaperResultDto>();
        Assert.IsNotNull(published2);
        Assert.AreEqual(2, published2.Version);

        // 5. Workbench returns institution + paper summary
        var workbench = await Http.GetFromJsonAsync<RealPaperWorkbenchResponse>($"/api/admin/real-paper-editor/workbench?institutionId={institutionId}");
        Assert.IsNotNull(workbench);
        Assert.IsTrue(workbench.Institutions.Any(i => i.Id == institutionId && i.PublishedPaperCount == 1));
        Assert.AreEqual(1, workbench.Papers.Count);
        Assert.AreEqual(2, workbench.Papers[0].LatestVersion);

        // 6. Clone creates independent draft copy
        var cloneResp = await Http.PostAsJsonAsync($"/api/admin/real-paper-editor/{created.Id}/clone", new CloneRealPaperRequest
        {
            Title = "2028 Cloned Paper"
        });
        Assert.AreEqual(HttpStatusCode.Created, cloneResp.StatusCode);
        var cloned = await cloneResp.Content.ReadFromJsonAsync<RealPaperEditorDto>();
        Assert.IsNotNull(cloned);
        Assert.AreEqual(PaperStatus.Draft, cloned.Status);
        Assert.AreEqual(2, cloned.Questions.Count);
        Assert.AreNotEqual(saved.Questions[0].Id, cloned.Questions[0].Id);

        // 7. Unpublish hides paper from public MiniProgram API
        var unpubResp = await Http.PostAsync($"/api/admin/real-paper-editor/{created.Id}/unpublish", null);
        Assert.AreEqual(HttpStatusCode.OK, unpubResp.StatusCode);
        var publicListAfter = await Http.GetFromJsonAsync<List<RealPaperSummaryDto>>($"/api/RealPapers?institutionId={institutionId}");
        Assert.IsNotNull(publicListAfter);
        Assert.AreEqual(0, publicListAfter.Count);
    }
}
