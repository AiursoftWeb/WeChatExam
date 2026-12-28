using Aiursoft.UiStack.Layout;

namespace Aiursoft.WeChatExam.Models.RealPapersViewModels;

public class PaperEditorViewModel : UiStackLayoutViewModel
{
    public PaperEditorViewModel()
    {
        PageTitle = "试卷编辑器";
    }

    public Guid PaperId { get; set; }
}
