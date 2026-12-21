using Aiursoft.UiStack.Layout;
using Aiursoft.WeChatExam.Entities;
using Microsoft.AspNetCore.Mvc.Rendering;
using System.ComponentModel.DataAnnotations;

namespace Aiursoft.WeChatExam.Models.VipProductsViewModels;

public class CreateViewModel : UiStackLayoutViewModel
{
    public CreateViewModel()
    {
        PageTitle = "Create VIP Product";
    }

    [Required]
    public string Name { get; set; } = string.Empty;
    [EnumDataType(typeof(VipProductType))]
    public VipProductType Type { get; set; } = VipProductType.Category;
    public Guid? TotalCategoryId { get; set; }
    public Guid? InstitutionId { get; set; }
    public List<Guid> BundleCategoryIds { get; set; } = [];
    public List<Guid> BundleInstitutionIds { get; set; } = [];
    
    [Range(1, int.MaxValue)]
    public int PriceInFen { get; set; }
    
    [Range(1, int.MaxValue)]
    public int DurationDays { get; set; } = 365;

    [Range(1, int.MaxValue)]
    public int? MaxPurchasesPerUser { get; set; }

    [Range(0, int.MaxValue)]
    public int ReferralDiscountInFen { get; set; }

    [Range(0, int.MaxValue)]
    public int ReferralRewardInFen { get; set; }

    public List<SelectListItem> TotalCategories { get; set; } = [];
    public List<SelectListItem> Institutions { get; set; } = [];
}
