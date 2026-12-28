using Aiursoft.UiStack.Layout;

namespace Aiursoft.WeChatExam.Models.RealPapersViewModels;

public class WorkbenchViewModel : UiStackLayoutViewModel
{
    public WorkbenchViewModel()
    {
        PageTitle = "真题试卷工作台";
    }

    public Guid? InitialInstitutionId { get; set; }
    public bool CanAddPapers { get; set; }
}
